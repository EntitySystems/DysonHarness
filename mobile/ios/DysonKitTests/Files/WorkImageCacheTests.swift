import Foundation
import Testing
import UIKit
@testable import DysonKit

private nonisolated func jpeg(red: CGFloat, width: Int = 64, height: Int = 48) -> Data {
    let format = UIGraphicsImageRendererFormat()
    format.scale = 1
    let size = CGSize(width: width, height: height)
    return UIGraphicsImageRenderer(size: size, format: format).jpegData(withCompressionQuality: 0.9) { ctx in
        UIColor(red: red, green: 0.4, blue: 0.2, alpha: 1).setFill()
        ctx.fill(CGRect(origin: .zero, size: size))
        UIColor.white.setFill()
        ctx.fill(CGRect(x: 4, y: 4, width: width / 3, height: height / 3))
    }
}

private nonisolated final class Counter: @unchecked Sendable {
    private let lock = NSLock()
    private var n = 0
    func next() -> Int { lock.withLock { n += 1; return n } }
    var value: Int { lock.withLock { n } }
}

private nonisolated func client(_ transport: FakeTransport) -> MediaClient {
    MediaClient(endpoint: HostEndpoint(id: "h", address: "h.local", port: 4433, fingerprint: String(repeating: "a", count: 64)), bearer: "bearer-1", transport: transport)
}

@MainActor
struct WorkImageCacheTests {
    private let dir = FileManager.default.temporaryDirectory.appending(path: "wic-\(UUID().uuidString)", directoryHint: .isDirectory)

    private func cache(_ transport: FakeTransport, host: String = UUID().uuidString, cap: Int = 64 << 20, clock: Counter? = nil) -> WorkImageCache {
        let c = client(transport)
        let now: @Sendable () -> Date = { Date(timeIntervalSince1970: 1_000 + Double(clock?.next() ?? 0)) }
        return WorkImageCache(hostId: host, client: { c }, directory: dir, capBytes: cap, now: now)
    }

    private func files() -> [String] { ((try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []).sorted() }

    private func isLoaded(_ r: WorkImageResult) -> Bool { if case .loaded = r { true } else { false } }
    private func isFailed(_ r: WorkImageResult) -> Bool { if case .failed = r { true } else { false } }
    private func isExpired(_ r: WorkImageResult) -> Bool { if case .expired = r { true } else { false } }

    @Test func hitAfterMissMakesNoSecondRequest() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let t = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg", "ETag": "\"e1\""]) }
        let c = cache(t)
        #expect(isLoaded(await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")))
        #expect(isLoaded(await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")))
        #expect(t.requests.count == 1)
        #expect(files().count == 1 && files()[0].hasSuffix(".jpg"))

        WorkImageCache.clearMemory() // a cold start: the disk copy answers
        #expect(isLoaded(await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")))
        #expect(t.requests.count == 1)
    }

    @Test func requestIsPinnedClientBearerGetWithoutConditional() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let t = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"]) }
        _ = await cache(t).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok-1")
        let r = try #require(t.requests.first)
        #expect(r.url?.absoluteString == "https://h.local:4433/api/remote/media/tok-1")
        #expect(r.value(forHTTPHeaderField: "Authorization") == "Bearer bearer-1")
        #expect(r.value(forHTTPHeaderField: "User-Agent") == HttpClient.userAgent)
        #expect(r.value(forHTTPHeaderField: "Range") == nil)
        #expect(r.timeoutInterval == 40)
    }

    @Test func newEtagIsANewEntryAndRequest() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let t = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"]) }
        let c = cache(t)
        _ = await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")
        _ = await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e2", mediaToken: "tok")
        #expect(t.requests.count == 2)
        #expect(files().count == 2)
    }

    @Test func nameKeysHostWorkDirPathAndEtag() {
        let base = WorkImageCache.name(hostId: "h", workDirectoryId: "w", relativePath: "p", etag: "e")
        #expect(base.count == 64)
        #expect(base == WorkImageCache.name(hostId: "h", workDirectoryId: "w", relativePath: "p", etag: "e"))
        #expect(base != WorkImageCache.name(hostId: "h2", workDirectoryId: "w", relativePath: "p", etag: "e"))
        #expect(base != WorkImageCache.name(hostId: "h", workDirectoryId: "w2", relativePath: "p", etag: "e"))
        #expect(base != WorkImageCache.name(hostId: "h", workDirectoryId: "w", relativePath: "p2", etag: "e"))
        #expect(base != WorkImageCache.name(hostId: "h", workDirectoryId: "w", relativePath: "p", etag: "e2"))
    }

    @Test func revalidationSendsIfNoneMatchAndReusesTheDiskFileOn304() async throws {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let seed = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"]) }
        let host = UUID().uuidString
        _ = await cache(seed, host: host).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "r1-abc", mediaToken: "tok")

        let notModified = FakeTransport { _ in .init(status: 304) }
        let name = WorkImageCache.name(hostId: host, workDirectoryId: "w", relativePath: "a.jpg", etag: "r1-abc")
        let r = await WorkImageCache.fetch(
            client: client(notModified), directory: dir, name: name, etag: "r1-abc", mediaToken: "tok", capBytes: 64 << 20, revalidate: true,
            now: { Date() })
        #expect(isLoaded(r))
        #expect(notModified.requests.count == 1)
        #expect(notModified.requests[0].value(forHTTPHeaderField: "If-None-Match") == "\"r1-abc\"")
    }

    @Test func a304WithoutADiskFileAsksAgainWithoutTheConditionalThenFails() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let t = FakeTransport { _ in .init(status: 304) }
        let r = await WorkImageCache.fetch(
            client: client(t), directory: dir, name: "nothing", etag: "e", mediaToken: "tok", capBytes: 1 << 20, revalidate: true, now: { Date() })
        #expect(!isLoaded(r))
        #expect(t.requests.count == 2)
        #expect(t.requests[0].value(forHTTPHeaderField: "If-None-Match") == "\"e\"")
        #expect(t.requests[1].value(forHTTPHeaderField: "If-None-Match") == nil)
    }

    @Test func evictsTheLeastRecentlyUsedFileOverTheCap() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let a = jpeg(red: 0.2), b = jpeg(red: 0.5), c = jpeg(red: 0.8)
        let t = FakeTransport { req in
            switch req.url?.lastPathComponent {
            case "a": .init(status: 200, body: a, headers: ["Content-Type": "image/jpeg"])
            case "b": .init(status: 200, body: b, headers: ["Content-Type": "image/jpeg"])
            default: .init(status: 200, body: c, headers: ["Content-Type": "image/jpeg"])
            }
        }
        let host = UUID().uuidString
        // Room for any two of the three similar-sized files, never for all three.
        let wic = cache(t, host: host, cap: 2 * max(a.count, b.count, c.count), clock: Counter())
        _ = await wic.load(workDirectoryId: "w", relativePath: "a", etag: "e", mediaToken: "a")
        _ = await wic.load(workDirectoryId: "w", relativePath: "b", etag: "e", mediaToken: "b")
        _ = await wic.load(workDirectoryId: "w", relativePath: "a", etag: "e", mediaToken: "a") // touches a: b is now the oldest
        _ = await wic.load(workDirectoryId: "w", relativePath: "c", etag: "e", mediaToken: "c")
        let names = Set(files().map { String($0.prefix(while: { $0 != "." })) })
        func n(_ p: String) -> String { WorkImageCache.name(hostId: host, workDirectoryId: "w", relativePath: p, etag: "e") }
        #expect(names == [n("a"), n("c")])
        #expect(t.requests.count == 3)
    }

    @Test func tmpFilesAreNeverLeftBehind() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let t = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"]) }
        _ = await cache(t).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")
        #expect(files().allSatisfy { !$0.hasSuffix(".tmp") })
    }

    @Test func webpContentTypeKeepsWebpExtension() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9) // decodable bytes; only the extension is under test
        let t = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/webp"]) }
        _ = await cache(t).load(workDirectoryId: "w", relativePath: "a.png", etag: "e1", mediaToken: "tok")
        #expect(files().first?.hasSuffix(".webp") == true)
    }

    @Test func notFoundIsExpiredAndOtherErrorsFail() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let gone = FakeTransport { _ in .init(status: 404) }
        let r404 = await cache(gone).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e", mediaToken: "tok")
        #expect(isExpired(r404))
        for status in [401, 413, 422, 500] {
            let t = FakeTransport { _ in .init(status: status) }
            let r = await cache(t).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e\(status)", mediaToken: "tok")
            #expect(isFailed(r), "\(status)")
            #expect(t.requests.count == 1)
        }
        #expect(files().isEmpty)
    }

    @Test func transportErrorAndMissingClientFail() async {
        let t = FakeTransport { _ in throw URLError(.timedOut) }
        let r = await cache(t).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e", mediaToken: "tok")
        #expect(isFailed(r))
        let none = WorkImageCache(hostId: UUID().uuidString, client: { nil }, directory: dir)
        #expect(isFailed(await none.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e", mediaToken: "tok")))
    }

    @Test func undecodableAndOversizeBodiesFailAndAreNotCached() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let junk = FakeTransport { _ in .init(status: 200, body: Data("not an image".utf8), headers: ["Content-Type": "image/jpeg"]) }
        #expect(isFailed(await cache(junk).load(workDirectoryId: "w", relativePath: "a", etag: "e", mediaToken: "t")))
        let huge = Data(count: WorkImageCache.maxBytes + 1)
        let big = FakeTransport { _ in .init(status: 200, body: huge, headers: ["Content-Type": "image/jpeg"]) }
        #expect(isFailed(await cache(big).load(workDirectoryId: "w", relativePath: "b", etag: "e", mediaToken: "t")))
        #expect(files().isEmpty)
    }

    @Test func busyServerIsRetriedOnceAfterRetryAfter() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let calls = Counter()
        let t = FakeTransport { _ in
            calls.next() == 1 ? .init(status: 503, headers: ["Retry-After": "1"]) : .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"])
        }
        let r = await cache(t).load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e", mediaToken: "tok")
        #expect(isLoaded(r))
        #expect(t.requests.count == 2)

        let still = FakeTransport { _ in .init(status: 503, headers: ["Retry-After": "1"]) }
        #expect(isFailed(await cache(still).load(workDirectoryId: "w", relativePath: "b.jpg", etag: "e", mediaToken: "tok")))
        #expect(still.requests.count == 2)
    }

    @Test func wipeDeletesTheDirectoryAndTheDecodedImages() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let t = FakeTransport { _ in .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"]) }
        let c = cache(t)
        _ = await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")
        #expect(FileManager.default.fileExists(atPath: dir.path))
        WorkImageCache.wipe(directory: dir)
        #expect(!FileManager.default.fileExists(atPath: dir.path))
        _ = await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")
        #expect(t.requests.count == 2) // neither memory nor disk answered
    }

    @Test func aFetchRunningDuringAWipeIsShownButNotCached() async {
        defer { try? FileManager.default.removeItem(at: dir) }
        let body = jpeg(red: 0.9)
        let d = dir
        let t = FakeTransport { _ in
            WorkImageCache.wipe(directory: d) // host forgotten while the GET is in flight
            return .init(status: 200, body: body, headers: ["Content-Type": "image/jpeg"])
        }
        let c = cache(t)
        #expect(isLoaded(await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")))
        #expect(files().isEmpty)
        _ = await c.load(workDirectoryId: "w", relativePath: "a.jpg", etag: "e1", mediaToken: "tok")
        #expect(t.requests.count == 2) // not kept in memory either
    }

    @Test func defaultDirectoryIsWorkImagesInCaches() {
        #expect(WorkImageCache.defaultDirectory.lastPathComponent == "work-images")
        #expect(WorkImageCache.defaultDirectory.path.contains("Caches"))
    }
}
