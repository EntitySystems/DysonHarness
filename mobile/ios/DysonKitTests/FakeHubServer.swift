import Foundation
@testable import DysonKit

/// Virtual time driven by the test. `sleep` suspends until `advance` / `advanceToNext` reaches its deadline; cancellation works.
nonisolated final class ManualClock: AppClock, @unchecked Sendable {
    private struct Sleeper { var id: Int; var deadline: Int; var continuation: CheckedContinuation<Void, any Error> }

    private let lock = NSLock()
    private var now = 0
    private var nextId = 0
    private var sleepers: [Sleeper] = []

    var sleeperCount: Int { lock.withLock { sleepers.count } }
    func nowMs() -> Int { lock.withLock { now } }

    func sleep(ms: Int) async throws {
        let id = lock.withLock { nextId += 1; return nextId }
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (c: CheckedContinuation<Void, any Error>) in
                lock.withLock { sleepers.append(Sleeper(id: id, deadline: now + max(0, ms), continuation: c)) }
                if Task.isCancelled { cancel(id) }
            }
        } onCancel: {
            cancel(id)
        }
    }

    private func cancel(_ id: Int) {
        let s: Sleeper? = lock.withLock {
            guard let i = sleepers.firstIndex(where: { $0.id == id }) else { return nil }
            return sleepers.remove(at: i)
        }
        s?.continuation.resume(throwing: CancellationError())
    }

    func advance(_ ms: Int) {
        let due: [Sleeper] = lock.withLock {
            now += ms
            let d = sleepers.filter { $0.deadline <= now }
            sleepers.removeAll { $0.deadline <= now }
            return d
        }
        for s in due { s.continuation.resume() }
    }

    /// Jumps to the earliest deadline (exact backoff gaps); false when nobody sleeps.
    @discardableResult
    func advanceToNext() -> Bool {
        let due: [Sleeper] = lock.withLock {
            guard let t = sleepers.map(\.deadline).min() else { return [] }
            now = max(now, t)
            let d = sleepers.filter { $0.deadline <= now }
            sleepers.removeAll { $0.deadline <= now }
            return d
        }
        for s in due { s.continuation.resume() }
        return !due.isEmpty
    }
}

/// A `WebSocketChannel` that plays the server: answers the handshake, answers invocations from a script, pushes frames.
nonisolated final class FakeHubServer: WebSocketChannel, @unchecked Sendable {
    enum Reply: Sendable {
        /// Completion with this raw JSON result.
        case result(String)
        /// Completion without a result (void method).
        case void
        /// Completion with an error text (a HubException message).
        case error(String)
        /// No answer.
        case silent
        /// The socket drops instead of answering.
        case close
    }

    struct Call: Equatable, Sendable {
        var target: String
        var arguments: [JSONValue]
    }

    static let serverInfoJSON = #"{"id":"h1","name":"Studio","ver":"1.0","api":1}"#

    private let lock = NSLock()
    private var queue: [Data] = []
    private var waiter: CheckedContinuation<Data, any Error>?
    private var ended = false
    private var raw: [Data] = []
    private var invoked: [Call] = []
    private var pingCount = 0
    private var closes = 0
    private var answers: [String: Reply]
    private let connectError: WebSocketError?
    private let handshakeReply: String

    init(
        connectError: WebSocketError? = nil, handshake: String = "{}",
        serverInfo: Reply = .result(FakeHubServer.serverInfoJSON), answers: [String: Reply] = [:]
    ) {
        self.connectError = connectError
        self.handshakeReply = handshake
        self.answers = answers.merging(["GetServerInfo": serverInfo]) { mine, _ in mine }
    }

    /// Every frame the client sent, raw (with the separator).
    var sentRaw: [Data] { lock.withLock { raw } }
    var calls: [Call] { lock.withLock { invoked } }
    var pings: Int { lock.withLock { pingCount } }
    var closeCount: Int { lock.withLock { closes } }

    func answer(_ target: String, _ reply: Reply) { lock.withLock { answers[target] = reply } }

    // MARK: Server side

    /// Sends one frame (the separator is appended).
    func serve(raw json: String) { deliver(Data(json.utf8) + [HubFraming.separator]) }

    /// Sends bytes as they are (several frames, or a frame split across messages).
    func serve(bytes: String) { deliver(Data(bytes.utf8)) }

    func push(_ target: String, _ argumentsJSON: String = "[]") {
        serve(raw: #"{"type":1,"target":"\#(target)","arguments":\#(argumentsJSON)}"#)
    }

    /// A type 7 Close message.
    func serverClose(_ error: String? = nil) {
        serve(raw: error.map { #"{"type":7,"error":"\#($0)"}"# } ?? #"{"type":7}"#)
    }

    /// The socket drops without a close message.
    func abort() {
        let w: CheckedContinuation<Data, any Error>? = lock.withLock { ended = true; let w = waiter; waiter = nil; return w }
        w?.resume(throwing: WebSocketError.closed)
    }

    private func deliver(_ d: Data) {
        let w: CheckedContinuation<Data, any Error>? = lock.withLock {
            if let w = waiter { waiter = nil; return w }
            queue.append(d)
            return nil
        }
        w?.resume(returning: d)
    }

    // MARK: WebSocketChannel

    func connect() async throws {
        if let connectError { throw connectError }
    }

    func send(_ data: Data) async throws {
        if lock.withLock({ ended }) { throw WebSocketError.closed }
        lock.withLock { raw.append(data) }
        let body = data.last == HubFraming.separator ? data.dropLast() : data[...]
        guard let v = try? JSONDecoder().decode(JSONValue.self, from: Data(body)) else { return }
        if v["protocol"] != nil { return serve(raw: handshakeReply) }
        switch v["type"]?.int {
        case 6:
            lock.withLock { pingCount += 1 }
        case 1:
            let id = v["invocationId"]?.string ?? ""
            let call = Call(target: v["target"]?.string ?? "", arguments: v["arguments"]?.array ?? [])
            let reply: Reply = lock.withLock { invoked.append(call); return answers[call.target] ?? .void }
            switch reply {
            case .result(let json): serve(raw: #"{"type":3,"invocationId":"\#(id)","result":\#(json)}"#)
            case .void: serve(raw: #"{"type":3,"invocationId":"\#(id)"}"#)
            case .error(let e): serve(raw: #"{"type":3,"invocationId":"\#(id)","error":"\#(e)"}"#)
            case .silent: break
            case .close: abort()
            }
        default:
            break
        }
    }

    func receive() async throws -> Data {
        try await withCheckedThrowingContinuation { (c: CheckedContinuation<Data, any Error>) in
            let action: (@Sendable () -> Void)? = lock.withLock {
                if !queue.isEmpty { let d = queue.removeFirst(); return { c.resume(returning: d) } }
                if ended { return { c.resume(throwing: WebSocketError.closed) } }
                waiter = c
                return nil
            }
            action?()
        }
    }

    func close() {
        lock.withLock { closes += 1 }
        abort()
    }
}

/// Hands out scripted servers in order, then `fallback`; records when (virtual time) and with which token each was opened.
nonisolated final class FakeServers: @unchecked Sendable {
    private let lock = NSLock()
    private var queue: [FakeHubServer]
    private var all: [FakeHubServer] = []
    private var at: [Int] = []
    private var tokenList: [String] = []
    private let clock: ManualClock
    private let fallback: @Sendable () -> FakeHubServer

    init(_ queue: [FakeHubServer] = [], clock: ManualClock, fallback: @escaping @Sendable () -> FakeHubServer = { FakeHubServer() }) {
        self.queue = queue
        self.clock = clock
        self.fallback = fallback
    }

    var made: [FakeHubServer] { lock.withLock { all } }
    var times: [Int] { lock.withLock { at } }
    var tokens: [String] { lock.withLock { tokenList } }

    var factory: ChannelFactory {
        { [self] _, token in
            let server = lock.withLock { queue.isEmpty ? nil : queue.removeFirst() } ?? fallback()
            lock.withLock { all.append(server); at.append(clock.nowMs()); tokenList.append(token) }
            return server
        }
    }
}

nonisolated final class FakeCredentials: CredentialsStore, @unchecked Sendable {
    private let lock = NSLock()
    private var creds: [String: StoredCredentials] = [:]
    private var wipedIds: [String] = []

    init(hostId: String = "h1", token: String? = "dyson1.tok") {
        if let token { creds[hostId] = StoredCredentials(token: token, fingerprint: String(repeating: "a", count: 64), deviceId: "dev") }
    }

    var wiped: [String] { lock.withLock { wipedIds } }
    func load(hostId: String) -> StoredCredentials? { lock.withLock { creds[hostId] } }
    func wipe(hostId: String) { lock.withLock { creds[hostId] = nil; wipedIds.append(hostId) } }
}

nonisolated final class FakePath: PathMonitoring, @unchecked Sendable {
    private let lock = NSLock()
    private var continuation: AsyncStream<Bool>.Continuation?

    func updates() -> AsyncStream<Bool> {
        AsyncStream { c in
            lock.withLock { continuation = c }
            c.yield(true)
        }
    }

    func send(_ satisfied: Bool) { lock.withLock { continuation }?.yield(satisfied) }
}
