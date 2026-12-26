import AVFoundation
import Foundation
import Testing
@testable import DysonKit

/// A deterministic file: byte i = i % 251.
private nonisolated func fileBytes(_ n: Int) -> Data { Data((0..<n).map { UInt8($0 % 251) }) }

private nonisolated func requestedRange(_ r: URLRequest) -> (Int, Int)? {
    guard let h = r.value(forHTTPHeaderField: "Range"), h.hasPrefix("bytes=") else { return nil }
    let p = h.dropFirst(6).split(separator: "-")
    guard p.count == 2, let a = Int(p[0]), let b = Int(p[1]) else { return nil }
    return (a, b)
}

/// Serves `file` with HTTP Range semantics (206 / 416 / 404 for a token that is not in `valid`).
private nonisolated func rangeTransport(_ file: Data, valid: Set<String> = ["tok"], delayMs: Int = 0) -> DelayedTransport {
    DelayedTransport(delayMs: delayMs, inner: FakeTransport { req in
        guard valid.contains(req.url?.lastPathComponent ?? "") else { return .init(status: 404) }
        guard let (a, b) = requestedRange(req) else { return .init(status: 200, body: file) }
        if a >= file.count { return .init(status: 416, headers: ["Content-Range": "bytes */\(file.count)"]) }
        let end = min(b, file.count - 1)
        return .init(status: 206, body: file.subdata(in: a..<(end + 1)), headers: ["Content-Range": "bytes \(a)-\(end)/\(file.count)"])
    })
}

private nonisolated struct DelayedTransport: HttpTransport {
    let delayMs: Int
    let inner: FakeTransport
    var requests: [URLRequest] { inner.requests }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        if delayMs > 0 { try await Task.sleep(for: .milliseconds(delayMs)) }
        return try await inner.send(request)
    }
}

private nonisolated func mediaClient(_ t: DelayedTransport) -> MediaClient {
    MediaClient(endpoint: HostEndpoint(id: "h", address: "h.local", port: 4433, fingerprint: String(repeating: "a", count: 64)), bearer: "bearer-1", transport: t)
}

private nonisolated func reader(
    _ t: DelayedTransport, token: String = "tok", window: Int = 100, count: Int = 8, ahead: Int = 0, parallel: Int = 2,
    refresh: @escaping @Sendable () async -> String? = { nil }
) -> RangeReader {
    let c = mediaClient(t)
    return RangeReader(client: { c }, token: token, refreshToken: refresh, windowBytes: window, windowCount: count, readAhead: ahead, maxPrefetch: parallel)
}

private nonisolated func rangeHeaders(_ t: DelayedTransport) -> [String] { t.requests.compactMap { $0.value(forHTTPHeaderField: "Range") } }

private nonisolated func waitFor(_ timeout: Double = 5, _ condition: @Sendable () async -> Bool) async -> Bool {
    let end = Date().addingTimeInterval(timeout)
    while Date() < end {
        if await condition() { return true }
        try? await Task.sleep(for: .milliseconds(5))
    }
    return await condition()
}

private nonisolated final class Calls: @unchecked Sendable {
    private let lock = NSLock()
    private var n = 0
    func bump() { lock.withLock { n += 1 } }
    var count: Int { lock.withLock { n } }
}

struct RangeReaderTests {
    @Test func contentLengthComesFromTheFirstContentRange() async throws {
        let t = rangeTransport(fileBytes(1050))
        let r = reader(t)
        #expect(try await r.contentLength() == 1050)
        #expect(rangeHeaders(t) == ["bytes=0-99"])
        let req = try #require(t.requests.first)
        #expect(req.url?.absoluteString == "https://h.local:4433/api/remote/media/tok")
        #expect(req.value(forHTTPHeaderField: "Authorization") == "Bearer bearer-1")
        #expect(req.value(forHTTPHeaderField: "If-None-Match") == nil)
        _ = try await r.contentLength()
        #expect(t.requests.count == 1)
    }

    @Test func readsFetchWindowAlignedRanges() async throws {
        let file = fileBytes(1050)
        let t = rangeTransport(file)
        let r = reader(t)
        #expect(try await r.read(offset: 150, length: 10) == file.subdata(in: 150..<160))
        #expect(rangeHeaders(t) == ["bytes=100-199"])
        // A read across a window edge needs both windows, the second one new.
        #expect(try await r.read(offset: 195, length: 10) == file.subdata(in: 195..<205))
        #expect(rangeHeaders(t) == ["bytes=100-199", "bytes=200-299"])
        // A repeat is served from the ring.
        #expect(try await r.read(offset: 150, length: 10) == file.subdata(in: 150..<160))
        #expect(t.requests.count == 2)
    }

    @Test func aWholeFileReadAssemblesEveryWindowAndTheShortLastOne() async throws {
        let file = fileBytes(1050)
        let r = reader(rangeTransport(file), count: 20)
        #expect(try await r.read(offset: 0, length: 5000) == file)
        #expect(try await r.read(offset: 1000, length: 100) == file.subdata(in: 1000..<1050))
        #expect(try await r.contentLength() == 1050)
    }

    @Test func theRingKeepsAtMostWindowCountWindowsLeastRecentlyUsedFirstOut() async throws {
        let t = rangeTransport(fileBytes(1050))
        let r = reader(t, count: 3)
        for i in 0..<5 { _ = try await r.read(offset: Int64(i * 100), length: 1) }
        #expect(await r.cachedWindows == [2, 3, 4])
        _ = try await r.read(offset: 200, length: 1) // touch 2: 3 is now the oldest
        _ = try await r.read(offset: 0, length: 1)
        #expect(await r.cachedWindows == [4, 2, 0])
        #expect(t.requests.count == 6)
    }

    @Test func theDefaultRingIsEightOneMebibyteWindows() async throws {
        #expect(RangeReader.defaultWindowBytes == 1 << 20)
        #expect(RangeReader.defaultWindowCount == 8)
        #expect(RangeReader.defaultReadAhead == 4)
        #expect(RangeReader.defaultMaxPrefetch == 2)
    }

    @Test func aReadPrefetchesTheNextFourWindowsWithAtMostTwoInFlight() async throws {
        let t = rangeTransport(fileBytes(1050), delayMs: 40)
        let r = reader(t, ahead: 4, parallel: 2)
        _ = try await r.read(offset: 0, length: 10)
        #expect(await waitFor { await r.cachedWindows.count == 5 })
        #expect(await r.cachedWindows.sorted() == [0, 1, 2, 3, 4])
        #expect(await r.fetchesIssued == 5)
        #expect(await r.maxConcurrent == 2)
        #expect(Set(rangeHeaders(t)) == ["bytes=0-99", "bytes=100-199", "bytes=200-299", "bytes=300-399", "bytes=400-499"])
        // The prefetched window answers without a request of its own (the read only starts the next prefetch).
        let before = t.requests.count
        _ = try await r.read(offset: 100, length: 10)
        #expect(t.requests.count >= before)
        #expect(rangeHeaders(t).filter { $0 == "bytes=100-199" }.count == 1)
    }

    @Test func prefetchStopsAtTheEndOfTheFile() async throws {
        let t = rangeTransport(fileBytes(250), delayMs: 10)
        let r = reader(t, ahead: 4)
        _ = try await r.read(offset: 0, length: 10)
        #expect(await waitFor { await r.cachedWindows.count == 3 })
        try await Task.sleep(for: .milliseconds(100))
        #expect(t.requests.count == 3) // windows 0, 1, 2; nothing asked past the total
    }

    @Test func concurrentReadsOfOneWindowShareOneRequest() async throws {
        let t = rangeTransport(fileBytes(1050), delayMs: 40)
        let r = reader(t)
        async let a = r.read(offset: 0, length: 10)
        async let b = r.read(offset: 20, length: 10)
        _ = try await (a, b)
        #expect(t.requests.count == 1)
    }

    @Test func aStaleTokenRefreshesOnceAndTheReadSucceeds() async throws {
        let file = fileBytes(1050)
        let t = rangeTransport(file, valid: ["fresh"])
        let calls = Calls()
        let r = reader(t, token: "stale") { calls.bump(); return "fresh" }
        #expect(try await r.read(offset: 0, length: 10) == file.subdata(in: 0..<10))
        #expect(calls.count == 1)
        #expect(t.requests.map { $0.url?.lastPathComponent } == ["stale", "fresh"])
        _ = try await r.read(offset: 100, length: 10) // the new token sticks
        #expect(t.requests.last?.url?.lastPathComponent == "fresh")
        #expect(calls.count == 1)
    }

    @Test func aSecondNotFoundIsAnErrorAndNeverRefreshesAgain() async {
        let t = rangeTransport(fileBytes(100), valid: [])
        let calls = Calls()
        let r = reader(t, token: "stale") { calls.bump(); return "still-bad" }
        await #expect(throws: MediaReadError.tokenRejected) { try await r.read(offset: 0, length: 10) }
        #expect(calls.count == 1)
        #expect(t.requests.count == 2)
    }

    @Test func aFailedRefreshIsAnError() async {
        let t = rangeTransport(fileBytes(100), valid: [])
        let r = reader(t, token: "stale") { nil }
        await #expect(throws: MediaReadError.refreshFailed) { try await r.read(offset: 0, length: 10) }
        #expect(t.requests.count == 1)
    }

    @Test func concurrentWindowsShareOneRefresh() async throws {
        let file = fileBytes(1050)
        let t = rangeTransport(file, valid: ["fresh"], delayMs: 20)
        let calls = Calls()
        let r = reader(t, token: "stale", ahead: 3, parallel: 2) { try? await Task.sleep(for: .milliseconds(30)); calls.bump(); return "fresh" }
        _ = try await r.read(offset: 0, length: 10)
        #expect(await waitFor { await r.cachedWindows.count >= 3 })
        #expect(calls.count == 1)
    }

    @Test func rangeNotSatisfiableEndsTheStream() async throws {
        let t = rangeTransport(fileBytes(1050))
        let r = reader(t)
        #expect(try await r.read(offset: 5000, length: 10).isEmpty)
        #expect(rangeHeaders(t) == ["bytes=5000-5099"])
        #expect(await r.total == 1050) // from `Content-Range: bytes */1050`
        // Past the known end nothing is requested any more.
        #expect(try await r.read(offset: 7000, length: 10).isEmpty)
        #expect(t.requests.count == 1)
    }

    @Test func aServerThatIgnoresRangeIsUsableFromTheStartOnly() async throws {
        let file = fileBytes(250)
        let t = DelayedTransport(delayMs: 0, inner: FakeTransport { _ in .init(status: 200, body: file) })
        let r = reader(t)
        #expect(try await r.read(offset: 0, length: 10) == file.subdata(in: 0..<10))
        #expect(try await r.contentLength() == 250)
        await #expect(throws: MediaReadError.badResponse) { try await r.read(offset: 100, length: 10) }
    }

    @Test func unexpectedStatusAndWrongRangeAreErrors() async {
        let bad = DelayedTransport(delayMs: 0, inner: FakeTransport { _ in .init(status: 500) })
        await #expect(throws: MediaReadError.http(500)) { try await reader(bad).read(offset: 0, length: 10) }
        let shifted = DelayedTransport(delayMs: 0, inner: FakeTransport { _ in
            .init(status: 206, body: Data(count: 100), headers: ["Content-Range": "bytes 100-199/1000"])
        })
        await #expect(throws: MediaReadError.badResponse) { try await reader(shifted).read(offset: 0, length: 10) }
    }

    @Test func closeFailsLaterReadsAndDropsTheRing() async throws {
        let r = reader(rangeTransport(fileBytes(250)))
        _ = try await r.read(offset: 0, length: 10)
        await r.close()
        #expect(await r.cachedWindows.isEmpty)
        await #expect(throws: MediaReadError.closed) { try await r.read(offset: 0, length: 10) }
    }

    @Test func contentRangeParsing() {
        let p = RangeReader.parseContentRange("bytes 0-1023/5000")
        #expect(p?.start == 0 && p?.end == 1023 && p?.total == 5000)
        #expect(RangeReader.parseContentRange("bytes 5-9/*")?.total == nil)
        #expect(RangeReader.parseContentRange("bytes 5-9/*")?.start == 5)
        #expect(RangeReader.parseContentRange("items 0-1/2") == nil)
        #expect(RangeReader.parseContentRange(nil) == nil)
        #expect(RangeReader.parseUnsatisfied("bytes */1050") == 1050)
        #expect(RangeReader.parseUnsatisfied("bytes 0-1/2") == nil)
    }
}

@MainActor
struct MediaResourceLoaderTests {
    @Test func theAssetUsesTheCustomSchemeAndAnExtensionHint() {
        let loader = MediaResourceLoader(client: { nil }, token: "secret-token", contentType: "video/mp4", refreshToken: { nil })
        let asset = loader.makeAsset()
        #expect(asset.url.scheme == "dysonmedia")
        #expect(asset.url.pathExtension == "mp4")
        #expect(!asset.url.absoluteString.contains("secret-token")) // the real URL and token never reach the player
        #expect(loader.makeAsset().url != asset.url) // a random id per asset
        loader.cancel()

        let hinted = MediaResourceLoader(client: { nil }, token: "t", contentType: nil, refreshToken: { nil }, fileExtension: ".MOV")
        #expect(hinted.makeAsset().url.pathExtension == "mov")
        hinted.cancel()
    }
}
