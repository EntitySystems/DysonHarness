import Foundation

/// Pure pairing state machine (C4-C7, C10, C19, C20). It owns no I/O: `handle` takes an event and returns the effects the
/// driver (`PairingClient`) must run. Time is passed in as monotonic milliseconds.
nonisolated struct PairingStateMachine: Equatable, Sendable {
    enum State: Equatable, Sendable {
        case idle, requesting
        /// `rateLimitedInS` is the inline `pair_rate_limited` line while a poll was answered 429.
        case waiting(code: String, rateLimitedInS: Int?)
        case accepted(deviceId: String)
        case denied, expired
        /// 404 on poll: unknown, cancelled or already delivered. Never polled again.
        case ended
        case rateLimited(retryInS: Int, tooManyPending: Bool)
        case unreachable, failed, cancelled
        /// The pin did not match (S8.b): nothing was sent.
        case identityChanged
    }

    enum Event: Equatable, Sendable {
        case start(nowMs: Int)
        case created(ApiResult<AuthRequestCreated>, nowMs: Int)
        case polled(ApiResult<AuthPoll>, nowMs: Int)
        /// Result of saving the delivered token.
        case persisted(Bool)
        case tick(nowMs: Int)
        case retry(nowMs: Int)
        case cancel
    }

    enum Effect: Equatable, Sendable {
        case create
        /// Rate-limited create: wait, then send `.start` again.
        case restart(afterMs: Int)
        case poll(afterMs: Int)
        /// Save `{token, fingerprint, deviceId}` before reporting `accepted`.
        case persist(token: String, deviceId: String)
        case delete(ticketId: String)
    }

    static let pollRangeMs = 1_000...10_000
    static let maxNetworkFailures = 3

    private(set) var state: State = .idle
    private(set) var ticketId: String?
    private var deadlineMs = 0
    private var defaultPollMs = 2_000
    private var lastDelayMs = 2_000
    private var failures = 0
    private var persisting = false

    var isPersisting: Bool { persisting }
    private var isActive: Bool {
        switch state {
        case .requesting, .waiting: true
        default: false
        }
    }

    static func clampPoll(_ ms: Int) -> Int { min(max(ms, pollRangeMs.lowerBound), pollRangeMs.upperBound) }

    mutating func handle(_ event: Event) -> [Effect] {
        switch event {
        case .start:
            guard !isActive, !persisting else { return [] }
            ticketId = nil
            state = .requesting
            return [.create]

        case .created(let result, let now):
            guard state == .requesting else { return [] }
            switch result {
            case .ok(let c):
                guard Contract.isValidTicketId(c.ticketId) else { state = .failed; return [] }
                ticketId = c.ticketId
                deadlineMs = now + max(c.expiresInMs, 1_000)
                defaultPollMs = Self.clampPoll(c.pollAfterMs)
                lastDelayMs = defaultPollMs
                lastCode = c.pairingCode
                failures = 0
                state = .waiting(code: c.pairingCode, rateLimitedInS: nil)
                return [.poll(afterMs: lastDelayMs)]
            case .rateLimited(let s, let pending):
                state = .rateLimited(retryInS: s, tooManyPending: pending)
                return [.restart(afterMs: s * 1000)]
            case .unreachable: state = .unreachable
            case .pinMismatch: state = .identityChanged
            default: state = .failed
            }
            return []

        case .polled(let result, let now):
            guard case .waiting(let code, _) = state, !persisting else { return [] }
            // A token the server already delivered is honoured even a moment past our local deadline.
            if now >= deadlineMs, result.value?.status != "accepted" { return expire() }
            switch result {
            case .ok(let poll): return handlePoll(poll, code: code)
            case .notFound:
                ticketId = nil
                state = .ended
            case .rateLimited(let s, _):
                state = .waiting(code: code, rateLimitedInS: s)
                return [.poll(afterMs: s * 1000)]
            case .unreachable:
                failures += 1
                if failures >= Self.maxNetworkFailures { state = .unreachable; return [] }
                return [.poll(afterMs: lastDelayMs)]
            case .pinMismatch: state = .identityChanged
            default: state = .failed
            }
            return []

        case .persisted(let ok):
            guard persisting else { return [] }
            persisting = false
            if ok, case .waiting = state, let id = deliveredDeviceId { state = .accepted(deviceId: id) } else { state = .failed }
            deliveredDeviceId = nil
            return []

        case .tick(let now):
            guard case .waiting = state, !persisting, now >= deadlineMs else { return [] }
            return expire()

        case .retry(let now):
            guard ticketId != nil, state == .unreachable || state == .failed else { return handle(.start(nowMs: now)) }
            if now >= deadlineMs { return expire() }
            failures = 0
            state = .waiting(code: lastCode, rateLimitedInS: nil)
            return [.poll(afterMs: lastDelayMs)]

        case .cancel:
            guard !persisting else { return [] }
            var effects: [Effect] = []
            if let t = ticketId { effects = [.delete(ticketId: t)]; ticketId = nil }
            switch state {
            case .requesting, .waiting, .unreachable, .failed, .idle, .rateLimited: state = .cancelled
            default: break
            }
            return effects
        }
    }

    private var deliveredDeviceId: String?
    private var lastCode = ""

    private mutating func expire() -> [Effect] {
        ticketId = nil
        state = .expired
        return []
    }

    private mutating func handlePoll(_ poll: AuthPoll, code: String) -> [Effect] {
        failures = 0
        lastCode = code
        switch poll.status {
        case "pending":
            lastDelayMs = Self.clampPoll(poll.retryAfterMs ?? defaultPollMs)
            state = .waiting(code: code, rateLimitedInS: nil)
            return [.poll(afterMs: lastDelayMs)]
        case "denied": ticketId = nil; state = .denied
        case "expired": ticketId = nil; state = .expired
        case "accepted":
            ticketId = nil // delivered exactly once: nothing left to DELETE
            guard let token = poll.token, Contract.isValidToken(token), let deviceId = poll.deviceId, !deviceId.isEmpty else {
                state = .failed
                return []
            }
            persisting = true
            deliveredDeviceId = deviceId
            return [.persist(token: token, deviceId: deviceId)]
        default: state = .failed
        }
        return []
    }
}
