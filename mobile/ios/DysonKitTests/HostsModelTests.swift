import Foundation
import Testing
@testable import DysonKit

/// An environment over a unique UserDefaults suite and Keychain service, with scripted network calls.
@MainActor
func makeTestEnv(
    transport: HttpTransport = FakeTransport { _ in .json(204, "") },
    resolve: @escaping @Sendable (DiscoveredHost) async -> (address: String, port: Int)? = { _ in ("10.0.0.5", Contract.defaultPort) }
) -> AppEnvironment {
    let suite = "test.\(UUID().uuidString)"
    let tokens = TokenStore(service: suite)
    let bus = AppEventBus()
    let settings = SettingsStore(defaults: UserDefaults(suiteName: suite)!)
    return AppEnvironment(
        tokens: tokens, hosts: KnownHostsStore(defaults: UserDefaults(suiteName: suite)!), bus: bus,
        discover: { AsyncStream { $0.finish() } },
        resolve: resolve,
        probe: { _, _ in .unreachable },
        http: { HttpClient(address: $0.address, port: $0.port, transport: transport) },
        appVersion: "1.0", fake: nil,
        makeSupervisor: { ConnectionSupervisor.fake(bus: bus, hostId: nil, state: .idle) },
        settings: settings, notifier: AttentionNotifier(bus: bus, settings: settings, post: { _ in }),
        notifications: NotificationRouter(bus: bus, fakePermission: .on))
}

@MainActor
struct HostsModelTests {
    let fpA = String(repeating: "aa", count: 32), fpB = String(repeating: "bb", count: 32)

    func discovered(_ id: String, fp: String?, api: Int? = Contract.apiMajor, incompatible: TxtIncompatibility? = nil) -> DiscoveredHost {
        DiscoveredHost(id: id, name: id.uppercased(), ver: "1.0", api: api, fp: fp, incompatible: incompatible, endpoints: [])
    }

    @Test func pairedFirstThenOnNetworkWithoutDuplicates() {
        let env = makeTestEnv()
        env.hosts.savePendingPin(id: "old", name: "Old", address: "a", port: 1, fingerprint: fpA, api: 1)
        env.hosts.markPaired(id: "old", deviceId: "d", deviceName: "n", at: Date(timeIntervalSince1970: 1_000))
        env.hosts.savePendingPin(id: "new", name: "New", address: "a", port: 1, fingerprint: fpA, api: 1)
        env.hosts.markPaired(id: "new", deviceId: "d", deviceName: "n", at: Date(timeIntervalSince1970: 2_000))
        env.hosts.savePendingPin(id: "pinned", name: "Pinned", address: "a", port: 1, fingerprint: fpA, api: 1) // not paired
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())
        model.apply(Discovery(hosts: [discovered("old", fp: fpB), discovered("x", fp: fpA)], status: .ready))

        #expect(model.paired.map(\.id) == ["new", "old"])
        #expect(model.paired.map(\.online) == [false, true])
        #expect(model.paired.map(\.identityChanged) == [false, true])
        #expect(model.onNetwork.map(\.id) == ["x"])
        #expect(!model.isEmpty)
    }

    @Test func pairedRowRoutes() async {
        let env = makeTestEnv()
        env.hosts.savePendingPin(id: "h", name: "H", address: "a", port: 1, fingerprint: fpA, api: 1)
        env.hosts.markPaired(id: "h", deviceId: "d", deviceName: "n")
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())
        let row = model.paired[0]

        #expect(await model.open(row) == .pairing(hostId: "h"))
        env.tokens.save(StoredCredentials(token: "dyson1.t", fingerprint: fpA, deviceId: "d"), hostId: "h")
        #expect(await model.open(row) == .workDirs(hostId: "h"))
        model.apply(Discovery(hosts: [discovered("h", fp: fpA, api: 2)], status: .ready))
        #expect(await model.open(model.paired[0]) == .blocked(hostId: "h", reason: .updateApp))
        model.apply(Discovery(hosts: [discovered("h", fp: fpB)], status: .ready))
        #expect(await model.open(model.paired[0]) == .blocked(hostId: "h", reason: .identityChanged))
        env.tokens.deleteAll()
    }

    @Test func discoveredRowSavesPinOrBlocks() async {
        let env = makeTestEnv()
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())

        #expect(await model.open(discovered("old", fp: nil, api: 0, incompatible: .api)) == .blocked(hostId: "old", reason: .updateDesktop))
        #expect(await model.open(discovered("tls", fp: nil, incompatible: .tls)) == .blocked(hostId: "tls", reason: .updateDesktop))
        #expect(env.hosts.all().isEmpty)

        #expect(await model.open(discovered("ok", fp: fpA)) == .pairing(hostId: "ok"))
        let saved = env.hosts.host(id: "ok")
        #expect(saved?.address == "10.0.0.5" && saved?.fingerprint == fpA && saved?.isPaired == false)
    }

    @Test func wipedHostStaysKnownAndPairsAgainWithItsPin() async {
        let env = makeTestEnv()
        env.hosts.savePendingPin(id: "h", name: "H", address: "a", port: 1, fingerprint: fpA, api: 1)
        env.hosts.markPaired(id: "h", deviceId: "d", deviceName: "n")
        LiveCredentials(tokens: env.tokens, hosts: env.hosts).wipe(hostId: "h") // revoked / invalid_token
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())

        // Offline: still listed under Paired; the tap pairs again over the kept pin.
        #expect(model.paired.map(\.id) == ["h"] && model.paired[0].online == false)
        #expect(await model.open(model.paired[0]) == .pairing(hostId: "h"))
        // Online with another certificate: identity changed, never listed under "On this network", pin untouched.
        model.apply(Discovery(hosts: [discovered("h", fp: fpB)], status: .ready))
        #expect(model.paired.map(\.identityChanged) == [true] && model.onNetwork.isEmpty)
        #expect(await model.open(model.paired[0]) == .blocked(hostId: "h", reason: .identityChanged))
        #expect(env.hosts.host(id: "h")?.fingerprint == fpA)
    }

    @Test func discoveredHostWithAnotherPinIsIdentityChangedOnlyWhenPaired() async {
        let env = makeTestEnv()
        env.hosts.savePendingPin(id: "h", name: "H", address: "a", port: 1, fingerprint: fpA, api: 1) // pinned, never paired
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())
        // An abandoned pin is replaced.
        #expect(await model.open(discovered("h", fp: fpB)) == .pairing(hostId: "h"))
        #expect(env.hosts.host(id: "h")?.fingerprint == fpB)
        // A paired host's pin is not.
        env.hosts.markPaired(id: "h", deviceId: "d", deviceName: "n")
        #expect(await model.open(discovered("h", fp: fpA)) == .blocked(hostId: "h", reason: .identityChanged))
        #expect(env.hosts.host(id: "h")?.fingerprint == fpB)
        #expect(await model.open(discovered("h", fp: fpB)) == .pairing(hostId: "h"))
    }

    @Test func manualEntryWithAnotherPinIsIdentityChanged() async {
        var env = makeTestEnv()
        let probed = fpB
        env.probe = { _, _ in .ok(info: InfoDto(id: "h", name: "H", ver: "1.0", api: Contract.apiMajor, fingerprint: probed), fingerprint: probed) }
        env.hosts.savePendingPin(id: "h", name: "H", address: "a", port: 1, fingerprint: fpA, api: 1)
        env.hosts.markPaired(id: "h", deviceId: "d", deviceName: "n")
        let model = ManualHostModel(env: env)
        model.host = "10.0.0.7"
        await model.connect()
        #expect(model.confirm() == .blocked(hostId: "h", reason: .identityChanged))
        let h = env.hosts.host(id: "h")
        #expect(h?.fingerprint == fpA && h?.address == "a" && h?.isPaired == true)

        env.hosts.remove(id: "h") // Forget, or an unpaired pin: replaced
        env.hosts.savePendingPin(id: "h", name: "H", address: "a", port: 1, fingerprint: fpA, api: 1)
        #expect(model.confirm() == .pairing(hostId: "h"))
        #expect(env.hosts.host(id: "h")?.fingerprint == fpB)
    }

    @Test func unresolvableHostStaysOnHosts() async {
        let env = makeTestEnv(resolve: { _ in nil })
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())
        #expect(await model.open(discovered("ok", fp: fpA)) == nil)
        #expect(model.unreachable == "OK")
        #expect(env.hosts.all().isEmpty)
    }

    @Test func forgetWipesAndDeletesMe() async throws {
        let transport = FakeTransport { _ in .json(204, "") }
        let env = makeTestEnv(transport: transport)
        env.hosts.savePendingPin(id: "h", name: "H", address: "10.0.0.9", port: 47100, fingerprint: fpA, api: 1)
        env.hosts.markPaired(id: "h", deviceId: "d", deviceName: "n")
        env.tokens.save(StoredCredentials(token: "dyson1.t", fingerprint: fpA, deviceId: "d"), hostId: "h")
        let model = HostsModel(env: env, supervisor: env.makeSupervisor())

        await model.forget("h")

        #expect(model.paired.isEmpty)
        #expect(env.hosts.all().isEmpty)
        #expect(env.tokens.load(hostId: "h") == nil)
        let req = try #require(transport.requests.first)
        #expect(req.httpMethod == "DELETE" && req.url?.path == "/api/remote/me")
        #expect(req.value(forHTTPHeaderField: "Authorization") == "Bearer dyson1.t")
    }
}
