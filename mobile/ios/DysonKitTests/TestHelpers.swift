import Foundation
@testable import DysonKit

/// Loads the shared fixtures bundled into the test target (`contract-fixtures/v1/*.json`).
enum TestFixtures {
    private final class Marker {}
    static let bundle = Bundle(for: Marker.self)

    static func url(_ name: String) throws -> URL {
        try #require(bundle.url(forResource: name, withExtension: "json", subdirectory: "contract-fixtures/v1"), "fixture \(name)")
    }

    static func data(_ name: String) throws -> Data { try Data(contentsOf: url(name)) }

    static func decode<T: Decodable>(_ type: T.Type, _ name: String) throws -> T {
        try JSONDecoder().decode(T.self, from: data(name))
    }

    static func decode<T: Decodable>(_ name: String) throws -> T { try decode(T.self, name) }

    static func allNames() -> [String] {
        (bundle.urls(forResourcesWithExtension: "json", subdirectory: "contract-fixtures/v1") ?? [])
            .map { $0.deletingPathExtension().lastPathComponent }.sorted()
    }
}

import Testing

extension TestFixtures {
    static func testCertificateDER() throws -> Data {
        try Data(contentsOf: #require(bundle.url(forResource: "test-cert", withExtension: "der"), "test-cert.der in the test bundle"))
    }
}

/// Scripted HTTP transport: records requests, answers from a closure (or throws).
nonisolated final class FakeTransport: HttpTransport, @unchecked Sendable {
    struct Reply: Sendable {
        var status: Int
        var body: Data = Data()
        var headers: [String: String] = [:]
        static func json(_ status: Int, _ s: String, headers: [String: String] = [:]) -> Reply { Reply(status: status, body: Data(s.utf8), headers: headers) }
    }

    private let lock = NSLock()
    private var recorded: [URLRequest] = []
    private let respond: @Sendable (URLRequest) throws -> Reply

    init(_ respond: @escaping @Sendable (URLRequest) throws -> Reply) { self.respond = respond }

    var requests: [URLRequest] { lock.withLock { recorded } }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        lock.withLock { recorded.append(request) }
        let r = try respond(request)
        return (r.body, HTTPURLResponse(url: request.url!, statusCode: r.status, httpVersion: nil, headerFields: r.headers)!)
    }
}

/// Virtual time. Non-blocking: `sleep` advances the clock at once. Blocking: `sleep` waits until cancelled.
nonisolated final class FakeClock: AppClock, @unchecked Sendable {
    private let lock = NSLock()
    private var now = 0
    private var slept: [Int] = []
    let blocking: Bool

    init(blocking: Bool = false) { self.blocking = blocking }

    var sleeps: [Int] { lock.withLock { slept } }
    func nowMs() -> Int { lock.withLock { now } }

    func sleep(ms: Int) async throws {
        if blocking { try await Task.sleep(for: .seconds(100_000)) }
        try Task.checkCancellation()
        lock.withLock { now += ms; slept.append(ms) }
        await Task.yield()
    }
}

nonisolated final class Box<T: Sendable>: @unchecked Sendable {
    private let lock = NSLock()
    private var items: [T] = []
    func append(_ x: T) { lock.withLock { items.append(x) } }
    var all: [T] { lock.withLock { items } }
}

/// Polls `condition` until true or `timeout` seconds pass.
func eventually(timeout: Double = 5, _ condition: () -> Bool) async -> Bool {
    let end = Date().addingTimeInterval(timeout)
    while Date() < end {
        if condition() { return true }
        try? await Task.sleep(for: .milliseconds(5))
    }
    return condition()
}
