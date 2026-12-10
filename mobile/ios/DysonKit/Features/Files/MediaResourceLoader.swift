import AVFoundation
import Foundation
import UniformTypeIdentifiers

nonisolated enum MediaReadError: Error, Equatable, Sendable {
    case closed, noClient, badResponse, tokenRejected, refreshFailed
    case http(Int)
}

/// Ranged reads of one media file (C32) from aligned `windowBytes` windows (1 MiB) kept in a small LRU ring (`windowCount`, 8):
/// sequential reads cost one request per window and a seek far ahead fetches only the window at the new position. After each
/// served window the next `readAhead` (4) windows are fetched in the background, at most `maxPrefetch` (2) at a time; a read that
/// reaches a window already in flight waits for it instead of fetching twice. A failed prefetch is dropped silently (the
/// foreground read retries it) and pauses read-ahead for 2 s. `total` comes from the first response (`Content-Range`).
/// A `404` calls `refreshToken` (`GetWorkFile` for a fresh media token, shared by concurrent windows) and retries that window once;
/// a second `404` is `tokenRejected`. `416` / past the end reads as empty.
/// ponytail: read-ahead is a fixed window count, not adaptive to bitrate or link speed; make it time-based if slow links stutter.
actor RangeReader {
    nonisolated static let defaultWindowBytes = 1 << 20
    nonisolated static let defaultWindowCount = 8
    nonisolated static let defaultReadAhead = 4
    nonisolated static let defaultMaxPrefetch = 2
    nonisolated static let pauseAfterFailureS: TimeInterval = 2

    private let provider: @Sendable () async -> MediaClient?
    private let refreshToken: @Sendable () async -> String?
    private let windowBytes: Int
    private let windowCount: Int
    private let readAhead: Int
    private let maxPrefetch: Int

    private var token: String
    private var closed = false
    private var windows: [Int64: Data] = [:]
    private var order: [Int64] = [] // least recently used first
    private var inFlight: [Int64: Task<Data?, Error>] = [:]
    private var queue: [Int64] = []
    private var prefetchRunning = 0
    private var prefetchPausedUntil = Date.distantPast
    private var refreshing: Task<String?, Never>?
    private var active = 0

    /// Whole-file size once a response told it.
    private(set) var total: Int64?
    /// Requests sent (retries after a 404 included).
    private(set) var fetchesIssued = 0
    /// The most requests that were in flight at once.
    private(set) var maxConcurrent = 0

    init(
        client: @escaping @Sendable () async -> MediaClient?, token: String, refreshToken: @escaping @Sendable () async -> String?,
        windowBytes: Int = RangeReader.defaultWindowBytes, windowCount: Int = RangeReader.defaultWindowCount,
        readAhead: Int = RangeReader.defaultReadAhead, maxPrefetch: Int = RangeReader.defaultMaxPrefetch
    ) {
        self.provider = client
        self.token = token
        self.refreshToken = refreshToken
        self.windowBytes = max(1, windowBytes)
        self.windowCount = max(1, windowCount)
        self.readAhead = max(0, readAhead)
        self.maxPrefetch = max(1, maxPrefetch)
    }

    /// Window indexes in the ring, least recently used first.
    var cachedWindows: [Int64] { order }

    func contentLength() async throws -> Int64 {
        if let total { return total }
        _ = try await window(0)
        guard let total else { throw MediaReadError.badResponse }
        return total
    }

    /// Up to `length` bytes at `offset`; shorter (or empty) at the end of the file.
    func read(offset: Int64, length: Int) async throws -> Data {
        guard offset >= 0, length > 0 else { return Data() }
        let size = Int64(windowBytes)
        var out = Data()
        var pos = offset
        while out.count < length {
            let index = pos / size
            guard let w = try await window(index) else { break }
            schedulePrefetch(after: index)
            let inside = Int(pos - index * size)
            if inside >= w.count { break }
            let n = min(length - out.count, w.count - inside)
            out.append(w.subdata(in: inside..<(inside + n)))
            pos += Int64(n)
        }
        return out
    }

    func close() {
        closed = true
        for t in inFlight.values { t.cancel() }
        inFlight = [:]
        queue = []
        windows = [:]
        order = []
    }

    // MARK: Windows

    private func window(_ index: Int64) async throws -> Data? {
        if closed { throw MediaReadError.closed }
        if let w = windows[index] {
            order.removeAll { $0 == index }
            order.append(index)
            return w
        }
        if let total, index * Int64(windowBytes) >= total { return nil }
        do {
            return try await startFetch(index).value
        } catch {
            if closed || error is CancellationError { throw error }
            switch error as? MediaReadError {
            case .tokenRejected?, .refreshFailed?, .closed?, .noClient?: throw error
            default: return try await startFetch(index).value // a dropped prefetch or a blip: once more, as the foreground
            }
        }
    }

    private func startFetch(_ index: Int64) -> Task<Data?, Error> {
        if let t = inFlight[index] { return t }
        let t = Task<Data?, Error> { [self] in
            do {
                let d = try await load(index)
                if let d { put(index, d) }
                inFlight[index] = nil
                return d
            } catch {
                inFlight[index] = nil
                throw error
            }
        }
        inFlight[index] = t // no suspension since the Task was created, so its body cannot have finished
        return t
    }

    private func put(_ index: Int64, _ data: Data) {
        if closed { return }
        windows[index] = data
        order.removeAll { $0 == index }
        order.append(index)
        while order.count > windowCount { windows[order.removeFirst()] = nil }
    }

    private func schedulePrefetch(after index: Int64) {
        guard readAhead > 0, !closed else { return }
        queue = (1...readAhead).map { index + Int64($0) }
        pumpPrefetch()
    }

    private func pumpPrefetch() {
        guard !closed, Date() >= prefetchPausedUntil else { return }
        while prefetchRunning < maxPrefetch, !queue.isEmpty {
            let next = queue.removeFirst()
            if windows[next] != nil || inFlight[next] != nil { continue }
            if let total, next * Int64(windowBytes) >= total { continue }
            prefetchRunning += 1
            let fetch = startFetch(next)
            Task { [self] in
                do { _ = try await fetch.value } catch { prefetchPausedUntil = Date().addingTimeInterval(Self.pauseAfterFailureS) }
                prefetchRunning -= 1
                pumpPrefetch()
            }
        }
    }

    // MARK: Network

    /// One window from the PC; nil = at or past the end of the file.
    private func load(_ index: Int64) async throws -> Data? {
        let start = index * Int64(windowBytes)
        if let total, start >= total { return nil }
        var refreshed = false
        while true {
            if closed { throw MediaReadError.closed }
            guard let client = await provider() else { throw MediaReadError.noClient }
            let used = token
            fetchesIssued += 1
            active += 1
            maxConcurrent = max(maxConcurrent, active)
            let reply: (Data, HTTPURLResponse)
            do {
                reply = try await client.get(mediaToken: used, range: start...(start + Int64(windowBytes) - 1))
            } catch {
                active -= 1
                throw error
            }
            active -= 1
            let (data, http) = reply
            switch http.statusCode {
            case 206:
                guard let r = Self.parseContentRange(http.value(forHTTPHeaderField: "Content-Range")), r.start == start,
                      data.count <= windowBytes else { throw MediaReadError.badResponse }
                if let t = r.total { total = t }
                return data.isEmpty ? nil : data
            case 200:
                // The server ignored Range (ours never does). Only a read from the start can use it; keep one window.
                guard start == 0 else { throw MediaReadError.badResponse }
                total = Int64(data.count)
                return data.isEmpty ? nil : Data(data.prefix(windowBytes))
            case 416:
                if let t = Self.parseUnsatisfied(http.value(forHTTPHeaderField: "Content-Range")) { total = t }
                return nil
            case 404:
                if refreshed { throw MediaReadError.tokenRejected }
                refreshed = true
                try await refresh(stale: used)
            default:
                throw MediaReadError.http(http.statusCode)
            }
        }
    }

    /// One refresh at a time; a caller whose stale token was already replaced just retries.
    private func refresh(stale: String) async throws {
        if token != stale { return }
        let task: Task<String?, Never>
        if let running = refreshing {
            task = running
        } else {
            let ask = refreshToken
            task = Task { [self] in
                let fresh = await ask()
                if let fresh { token = fresh }
                return fresh
            }
            refreshing = task
        }
        let fresh = await task.value
        refreshing = nil
        if fresh == nil { throw MediaReadError.refreshFailed }
    }

    // MARK: Headers

    /// `bytes 0-1023/5000` (total `*` = nil).
    nonisolated static func parseContentRange(_ value: String?) -> (start: Int64, end: Int64, total: Int64?)? {
        guard let v = value?.trimmingCharacters(in: .whitespaces), v.hasPrefix("bytes ") else { return nil }
        let parts = v.dropFirst(6).split(separator: "/", omittingEmptySubsequences: false)
        guard parts.count == 2 else { return nil }
        let span = parts[0].split(separator: "-", omittingEmptySubsequences: false)
        guard span.count == 2, let a = Int64(span[0]), let b = Int64(span[1]) else { return nil }
        return (a, b, Int64(parts[1]))
    }

    /// `bytes */5000`.
    nonisolated static func parseUnsatisfied(_ value: String?) -> Int64? {
        guard let v = value?.trimmingCharacters(in: .whitespaces), v.hasPrefix("bytes */") else { return nil }
        return Int64(v.dropFirst(8))
    }
}

private nonisolated struct LoadingRequestBox: @unchecked Sendable {
    let value: AVAssetResourceLoadingRequest
}

/// Feeds `AVPlayer` through a custom scheme (`dysonmedia://`), so the bytes travel over the pinned `MediaClient` with the bearer
/// header and the real media URL (and its token) never reaches the platform player. One loader per played file; the owner keeps it
/// alive (the asset holds its delegate weakly) and calls `cancel()` on dismiss.
/// ponytail: one `RangeReader` for all of AVFoundation's loading requests (it asks for the header, the tail and the body at once);
/// the 8 MiB ring is shared between them, so an `mdat`-at-the-end file may evict the head window while it plays.
nonisolated final class MediaResourceLoader: NSObject, AVAssetResourceLoaderDelegate, @unchecked Sendable {
    static let scheme = "dysonmedia"
    /// One `respond(with:)` piece.
    static let pieceBytes = 256 << 10

    private let reader: RangeReader
    private let contentType: String?
    private let fileExtension: String
    private let queue = DispatchQueue(label: "co.entitysystems.dysonremote.media-loader")
    private let lock = NSLock()
    private var tasks: [ObjectIdentifier: Task<Void, Never>] = [:]
    private var cancelled = false

    /// `client` is read on the main actor for every request (the supervisor's client follows reconnects). `fileExtension`
    /// (e.g. "mp4") is a hint for AVFoundation; without it the extension comes from `contentType`.
    init(
        client: @escaping @MainActor () -> MediaClient?, token: String, contentType: String?,
        refreshToken: @escaping @Sendable () async -> String?, fileExtension: String? = nil
    ) {
        self.reader = RangeReader(client: { await client() }, token: token, refreshToken: refreshToken)
        self.contentType = contentType
        let hint = fileExtension?.trimmingCharacters(in: CharacterSet(charactersIn: ". ")).lowercased() ?? ""
        let fromMime = contentType.flatMap { UTType(mimeType: $0)?.preferredFilenameExtension } ?? ""
        self.fileExtension = hint.isEmpty ? fromMime : hint
        super.init()
    }

    func makeAsset() -> AVURLAsset {
        let ext = fileExtension.isEmpty ? "" : ".\(fileExtension)"
        let url = URL(string: "\(Self.scheme)://media/\(UUID().uuidString)\(ext)") ?? URL(fileURLWithPath: "/")
        let asset = AVURLAsset(url: url)
        asset.resourceLoader.setDelegate(self, queue: queue)
        return asset
    }

    /// Stops every request in flight, refuses new ones and releases the cached windows.
    func cancel() {
        let running = lock.withLock { () -> [Task<Void, Never>] in
            cancelled = true
            let all = Array(tasks.values)
            tasks = [:]
            return all
        }
        for t in running { t.cancel() }
        let reader = reader
        Task { await reader.close() }
    }

    // MARK: AVAssetResourceLoaderDelegate

    func resourceLoader(_ resourceLoader: AVAssetResourceLoader, shouldWaitForLoadingOfRequestedResource loadingRequest: AVAssetResourceLoadingRequest) -> Bool {
        guard loadingRequest.request.url?.scheme == Self.scheme else { return false }
        let box = LoadingRequestBox(value: loadingRequest)
        let id = ObjectIdentifier(loadingRequest)
        return lock.withLock {
            if cancelled { return false }
            tasks[id] = Task { [weak self] in
                await self?.serve(box)
                self?.finished(id)
            }
            return true
        }
    }

    func resourceLoader(_ resourceLoader: AVAssetResourceLoader, didCancel loadingRequest: AVAssetResourceLoadingRequest) {
        let task = lock.withLock { tasks.removeValue(forKey: ObjectIdentifier(loadingRequest)) }
        task?.cancel()
    }

    private func finished(_ id: ObjectIdentifier) {
        lock.withLock { _ = tasks.removeValue(forKey: id) }
    }

    // MARK: Serving

    private func serve(_ box: LoadingRequestBox) async {
        let request = box.value
        do {
            let total = try await reader.contentLength()
            if let info = request.contentInformationRequest {
                info.contentType = contentType.flatMap { UTType(mimeType: $0)?.identifier }
                    ?? UTType(filenameExtension: fileExtension)?.identifier
                info.contentLength = total
                info.isByteRangeAccessSupported = true
            }
            if let data = request.dataRequest {
                var offset = data.currentOffset
                let end = data.requestsAllDataToEndOfResource ? total : min(total, data.requestedOffset + Int64(data.requestedLength))
                while offset < end {
                    try Task.checkCancellation()
                    if request.isCancelled || request.isFinished { return }
                    let piece = try await reader.read(offset: offset, length: Int(min(end - offset, Int64(Self.pieceBytes))))
                    if piece.isEmpty { break } // 416 or a short file: the end of the stream
                    try Task.checkCancellation()
                    data.respond(with: piece)
                    offset += Int64(piece.count)
                }
            }
            request.finishLoading()
        } catch is CancellationError {
            return
        } catch {
            if !request.isCancelled && !request.isFinished { request.finishLoading(with: error) }
        }
    }
}
