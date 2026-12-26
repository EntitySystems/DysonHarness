import Foundation

nonisolated enum WebSocketError: Error, Equatable, Sendable {
    /// The HTTP upgrade was answered with a non-101 status (401 auth, 429 rate limit, 5xx ...).
    case upgradeRejected(status: Int, retryAfterS: Int?)
    /// The server certificate did not match the pin; nothing was sent.
    case pinMismatch
    /// Refused, timed out, DNS, TLS other than the pin.
    case unreachable
    /// The socket is closed (send/receive after close or a transport failure).
    case closed
}

/// One WebSocket, text frames carrying the SignalR JSON protocol. The hub client owns the framing; this only moves bytes.
nonisolated protocol WebSocketChannel: Sendable {
    /// Opens the socket (the upgrade carries the bearer token). Throws `WebSocketError`.
    func connect() async throws
    /// Must return or throw once `close()` has been called (the hub client awaits it inside calls).
    func send(_ data: Data) async throws
    /// The next WebSocket message (text or binary as bytes). Throws `WebSocketError.closed` when the socket ends.
    func receive() async throws -> Data
    /// Idempotent; makes pending `receive` calls throw.
    func close()
}

typealias ChannelFactory = @Sendable (HostEndpoint, String) -> any WebSocketChannel

/// `URLSessionWebSocketTask` straight to `wss://host:port/hubs/remote` (skipNegotiation) with the pinned delegate and
/// `Authorization: Bearer` on the upgrade.
nonisolated final class URLSessionWebSocketChannel: WebSocketChannel, @unchecked Sendable { // URLSession objects are thread-safe
    private let delegate: PinnedSessionDelegate
    private let session: URLSession
    private let task: URLSessionWebSocketTask?

    init(endpoint: HostEndpoint, token: String) {
        let delegate = PinnedSessionDelegate(pin: endpoint.fingerprint)
        let config = URLSessionConfiguration.ephemeral
        config.httpCookieStorage = nil
        config.urlCache = nil
        let session = URLSession(configuration: config, delegate: delegate, delegateQueue: nil)
        var task: URLSessionWebSocketTask?
        if HostEndpoint.isValidHost(endpoint.address),
           let url = URL(string: "wss://\(HostEndpoint.authorityHost(endpoint.address)):\(endpoint.port)\(Contract.hubPath)") {
            var request = URLRequest(url: url, timeoutInterval: 5)
            request.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
            request.setValue(HttpClient.userAgent, forHTTPHeaderField: "User-Agent")
            task = session.webSocketTask(with: request)
            task?.maximumMessageSize = 64 * 1024 * 1024 // the hub accepts 50 MB
        }
        self.delegate = delegate
        self.session = session
        self.task = task
    }

    func connect() async throws {
        guard let task else { throw WebSocketError.unreachable }
        task.resume()
        do {
            // A ping's pong only arrives once the upgrade succeeded; a rejected upgrade fails it and leaves `task.response`.
            try await withCheckedThrowingContinuation { (c: CheckedContinuation<Void, any Error>) in
                task.sendPing { error in
                    if let error { c.resume(throwing: error) } else { c.resume() }
                }
            }
        } catch {
            if delegate.consumeMismatch() { throw WebSocketError.pinMismatch }
            if let http = task.response as? HTTPURLResponse, http.statusCode != 101 {
                let retry = http.value(forHTTPHeaderField: "Retry-After").flatMap { Int($0.trimmingCharacters(in: .whitespaces)) }
                throw WebSocketError.upgradeRejected(status: http.statusCode, retryAfterS: retry)
            }
            throw WebSocketError.unreachable
        }
    }

    func send(_ data: Data) async throws {
        guard let task else { throw WebSocketError.closed }
        do { try await task.send(.string(String(decoding: data, as: UTF8.self))) } catch { throw WebSocketError.closed }
    }

    func receive() async throws -> Data {
        guard let task else { throw WebSocketError.closed }
        do {
            switch try await task.receive() {
            case .data(let d): return d
            case .string(let s): return Data(s.utf8)
            @unknown default: return Data()
            }
        } catch {
            throw WebSocketError.closed
        }
    }

    func close() {
        task?.cancel(with: .normalClosure, reason: nil)
        session.invalidateAndCancel()
    }
}
