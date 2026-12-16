import Foundation
import Security

/// Launch arguments of `-DysonFakeMode` (UI tests and screenshots): canned hosts, a scripted pairing server and a fake hub.
///   -DysonFakePairing accept|denied|pending   outcome of the fake pairing (default accept, after three pending polls)
///   -DysonFakeBlocked revoked|identity        start on S4 of a paired host whose connection is blocked (S8.a / S8.b)
///   -DysonFakeStart pairing|waiting|manual|about|workdirs|sessions|meta   open a screen at launch (the root view reads it):
///       sessions = S5 of work directory w1; meta = the Meta root conversation `meta-w1` (S6) of w1
///   -DysonFakeNotif ask   the notification permission reads "never asked" (S4.d shows; Allow turns it on without a system
///       alert). Default: on (no S4.d). Fake mode never touches UNUserNotificationCenter.
///   -DysonFakePanel agents|plans|questions|plan   with `meta`: open the S10 panel on that tab, or plan 14's S10.f sheet
///   -DysonFakeDashboard   with `meta`: an A2UI dashboard surface (StatGroup, BarChart, Table, SubagentTasks, PipelineRun…)
///       becomes the newest turn (screenshots; read by `FakeHub`)
/// The fake hub (`FakeHub`) is stateful: Meta root `meta-<dirId>` with every row kind, classic `s-fix-ci` (busy, 2 queued) and
/// `s-plan`; a prompt sent while idle runs ~6 s then answers, while busy it is queued; Stop (`CancelPrompt`) ends the running turn only (queued turns stay
/// queued and the next one starts, as on the desktop).
nonisolated struct FakeOptions: Equatable, Sendable {
    var pairing = "accept"
    var blocked: String?
    var start: String?
    var notif: String?
    var panel: String?

    static func parse(_ args: [String]) -> FakeOptions? {
        guard args.contains("-DysonFakeMode") else { return nil }
        func value(_ key: String) -> String? {
            guard let i = args.firstIndex(of: key), args.indices.contains(i + 1) else { return nil }
            return args[i + 1]
        }
        let start = value("-DysonFakeStart")
        return FakeOptions(
            pairing: start == "waiting" ? "pending" : value("-DysonFakePairing") ?? "accept", blocked: value("-DysonFakeBlocked"), start: start,
            notif: value("-DysonFakeNotif"), panel: value("-DysonFakePanel"))
    }
}

/// Everything the screens depend on, live or fake.
struct AppEnvironment {
    var tokens: TokenStore
    var hosts: KnownHostsStore
    var bus: AppEventBus
    var discover: @Sendable () -> AsyncStream<Discovery>
    var resolve: @Sendable (DiscoveredHost) async -> (address: String, port: Int)?
    var probe: @Sendable (_ address: String, _ port: Int) async -> ManualProbeResult
    /// A pinned REST client for a host (pairing, `DELETE /me`).
    var http: @Sendable (HostEndpoint) -> HttpClient
    var appVersion: String
    var fake: FakeOptions?
    var makeSupervisor: @MainActor () -> ConnectionSupervisor
    /// S12 settings (F34, F37).
    var settings: SettingsStore
    /// Attention notifications (F37); started by `live()`. The root view feeds it `setVisibleSession` / `remember`.
    var notifier: AttentionNotifier
    /// Notification permission and the `UNUserNotificationCenter` delegate (installed by `live()`).
    var notifications: NotificationRouter

    /// One per process: built on first use (`AppRootView.prepare()` from the App's init, so the notification delegate is set
    /// before launch finishes and a cold-start tap reaches it), then shared by every `AppRootView` init.
    @MainActor private static let shared: AppEnvironment = {
        if let o = FakeOptions.parse(ProcessInfo.processInfo.arguments) { return fake(o) }
        return live()
    }()

    static func current() -> AppEnvironment { shared }

    static var bundleVersion: String { Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0" }

    static func live() -> AppEnvironment {
        let tokens = TokenStore(), hosts = KnownHostsStore(), bus = AppEventBus(), browser = HostBrowser()
        tokens.purgeOnFirstLaunch()
        let settings = SettingsStore()
        let notifier = AttentionNotifier(bus: bus, settings: settings)
        let notifications = NotificationRouter(bus: bus)
        notifier.start()
        notifications.install()
        return AppEnvironment(
            tokens: tokens, hosts: hosts, bus: bus,
            discover: { browser.discover() },
            resolve: { await browser.resolve($0) },
            probe: { await ManualHostProbe().probe(address: $0, port: $1) },
            http: { HttpClient(endpoint: $0) },
            appVersion: bundleVersion, fake: nil,
            makeSupervisor: { ConnectionSupervisor(bus: bus, credentials: LiveCredentials(tokens: tokens, hosts: hosts)) },
            settings: settings, notifier: notifier, notifications: notifications)
    }

    /// A pairing client for `host`; the token is saved (Keychain + known host marked paired) before `accepted`.
    func makePairingClient(
        host: KnownHost, deviceName: String, clock: any AppClock = SystemClock(),
        onState: @escaping @Sendable (PairingStateMachine.State) -> Void
    ) -> PairingClient {
        let tokens = tokens, hosts = hosts
        return PairingClient(http: http(host.endpoint), deviceName: deviceName, appVersion: appVersion, clock: clock, save: { token, deviceId in
            let creds = StoredCredentials(token: token, fingerprint: host.fingerprint, deviceId: deviceId)
            guard tokens.save(creds, hostId: host.id) == errSecSuccess else { return false }
            hosts.markPaired(id: host.id, deviceId: deviceId, deviceName: deviceName)
            return true
        }, onState: onState)
    }

    // MARK: Fake mode

    static let fakeSuite = "co.entitysystems.dysonremote.fake"

    static func fake(_ o: FakeOptions) -> AppEnvironment {
        let tokens = TokenStore(service: fakeSuite)
        tokens.deleteAll()
        UserDefaults.standard.removePersistentDomain(forName: fakeSuite)
        // The S6.l open mode lives in .standard (@AppStorage): fake mode and UI tests start in Auto.
        UserDefaults.standard.removeObject(forKey: ConversationModel.hudManualKey)
        let hosts = KnownHostsStore(defaults: UserDefaults(suiteName: fakeSuite) ?? .standard)
        let bus = AppEventBus()
        // Deterministic for UI tests: fresh settings, a notifier that never posts (and is not started), no system permission calls.
        let settings = SettingsStore(defaults: UserDefaults(suiteName: fakeSuite) ?? .standard)
        let notifier = AttentionNotifier(bus: bus, settings: settings, post: { _ in })
        let notifications = NotificationRouter(bus: bus, fakePermission: o.notif == "ask" ? .notDetermined : .on)
        let officeFp = String(repeating: "3f9a", count: 16), studioFp = String(repeating: "c41e", count: 16)

        // A paired desktop (no token unless blocked: S1 shows it offline) and two on the network.
        hosts.savePendingPin(id: "office", name: "Office PC", address: "192.168.1.20", port: Contract.defaultPort, fingerprint: officeFp, api: Contract.apiMajor)
        hosts.markPaired(id: "office", deviceId: "fake-device", deviceName: "iPhone (Dyson Remote)", at: Date().addingTimeInterval(-3600))
        if o.start == "pairing" || o.start == "waiting" {
            hosts.savePendingPin(id: "studio", name: "Studio PC", address: "192.168.1.30", port: Contract.defaultPort, fingerprint: studioFp, api: Contract.apiMajor)
        }
        var state = ConnState.connected
        if let b = o.blocked {
            tokens.save(StoredCredentials(token: "dyson1.fake", fingerprint: officeFp, deviceId: "fake-device"), hostId: "office")
            state = b == "identity" ? .identityChanged : .unauthorized
        }
        let found = [
            DiscoveredHost(id: "studio", name: "Studio PC", ver: "1.4.0", api: Contract.apiMajor, fp: studioFp, incompatible: nil, endpoints: []),
            DiscoveredHost(id: "old", name: "Old Laptop", ver: "0.9.2", api: 0, fp: nil, incompatible: .api, endpoints: []),
        ]
        let dirs = [
            WorkDirectoryDto(id: "w1", name: "DysonHarness", path: "E:\\AIDev\\DysonHarness", lastOpenedUtc: nil),
            WorkDirectoryDto(id: "w2", name: "website", path: "E:\\Projects\\website", lastOpenedUtc: nil),
            WorkDirectoryDto(id: "w3", name: "notes", path: "C:\\Users\\me\\notes", lastOpenedUtc: nil),
        ]
        let outcome = o.pairing
        let blockedState = state
        return AppEnvironment(
            tokens: tokens, hosts: hosts, bus: bus,
            discover: { AsyncStream { $0.yield(Discovery(hosts: found, status: .ready)) } },
            resolve: { _ in ("192.168.1.30", Contract.defaultPort) },
            probe: { address, _ in
                try? await Task.sleep(for: .milliseconds(300))
                let fp = String(repeating: "7be0", count: 16)
                return .ok(info: InfoDto(id: "manual", name: address, ver: "1.4.0", api: Contract.apiMajor, fingerprint: fp), fingerprint: fp)
            },
            http: { HttpClient(address: $0.address, port: $0.port, transport: FakePairingTransport(outcome: outcome)) },
            appVersion: bundleVersion, fake: o,
            makeSupervisor: {
                .fake(bus: bus, hostId: "office", state: blockedState, repository: .fake(hostId: "office", bus: bus, workDirectories: dirs))
            },
            settings: settings, notifier: notifier, notifications: notifications)
    }
}

/// The desktop's pairing endpoints, scripted: create -> three `pending` polls (S3.b stays visible for a few seconds) -> the
/// configured outcome. Everything else is 204.
nonisolated final class FakePairingTransport: HttpTransport, @unchecked Sendable {
    private let outcome: String
    private let lock = NSLock()
    private var polls = 0

    init(outcome: String) { self.outcome = outcome }

    func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        try await Task.sleep(for: .milliseconds(200))
        var status = 204
        var body = ""
        let path = request.url?.path ?? ""
        switch request.httpMethod ?? "GET" {
        case "POST" where path.hasSuffix("/auth/requests"):
            status = 200
            body = #"{"ticketId":"\#(String(repeating: "f", count: 43))","pairingCode":"482913","pollAfterMs":1000,"expiresInMs":300000}"#
        case "GET" where path.contains("/auth/requests/"):
            let n = lock.withLock { polls += 1; return polls }
            status = 200
            body = switch (n < 4, outcome) {
            case (true, _), (_, "pending"): #"{"status":"pending"}"#
            case (_, "denied"): #"{"status":"denied"}"#
            default: #"{"status":"accepted","token":"dyson1.fake-token","deviceId":"fake-device"}"#
            }
        default: break
        }
        guard let url = request.url, let response = HTTPURLResponse(url: url, statusCode: status, httpVersion: nil, headerFields: nil) else {
            throw URLError(.badURL)
        }
        return (Data(body.utf8), response)
    }
}
