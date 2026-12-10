import Foundation

nonisolated enum HubError: Error, Equatable, Sendable {
    /// A completion carried an error (a `HubException` message such as `unknown_turn`).
    case server(String)
    /// Not connected, or the connection ended while the call was pending.
    case closed
    case handshake(String)
    /// The framed message exceeds the 8 MB client send guard.
    case tooLarge
    /// The result did not decode into the requested type (or the arguments could not be encoded).
    case decoding

    static let unknownTurn = "unknown_turn"
    var isUnknownTurn: Bool { if case .server(let m) = self { m.contains(Self.unknownTurn) } else { false } }
}

nonisolated enum HubCloseReason: Equatable, Sendable {
    /// The server sent a type 7 Close (with its error text, if any).
    case server(String?)
    /// Nothing received for 30 s.
    case silent
    /// The socket failed.
    case transport
    /// `close()` was called.
    case local
}

nonisolated enum HubClientEvent: Equatable, Sendable {
    case push(target: String, arguments: [JSONValue])
    /// Always the last event; the stream finishes after it.
    case closed(HubCloseReason)
}

/// SignalR JSON hub client over a `WebSocketChannel`: handshake, invocation/completion correlation, server pushes as a stream,
/// keep-alive ping after 15 s without sending, dead after 30 s without receiving. One instance per connection attempt.
actor HubClient {
    nonisolated let events: AsyncStream<HubClientEvent>
    private let out: AsyncStream<HubClientEvent>.Continuation
    private let channel: any WebSocketChannel
    private let clock: any AppClock

    /// One-element streams: registered before the frame is sent, so a completion that arrives during the send is buffered.
    private var pending: [String: AsyncThrowingStream<JSONValue?, any Error>.Continuation] = [:]
    private var handshake: CheckedContinuation<Void, any Error>?
    private var nextId = 0
    private var ready = false
    private var closed = false
    private var lastReceiveMs = 0
    private var lastSendMs = 0
    private var readTask: Task<Void, Never>?
    private var pingTask: Task<Void, Never>?

    init(channel: any WebSocketChannel, clock: any AppClock) {
        self.channel = channel
        self.clock = clock
        let s = AsyncStream<HubClientEvent>.makeStream() // unbounded: the one consumer is a plain loop
        events = s.stream
        out = s.continuation
    }

    /// Opens the socket and completes the handshake. Throws `WebSocketError` (upgrade/TLS) or `HubError.handshake`/`.closed`.
    /// Cancelling the caller closes the socket.
    func connect() async throws {
        try await withTaskCancellationHandler {
            try await open()
        } onCancel: { [channel] in
            channel.close()
        }
    }

    private func open() async throws {
        do {
            try await channel.connect()
            try await channel.send(HubFraming.handshake)
        } catch {
            shutdown(.transport)
            throw error
        }
        lastReceiveMs = clock.nowMs()
        lastSendMs = lastReceiveMs
        try await withCheckedThrowingContinuation { (c: CheckedContinuation<Void, any Error>) in
            if closed { return c.resume(throwing: HubError.closed) }
            handshake = c
            readTask = Task { await self.readLoop() }
            pingTask = Task { await self.keepAlive() }
        }
    }

    func close() { shutdown(.local) }

    /// One hub call; arguments are positional (absent optionals are explicit `.null`). A nil result means a void method.
    func invokeRaw(_ target: String, _ arguments: [JSONValue] = []) async throws -> JSONValue? {
        guard ready, !closed else { throw HubError.closed }
        nextId += 1
        let id = String(nextId)
        let frame: Data
        do {
            frame = try HubMessage.encodeInvocation(invocationId: id, target: target, arguments: arguments)
        } catch is HubFramingError {
            throw HubError.tooLarge
        } catch {
            throw HubError.decoding
        }
        let (result, slot) = AsyncThrowingStream<JSONValue?, any Error>.makeStream()
        slot.onTermination = { [weak self] _ in Task { await self?.drop(id) } } // a cancelled caller frees its slot
        pending[id] = slot
        await transmit(frame) // in call order; a failed send shuts down, which fails `slot`
        for try await value in result { return value }
        if Task.isCancelled { throw CancellationError() } // the stream ends early when the caller is cancelled
        throw HubError.closed
    }

    /// Pending calls (tests).
    var pendingCount: Int { pending.count }

    private func drop(_ id: String) { pending.removeValue(forKey: id) }

    func invoke<T: Decodable & Sendable>(_ target: String, _ arguments: [JSONValue] = [], as type: T.Type = T.self) async throws -> T {
        guard let value = try await invokeRaw(target, arguments) else { throw HubError.decoding }
        do { return try value.decoded(T.self) } catch { throw HubError.decoding }
    }

    // MARK: Internals

    private func transmit(_ frame: Data) async {
        do {
            try await channel.send(frame)
            lastSendMs = clock.nowMs()
        } catch {
            shutdown(.transport)
        }
    }

    private func readLoop() async {
        var buffer = HubFrameBuffer()
        while !closed {
            do {
                let data = try await channel.receive()
                lastReceiveMs = clock.nowMs()
                for frame in buffer.append(data) where !closed { handle(frame) }
            } catch {
                shutdown(.transport)
                return
            }
        }
    }

    private func handle(_ frame: Data) {
        guard ready else {
            switch HubMessage.parseHandshakeResponse(frame) {
            case .success:
                ready = true
                handshake?.resume()
                handshake = nil
            case .failure(let e):
                switch e {
                case .rejected(let text): shutdown(.transport, handshakeError: .handshake(text))
                case .malformed: shutdown(.transport, handshakeError: .handshake("malformed"))
                }
            }
            return
        }
        guard let message = HubMessage.parse(frame) else { return }
        switch message {
        case .invocation(_, let target, let arguments):
            out.yield(.push(target: target, arguments: arguments))
        case .completion(let id, let result, let error):
            guard let c = pending.removeValue(forKey: id) else { return }
            if let error { c.finish(throwing: HubError.server(error)) } else { c.yield(result); c.finish() }
        case .ping:
            break
        case .close(let error):
            shutdown(.server(error))
        }
    }

    /// Sleeps until the next deadline (ping due or silence limit), then acts; the deadlines come from the injected clock.
    private func keepAlive() async {
        let pingMs = Int(Contract.keepAliveInterval * 1000)
        let silenceMs = Int(Contract.silenceTimeout * 1000)
        while !closed {
            let now = clock.nowMs()
            let due = min(lastSendMs + pingMs, lastReceiveMs + silenceMs)
            if due > now {
                do { try await clock.sleep(ms: due - now) } catch { return }
                continue
            }
            if now - lastReceiveMs >= silenceMs { return shutdown(.silent) }
            lastSendMs = now
            if ready, let ping = try? HubMessage.encodePing() { await transmit(ping) } // no ping before the handshake is answered
        }
    }

    private func shutdown(_ reason: HubCloseReason, handshakeError: HubError = .closed) {
        guard !closed else { return }
        closed = true
        readTask?.cancel()
        pingTask?.cancel()
        channel.close()
        handshake?.resume(throwing: handshakeError)
        handshake = nil
        for c in pending.values { c.finish(throwing: HubError.closed) }
        pending = [:]
        out.yield(.closed(reason))
        out.finish()
    }
}
