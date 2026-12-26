import Foundation
import Network
import Observation

/// Where the supervisor reads and wipes the bearer token. A wipe deletes the token and the device, and keeps the host known
/// (still listed as paired) with its pin, so it pairs again over the same pin.
nonisolated protocol CredentialsStore: Sendable {
    func load(hostId: String) -> StoredCredentials?
    func wipe(hostId: String)
}

nonisolated struct LiveCredentials: CredentialsStore {
    let tokens: TokenStore
    let hosts: KnownHostsStore
    func load(hostId: String) -> StoredCredentials? { tokens.load(hostId: hostId) }
    /// Token deleted; the known host keeps its pin and `pairedUtc` (`clearPairing`).
    func wipe(hostId: String) {
        tokens.delete(hostId: hostId)
        hosts.clearPairing(id: hostId)
    }
}

/// Network path changes: `true` = a route exists. The first value is the current status, later ones are changes.
nonisolated protocol PathMonitoring: Sendable {
    func updates() -> AsyncStream<Bool>
}

nonisolated struct NWPathMonitoring: PathMonitoring {
    func updates() -> AsyncStream<Bool> {
        AsyncStream(bufferingPolicy: .bufferingNewest(8)) { c in
            let monitor = NWPathMonitor()
            monitor.pathUpdateHandler = { c.yield($0.status == .satisfied) }
            c.onTermination = { _ in monitor.cancel() }
            monitor.start(queue: DispatchQueue(label: "co.entitysystems.dysonremote.path"))
        }
    }
}

typealias MeCall = @Sendable (HostEndpoint, String) async -> ApiResult<MeDto>

private extension ConnState {
    /// Countdown ticks are state, not events.
    var withoutCountdown: ConnState {
        switch self {
        case .reconnecting(let a, _): .reconnecting(attempt: a, nextInS: 0)
        case .rateLimited: .rateLimited(retryInS: 0)
        default: self
        }
    }
}

/// A one-shot wake-up for backoff waits ("retry now", a network change). A signal with nobody waiting is kept for the next wait.
private final class Wake {
    private var flag = false
    private var continuation: AsyncStream<Void>.Continuation?

    func signal() { if let continuation { continuation.yield() } else { flag = true } }
    func clear() { flag = false }

    func wait() async {
        if flag { flag = false; return }
        let (stream, c) = AsyncStream<Void>.makeStream(bufferingPolicy: .bufferingNewest(1))
        continuation = c
        for await _ in stream { break } // ends on a signal or when the waiting task is cancelled
        continuation = nil
    }
}

/// The one hub connection of the app (F13, F14). It owns the loop: connect, `GetServerInfo` version gate, serve pushes, close,
/// back off (full jitter), repeat. Blocking states (`unauthorized`, `identityChanged`, `incompatible`) stop the loop; everything
/// else retries and never wipes the token. `state` / `repository` / `epoch` are current values; the bus carries the changes
/// (`Topics.connection`, `Topics.hub(hostId)`, `Topics.session(id)`).
///
/// UI mapping: `connecting` / `reconnecting` / `rateLimited` / `offline(reason: nil)` (phone has no network) and
/// `offline(reason: "unreachable")` (host refused or timed out, C20) are S0.a banners; `unauthorized` -> S8.a,
/// `identityChanged` -> S8.b, `incompatible` -> S8.c; `idle` = no host or app in the background.
@Observable @MainActor
final class ConnectionSupervisor {
    static let unreachableReason = "unreachable"
    /// `GetServerInfo` must answer within this, or the connection is closed and the loop backs off.
    static let serverInfoTimeoutMs = 10_000
    /// Upgrade 401s in a row whose `GET /me` is inconclusive before the loop blocks on `unauthorized` (the token is kept),
    /// and the least time since the first of them.
    static let maxUnauthorizedRounds = 3
    static let minUnauthorizedMs = 60_000

    private(set) var state: ConnState = .idle
    /// Increments on every successful (re)connect, before `state` becomes `connected`; screens resync when it changes.
    private(set) var epoch = 0
    private(set) var hostId: String?
    /// Non-nil only while `state == .connected`.
    private(set) var repository: RemoteRepository?
    /// False while the phone has no network route.
    private(set) var online = true

    @ObservationIgnored private let bus: AppEventBus
    @ObservationIgnored private let credentials: any CredentialsStore
    @ObservationIgnored private let me: MeCall
    @ObservationIgnored private let channelFactory: ChannelFactory
    @ObservationIgnored private let clock: any AppClock
    @ObservationIgnored private let random: @Sendable () -> Double
    @ObservationIgnored private let wake = Wake()
    @ObservationIgnored private var endpoint: HostEndpoint?
    @ObservationIgnored private var foreground = true
    @ObservationIgnored private var blocked = false
    @ObservationIgnored private var loop: Task<Void, Never>?
    @ObservationIgnored private var generation = 0
    @ObservationIgnored private var resetBackoff = false
    @ObservationIgnored private var revoked = false
    @ObservationIgnored private var currentClient: HubClient?
    @ObservationIgnored private var fakeMode = false
    @ObservationIgnored private var unauthorizedRounds = 0
    @ObservationIgnored private var firstUnauthorizedMs = 0
    /// The Meta root kept subscribed while connected (`keepSubscribed`), re-subscribed on every (re)connect.
    @ObservationIgnored private(set) var keptSession: String?
    /// The kept-subscription calls run one after another (an A -> B -> C switch must not leave B subscribed).
    @ObservationIgnored private var keptTask: Task<Void, Never>?
    @ObservationIgnored private var media: (endpoint: HostEndpoint, bearer: String, client: MediaClient)?

    init(
        bus: AppEventBus,
        credentials: any CredentialsStore,
        me: @escaping MeCall = { ep, token in await HttpClient(endpoint: ep).me(token: token) },
        channelFactory: @escaping ChannelFactory = { URLSessionWebSocketChannel(endpoint: $0, token: $1) },
        clock: any AppClock = SystemClock(),
        random: @escaping @Sendable () -> Double = { Double.random(in: 0..<1) },
        pathMonitor: any PathMonitoring = NWPathMonitoring()
    ) {
        self.bus = bus
        self.credentials = credentials
        self.me = me
        self.channelFactory = channelFactory
        self.clock = clock
        self.random = random
        let updates = pathMonitor.updates()
        Task { [weak self] in // ends when the monitor's stream does, or on the first update after the supervisor is gone
            var initial = true
            for await satisfied in updates {
                guard let self else { return }
                self.pathChanged(satisfied, initial: initial)
                initial = false
            }
        }
    }

    /// A supervisor with a canned state and no networking, for `-DysonFakeMode` and UI tests. `connect(to:)` only records the host.
    static func fake(
        bus: AppEventBus = AppEventBus(), hostId: String? = "fake", state: ConnState = .connected,
        repository: RemoteRepository? = nil
    ) -> ConnectionSupervisor {
        let s = ConnectionSupervisor(bus: bus, credentials: NoCredentials(), pathMonitor: IdlePath())
        s.fakeMode = true
        s.hostId = hostId
        s.state = state
        s.repository = state == .connected ? (repository ?? .fake(hostId: hostId ?? "fake", bus: bus)) : nil
        return s
    }

    /// The pinned media client (C32) of the active host; nil with no host, no token or (fake mode) no connection. One pinned
    /// session per endpoint and token, reused until the connection state leaves `connected`.
    var mediaClient: MediaClient? {
        if fakeMode { return state == .connected ? MediaClient.fake() : nil }
        guard let ep = endpoint else { return nil }
        if let m = media, m.endpoint == ep { return m.client } // no Keychain read per request
        guard let bearer = credentials.load(hostId: ep.id)?.token else { return nil }
        let client = MediaClient.live(endpoint: ep, bearer: bearer)
        media = (ep, bearer, client)
        return client
    }

    // MARK: Control

    /// Makes `ep` the active host. A new endpoint, or a retry after a block (re-pair), restarts the loop.
    func connect(to ep: HostEndpoint) {
        if ep.id != hostId { keptSession = nil } // another desktop: its Meta root is not ours (the old socket closes below)
        if fakeMode { hostId = ep.id; return }
        if ep == endpoint && !blocked { return }
        stopLoop()
        endpoint = ep
        hostId = ep.id
        blocked = false
        setState(.idle)
        reconcile()
    }

    /// The user left the host (S1 Hosts, Forget): the connection ends, no retry.
    func disconnect(reason: DisconnectReason) {
        let id = hostId
        keptSession = nil // the socket closes, so the server drops the subscription with it
        stopLoop()
        endpoint = nil
        blocked = false
        if !fakeMode { bus.publish(Topics.connection, .userDisconnect(hostId: id, reason: reason)) }
        hostId = nil
        setState(.idle)
    }

    /// scenePhase `.background`: closes the hub cleanly. No keep-alive: no `beginBackgroundTask`, no background modes (iOS has
    /// no background connection, no relay / APNs; user decision 2026-12-09, F35 / F36 n/a). `enterForeground` reconnects at once
    /// and the new `epoch` makes screens resync.
    func enterBackground() {
        foreground = false
        reconcile()
    }

    /// scenePhase `.active`: connects again; the new `epoch` tells screens to catch up.
    func enterForeground() {
        foreground = true
        reconcile()
    }

    /// Keeps `sessionId` (the last opened Meta root) subscribed while connected, so its `TurnUpserted` / `MetaAgentsChanged`
    /// reach `AttentionNotifier` when the conversation is off screen (the server pushes only to subscribed sessions). One at a
    /// time: a new one replaces the old. Uses the repository's per-owner refcount, so a closing conversation's Unsubscribe does
    /// not end it. Released on `disconnect` and on a switch to another desktop; the background close drops it on the server and
    /// the foreground reconnect subscribes again.
    /// The same id again re-sends Subscribe (idempotent on the server), so a failed one is retried when the Meta root reappears.
    func keepSubscribed(_ sessionId: String?) {
        let old = keptSession == sessionId ? nil : keptSession
        keptSession = sessionId
        guard let repo = repository else { return }
        chainKept {
            if let old { try? await repo.unsubscribe(old, owner: self) }
            if let sessionId { try? await repo.subscribe(sessionId, owner: self) }
        }
    }

    private func chainKept(_ work: @escaping @MainActor () async -> Void) {
        let previous = keptTask
        keptTask = Task {
            await previous?.value
            await work()
        }
    }

    /// "Retry now": skips the current wait; also lifts a version block so the next try can succeed after an update.
    func retryNow() {
        wake.signal()
        if case .incompatible = state {
            blocked = false
            stopLoop()
            setState(.idle)
            reconcile()
        }
    }

    // MARK: State

    private func setState(_ s: ConnState) {
        let changed = s.withoutCountdown != state.withoutCountdown
        state = s
        if s != .connected { repository = nil; media?.client.invalidate(); media = nil } // the client is rebuilt on the next `mediaClient` read (new token after a re-pair)
        if changed { bus.publish(Topics.connection, .hubConnection(hostId: hostId, state: s, epoch: epoch)) }
    }

    private func set(_ gen: Int, _ s: ConnState) {
        if gen == generation { setState(s) }
    }

    private func block(_ gen: Int, _ s: ConnState) {
        guard gen == generation else { return }
        blocked = true
        setState(s)
    }

    private func stopLoop() {
        generation += 1
        loop?.cancel()
        loop = nil
        if let c = currentClient { Task { await c.close() } }
    }

    private func reconcile() {
        guard !fakeMode else { return }
        guard let ep = endpoint, foreground else {
            stopLoop()
            if !blocked { setState(.idle) }
            return
        }
        guard !blocked, loop == nil else { return }
        let gen = generation
        loop = Task { [weak self] in await self?.run(ep, gen: gen) }
    }

    private func pathChanged(_ satisfied: Bool, initial: Bool) {
        online = satisfied
        guard !initial else { return }
        resetBackoff = true
        wake.signal()
    }

    /// `Revoked()` arrives before the server's abort: block and wipe now so the close that follows is not retried.
    private func handleRevoked(_ gen: Int) {
        guard gen == generation, let ep = endpoint else { return }
        revoked = true
        credentials.wipe(hostId: ep.id)
        block(gen, .unauthorized)
        if let c = currentClient { Task { await c.close() } }
    }

    // MARK: Loop

    private enum Attempt {
        case stop
        case unreachable
        case rateLimited(Int)
        case ended(livedMs: Int)
    }

    private func run(_ ep: HostEndpoint, gen: Int) async {
        defer { if gen == generation { loop = nil } }
        var attempt = 0
        var quick = 0
        unauthorizedRounds = 0
        wake.clear()
        while gen == generation && !Task.isCancelled {
            if resetBackoff { attempt = 0; quick = 0; resetBackoff = false }
            if !online {
                set(gen, .offline(reason: nil))
                await wake.wait()
                continue
            }
            guard let creds = credentials.load(hostId: ep.id) else { return block(gen, .unauthorized) }
            set(gen, .connecting)
            switch await attemptConnection(ep, creds, gen: gen) {
            case .stop:
                return
            case .rateLimited(let s):
                await wait(ms: s * 1000, gen: gen) { set(gen, .rateLimited(retryInS: $0)) }
            case .unreachable:
                let ms = Int(Backoff.delay(attempt: attempt, random: random) * 1000)
                attempt += 1
                await wait(ms: ms, gen: gen) { _ in set(gen, .offline(reason: Self.unreachableReason)) }
            case .ended(let lived):
                if lived >= 60_000 { attempt = 0; quick = 0 } // stayed up: the next close starts the schedule over
                quick = lived < 1000 ? quick + 1 : 0
                if quick >= 3 { attempt = max(attempt, 5) } // a server that keeps closing us: stay on the 30 s step
                let ms = Int(Backoff.delay(attempt: attempt, random: random) * 1000)
                attempt += 1
                let n = attempt
                await wait(ms: ms, gen: gen) { set(gen, .reconnecting(attempt: n, nextInS: $0)) }
            }
        }
    }

    /// One connection: handshake, version gate, serve pushes until it closes. Always closes the client.
    private func attemptConnection(_ ep: HostEndpoint, _ creds: StoredCredentials, gen: Int) async -> Attempt {
        let client = HubClient(channel: channelFactory(ep, creds.token), clock: clock)
        currentClient = client
        revoked = false
        let result = await connectAndServe(ep, creds, client, gen: gen)
        if currentClient === client { currentClient = nil }
        // `.ended` means the events stream finished, which only happens after the client shut down: nothing to close, and no
        // suspension before `run` publishes `reconnecting` (never `connected` with a repository over a closed client).
        if case .ended = result { return result }
        await client.close()
        return result
    }

    private func connectAndServe(_ ep: HostEndpoint, _ creds: StoredCredentials, _ client: HubClient, gen: Int) async -> Attempt {
        do {
            try await client.connect()
        } catch {
            guard gen == generation, !Task.isCancelled else { return .stop }
            if case .upgradeRejected(401, _)? = error as? WebSocketError {} else { unauthorizedRounds = 0 } // "in a row"
            switch error as? WebSocketError {
            case .pinMismatch?: block(gen, .identityChanged); return .stop
            case .upgradeRejected(401, _)?: return await classifyUnauthorized(ep, creds, gen: gen)
            case .upgradeRejected(429, let retry)?: return .rateLimited(min(max(retry ?? 60, 1), 3600))
            default: return .unreachable // refused, timeout, 5xx, handshake rejected: remote access may be off (C20)
            }
        }
        guard gen == generation else { return .stop }

        let repo = RemoteRepository(hostId: ep.id, bus: bus, client: client) { [weak self] in self?.handleRevoked(gen) }
        let startMs = clock.nowMs()
        var dropped = false
        // A server that never answers `GetServerInfo` must not hold the loop: closing fails the call as `closed` (a backoff).
        let watchdog = Task { [clock] in
            guard (try? await clock.sleep(ms: Self.serverInfoTimeoutMs)) != nil, !Task.isCancelled else { return }
            await client.close()
        }
        do {
            let info = try await repo.getServerInfo()
            watchdog.cancel()
            if ApiCompatibility.check(serverApi: info.api) != .compatible {
                block(gen, .incompatible(serverApi: info.api))
                return .stop
            }
        } catch HubError.closed {
            dropped = true // closed right after the handshake (the 4th connection of a device): a backoff, never "revoked"
        } catch {
            // The double check is harmless when it cannot run.
        }
        watchdog.cancel()
        guard gen == generation else { return .stop }
        if !dropped {
            wake.clear() // stale wake-ups must not cut the next wait
            unauthorizedRounds = 0
            epoch += 1
            repository = repo
            setState(.connected)
            if let kept = keptSession { chainKept { try? await repo.subscribe(kept, owner: self) } }
        }
        for await event in client.events {
            if case .push(let target, let arguments) = event { repo.route(target: target, arguments: arguments) }
        }
        if revoked || gen != generation || Task.isCancelled { return .stop }
        return .ended(livedMs: clock.nowMs() - startMs)
    }

    /// Upgrade 401: `GET /me` tells `revoked` / `invalid_token` (wipe the token, keep the pin) from a network failure (retry).
    /// Any other answer (401 with another or no title, 403, 404...) retries, then blocks without wiping after
    /// `maxUnauthorizedRounds` upgrade 401s in a row spanning at least `minUnauthorizedMs`.
    private func classifyUnauthorized(_ ep: HostEndpoint, _ creds: StoredCredentials, gen: Int) async -> Attempt {
        let result = await me(ep, creds.token)
        guard gen == generation, !Task.isCancelled else { return .stop }
        switch result {
        case .unauthorized(let p) where p?.title == ProblemDetails.revoked || p?.title == ProblemDetails.invalidToken:
            credentials.wipe(hostId: ep.id)
            block(gen, .unauthorized)
            return .stop
        case .pinMismatch:
            block(gen, .identityChanged)
            return .stop
        case .rateLimited(let s, _):
            return .rateLimited(s)
        case .unreachable, .serverError, .ok:
            return .unreachable
        default:
            unauthorizedRounds += 1
            if unauthorizedRounds == 1 { firstUnauthorizedMs = clock.nowMs() }
            guard unauthorizedRounds >= Self.maxUnauthorizedRounds, clock.nowMs() - firstUnauthorizedMs >= Self.minUnauthorizedMs else {
                return .unreachable
            }
            block(gen, .unauthorized)
            return .stop
        }
    }

    /// Waits `ms` in steps of at most 1 s, publishing the whole seconds left; a wake-up (retry now, network change) ends it early.
    private func wait(ms: Int, gen: Int, publish: (Int) -> Void) async {
        let end = clock.nowMs() + ms
        while gen == generation && !Task.isCancelled {
            let left = end - clock.nowMs()
            publish((left + 999) / 1000)
            if left <= 0 { return }
            let clock = self.clock, wake = self.wake
            let woken = await withTaskGroup(of: Bool.self) { group in
                group.addTask { _ = try? await clock.sleep(ms: min(left, 1000)); return false }
                group.addTask { await wake.wait(); return true }
                let first = await group.next() ?? false
                group.cancelAll()
                return first
            }
            if woken { return }
        }
    }
}

private nonisolated struct NoCredentials: CredentialsStore {
    func load(hostId: String) -> StoredCredentials? { nil }
    func wipe(hostId: String) {}
}

private nonisolated struct IdlePath: PathMonitoring {
    func updates() -> AsyncStream<Bool> { AsyncStream { $0.yield(true); $0.finish() } }
}
