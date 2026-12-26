import CryptoKit
import Foundation
import UIKit

/// Outcome of `WorkImageCache.load`. `expired` = the media token was answered with 404 (refresh it once with `GetWorkFile`, retry).
nonisolated enum WorkImageResult: @unchecked Sendable {
    case loaded(UIImage)
    case expired
    case failed
}

/// Decoded pictures, shared by every cache instance (keys carry the host id).
private nonisolated final class MemoryImages: @unchecked Sendable {
    private let cache: NSCache<NSString, UIImage> = {
        let c = NSCache<NSString, UIImage>()
        c.totalCostLimit = 48 << 20
        return c
    }()

    func get(_ name: String) -> UIImage? { cache.object(forKey: name as NSString) }

    func put(_ image: UIImage, _ name: String) {
        let cost = Int(image.size.width * image.scale * image.size.height * image.scale * 4)
        cache.setObject(image, forKey: name as NSString, cost: cost)
    }

    func clear() { cache.removeAllObjects() }
}

/// Bumped by every wipe of a directory: a fetch that started before one must not write its picture back.
private nonisolated final class WipeGeneration: @unchecked Sendable {
    private let lock = NSLock()
    private var values: [String: Int] = [:]
    func current(_ dir: URL) -> Int { lock.withLock { values[dir.standardizedFileURL.path, default: 0] } }
    func bump(_ dir: URL) { lock.withLock { values[dir.standardizedFileURL.path, default: 0] += 1 } }
}

/// Phone cache of the PC's 1080 px image renditions (C32), in `cachesDirectory/work-images`. The file name is
/// sha256(hostId|workDirectoryId|relativePath|etag) + `.jpg` / `.webp`, so a changed file (new etag) never hits an old entry; it
/// only orphans it until LRU eviction. A hit (memory, else disk) makes no request and touches the file's modification date. A miss
/// GETs the media token through the pinned `MediaClient`, reads at most 8 MiB, writes `.tmp` and renames atomically; a `.tmp` is
/// never served. Network, disk and decode run off the main actor; `client` is only called on it.
/// ponytail: eviction lists the directory on every write (O(files), ceiling about 1,000 files at 64 MiB; upgrade path: an index);
/// two concurrent loads of one picture both fetch it.
final class WorkImageCache {
    nonisolated static let maxBytes = 8 << 20
    nonisolated static let defaultCapBytes = 64 << 20
    nonisolated private static let memory = MemoryImages()
    nonisolated private static let generation = WipeGeneration()

    private let hostId: String
    private let client: () -> MediaClient?
    private let directory: URL
    private let capBytes: Int
    private let now: @Sendable () -> Date

    init(
        hostId: String, client: @escaping () -> MediaClient?, directory: URL = WorkImageCache.defaultDirectory,
        capBytes: Int = WorkImageCache.defaultCapBytes, now: @escaping @Sendable () -> Date = { Date() }
    ) {
        self.hostId = hostId
        self.client = client
        self.directory = directory
        self.capBytes = capBytes
        self.now = now
    }

    nonisolated static var defaultDirectory: URL {
        let base = FileManager.default.urls(for: .cachesDirectory, in: .userDomainMask).first ?? FileManager.default.temporaryDirectory
        return base.appending(path: "work-images", directoryHint: .isDirectory)
    }

    /// Host forget / revoke / 401: deletes every cached file (all hosts) and the decoded images.
    nonisolated static func wipe(directory: URL = defaultDirectory) {
        generation.bump(directory)
        try? FileManager.default.removeItem(at: directory)
        memory.clear()
    }

    nonisolated static func clearMemory() { memory.clear() }

    /// File name without extension.
    nonisolated static func name(hostId: String, workDirectoryId: String, relativePath: String, etag: String) -> String {
        Fingerprint.sha256Hex(Data("\(hostId)|\(workDirectoryId)|\(relativePath)|\(etag)".utf8))
    }

    func load(workDirectoryId: String, relativePath: String, etag: String, mediaToken: String) async -> WorkImageResult {
        let name = Self.name(hostId: hostId, workDirectoryId: workDirectoryId, relativePath: relativePath, etag: etag)
        let dir = directory, cap = capBytes, clock = self.now, gen = Self.generation.current(directory)
        if let hit = Self.memory.get(name) {
            await Task.detached { Self.touch(Self.existing(dir, name), clock()) }.value
            return .loaded(hit)
        }
        if case .loaded(let image)? = await Task.detached(operation: { Self.readDisk(dir, name, clock()) }).value {
            if Self.generation.current(dir) == gen { Self.memory.put(image, name) }
            return .loaded(image)
        }
        guard let client = client() else { return .failed }
        let result = await Task.detached {
            await Self.fetch(client: client, directory: dir, name: name, etag: etag, mediaToken: mediaToken, capBytes: cap, revalidate: false, now: clock, generation: gen)
        }.value
        if case .loaded(let image) = result, Self.generation.current(dir) == gen { Self.memory.put(image, name) }
        return result
    }

    // MARK: Off the main actor

    /// One GET (with one 503 retry). `revalidate` sends `If-None-Match` for a file that is already on disk (304 reuses it);
    /// `load` passes false: a cold miss would only earn a 304 without a body from the desktop and cost a second round trip.
    nonisolated static func fetch(
        client: MediaClient, directory: URL, name: String, etag: String, mediaToken: String, capBytes: Int, revalidate: Bool,
        now: @Sendable () -> Date, generation gen: Int? = nil
    ) async -> WorkImageResult {
        var conditional = revalidate
        var retried = false
        while true {
            let reply: (Data, HTTPURLResponse)
            do {
                reply = try await client.get(mediaToken: mediaToken, ifNoneMatch: conditional ? quoted(etag) : nil)
            } catch {
                return .failed
            }
            let (data, http) = reply
            switch http.statusCode {
            case 304:
                if let hit = readDisk(directory, name, now()) { return hit }
                guard conditional else { return .failed }
                conditional = false // nothing to reuse: ask for the body
            case 503 where !retried:
                // Busy or timed out: one retry after the advertised delay (capped).
                retried = true
                let wait = http.value(forHTTPHeaderField: "Retry-After").flatMap { Int($0.trimmingCharacters(in: .whitespaces)) }.map { min(max($0, 1), 5) } ?? 2
                try? await Task.sleep(for: .seconds(wait))
            case 404:
                return .expired
            case 200..<300:
                guard data.count <= maxBytes, let image = decode(data) else { return .failed }
                let ext = (http.value(forHTTPHeaderField: "Content-Type") ?? "").localizedCaseInsensitiveContains("webp") ? "webp" : "jpg"
                // ponytail: a wipe between this check and the rename can still leave one file (LRU evicts it later).
                if gen == nil || gen == generation.current(directory) {
                    store(data, ext: ext, name: name, directory: directory, capBytes: capBytes, now: now())
                }
                return .loaded(image)
            default:
                return .failed
            }
        }
    }

    private nonisolated static func quoted(_ etag: String) -> String { etag.hasPrefix("\"") || etag.hasPrefix("W/") ? etag : "\"\(etag)\"" }

    nonisolated static func decode(_ data: Data) -> UIImage? {
        let image = UIImage(data: data)
        return image?.preparingForDisplay() ?? image // forces the bitmap decode here, not on first draw
    }

    private nonisolated static func existing(_ directory: URL, _ name: String) -> URL? {
        ["jpg", "webp"].map { directory.appending(path: "\(name).\($0)") }.first { FileManager.default.fileExists(atPath: $0.path) }
    }

    nonisolated static func touch(_ file: URL?, _ date: Date) {
        guard let file else { return }
        try? FileManager.default.setAttributes([.modificationDate: date], ofItemAtPath: file.path)
    }

    /// The cached picture for `name`, touched; a file that no longer decodes is deleted.
    nonisolated static func readDisk(_ directory: URL, _ name: String, _ now: Date) -> WorkImageResult? {
        guard let file = existing(directory, name) else { return nil }
        guard let data = try? Data(contentsOf: file), let image = decode(data) else {
            try? FileManager.default.removeItem(at: file)
            return nil
        }
        touch(file, now)
        return .loaded(image)
    }

    /// Best effort: a failed write still shows the picture, it is just not cached.
    private nonisolated static func store(_ data: Data, ext: String, name: String, directory: URL, capBytes: Int, now: Date) {
        let fm = FileManager.default
        try? fm.createDirectory(at: directory, withIntermediateDirectories: true)
        let tmp = directory.appending(path: "\(name).tmp"), dest = directory.appending(path: "\(name).\(ext)")
        do {
            try data.write(to: tmp)
            try? fm.removeItem(at: dest)
            try fm.moveItem(at: tmp, to: dest)
        } catch {
            try? fm.removeItem(at: tmp)
            return
        }
        touch(dest, now)
        evict(directory, keep: dest.lastPathComponent, capBytes: capBytes)
    }

    /// Deletes the least recently used files until the total fits `capBytes`; the file just written stays.
    private nonisolated static func evict(_ directory: URL, keep: String, capBytes: Int) {
        let keys: [URLResourceKey] = [.contentModificationDateKey, .fileSizeKey]
        guard let urls = try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: keys) else { return }
        let files = urls.filter { $0.pathExtension != "tmp" }.map { url -> (url: URL, modified: Date, size: Int) in
            let v = try? url.resourceValues(forKeys: Set(keys))
            return (url, v?.contentModificationDate ?? .distantPast, v?.fileSize ?? 0)
        }.sorted { $0.modified < $1.modified }
        var total = files.reduce(0) { $0 + $1.size }
        for f in files where total > capBytes && f.url.lastPathComponent != keep {
            try? FileManager.default.removeItem(at: f.url)
            total -= f.size
        }
    }
}
