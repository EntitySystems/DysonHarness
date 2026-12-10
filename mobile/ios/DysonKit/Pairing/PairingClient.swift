import Foundation

/// Drives a `PairingStateMachine` over an `HttpClient` (F7-F10). Time and sleeping are injectable. The token is saved through
/// `save` *before* the state becomes `.accepted`. `deviceName` must already be valid (`Contract.sanitizeDeviceName`).
actor PairingClient {
    typealias Save = @Sendable (_ token: String, _ deviceId: String) async -> Bool

    private let http: HttpClient
    private let deviceName: String
    private let appVersion: String
    private let clock: AppClock
    private let save: Save
    private let onState: @Sendable (PairingStateMachine.State) -> Void
    private var machine = PairingStateMachine()
    private var worker: Task<Void, Never>?

    init(
        http: HttpClient, deviceName: String, appVersion: String, clock: AppClock = SystemClock(),
        save: @escaping Save, onState: @escaping @Sendable (PairingStateMachine.State) -> Void
    ) {
        self.http = http
        self.deviceName = deviceName
        self.appVersion = appVersion
        self.clock = clock
        self.save = save
        self.onState = onState
    }

    var state: PairingStateMachine.State { machine.state }
    var ticketId: String? { machine.ticketId }

    /// "Request access" and "Request again".
    func start() async { await feed(.start(nowMs: clock.nowMs())) }

    /// Retry after `unreachable` / `failed`: resumes the same ticket when there is one (C6), else requests again.
    func retry() async { await feed(.retry(nowMs: clock.nowMs())) }

    /// Leaving the screen while pending: stops work and sends a best-effort `DELETE` for the ticket (awaited).
    func cancel() async {
        if machine.state != .requesting { worker?.cancel() } // an in-flight create finishes so its ticket can be deleted
        await feed(.cancel)
    }

    private func feed(_ event: PairingStateMachine.Event) async {
        let before = machine.state
        let effects = machine.handle(event)
        if machine.state != before { onState(machine.state) }
        for effect in effects { await perform(effect) }
        // A ticket created after the user left is deleted too.
        if case .created(.ok(let c), _) = event, machine.state == .cancelled { _ = await http.cancelAuthRequest(ticketId: c.ticketId) }
    }

    private func perform(_ effect: PairingStateMachine.Effect) async {
        switch effect {
        case .create:
            let http = http, name = deviceName, version = appVersion
            work { me in
                let r = await http.createAuthRequest(deviceName: name, appVersion: version)
                await me.feed(.created(r, nowMs: me.clock.nowMs()))
            }
        case .restart(let ms):
            work { me in
                guard (try? await me.clock.sleep(ms: ms)) != nil else { return }
                await me.feed(.start(nowMs: me.clock.nowMs()))
            }
        case .poll(let ms):
            guard let ticket = machine.ticketId else { return }
            let http = http
            work { me in
                guard (try? await me.clock.sleep(ms: ms)) != nil else { return }
                let r = await http.pollAuthRequest(ticketId: ticket)
                await me.feed(.polled(r, nowMs: me.clock.nowMs()))
            }
        case .persist(let token, let deviceId):
            let save = save
            work { me in await me.feed(.persisted(await save(token, deviceId))) }
        case .delete(let ticket):
            worker?.cancel()
            _ = await http.cancelAuthRequest(ticketId: ticket)
        }
    }

    /// Replaces the single in-flight step.
    private func work(_ body: @escaping @Sendable (PairingClient) async -> Void) {
        let previous = worker
        previous?.cancel()
        worker = Task { [self] in await body(self) }
    }
}
