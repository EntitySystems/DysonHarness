import Foundation
import Testing
@testable import DysonKit

private let endpoint = HostEndpoint(id: "h1", address: "10.0.0.2", port: 47100, fingerprint: String(repeating: "a", count: 64))
private let apiTwo = FakeHubServer.Reply.result(#"{"id":"h1","name":"Studio","ver":"9","api":2}"#)

func collectEvents<T: Sendable>(_ bus: AppEventBus, _ topic: Topic<T>) -> Box<T> {
    let box = Box<T>()
    let stream = bus.subscribe(topic)
    Task { for await e in stream { box.append(e) } }
    return box
}

/// Everything a supervisor test needs: virtual clock, scripted servers, fake token store and path monitor.
private final class Rig {
    let clock = ManualClock()
    let bus = AppEventBus()
    let creds: FakeCredentials
    let path = FakePath()
    let servers: FakeServers
    let meCalls = Box<String>()
    let supervisor: ConnectionSupervisor
    let connection: Box<ConnectionEvent>

    init(
        _ queue: [FakeHubServer] = [], creds: FakeCredentials = FakeCredentials(),
        me: ApiResult<MeDto> = .unreachable, fallback: @escaping @Sendable () -> FakeHubServer = { FakeHubServer() }
    ) {
        self.creds = creds
        servers = FakeServers(queue, clock: clock, fallback: fallback)
        connection = collectEvents(bus, Topics.connection)
        let calls = meCalls
        supervisor = ConnectionSupervisor(
            bus: bus, credentials: creds, me: { _, token in calls.append(token); return me },
            channelFactory: servers.factory, clock: clock, random: { 0.5 }, pathMonitor: path)
    }

    func start() { supervisor.connect(to: endpoint) }

    func waitFor(_ state: ConnState) async -> Bool { await eventually { self.supervisor.state == state } }

    /// Advances virtual time to each next deadline until `condition` holds. Only for backoff waits (no live hub client):
    /// never while connecting, so the `GetServerInfo` timeout does not fire.
    func pump(_ condition: () -> Bool) async -> Bool {
        for _ in 0..<2000 {
            if condition() { return true }
            if clock.sleeperCount > 0 && supervisor.state != .connecting { clock.advanceToNext() }
            try? await Task.sleep(for: .milliseconds(1))
        }
        return condition()
    }

    func pumpUntilConnections(_ n: Int) async -> Bool { await pump { self.servers.made.count >= n } }

    /// Time passes and nothing happens: a stopped supervisor makes no further connection.
    func stayStopped(connections n: Int) async -> Bool {
        for _ in 0..<5 {
            clock.advance(60_000)
            try? await Task.sleep(for: .milliseconds(10))
        }
        return servers.made.count == n
    }
}

struct ConnectionSupervisorTests {
    @Test func connectsPublishesAndRoutesPushes() async throws {
        let rig = Rig([FakeHubServer(answers: ["ListWorkDirectories": .result("[]")])])
        let hub = collectEvents(rig.bus, Topics.hub("h1"))
        let session = collectEvents(rig.bus, Topics.session("s1"))
        rig.start()
        #expect(await rig.waitFor(.connected))
        #expect(rig.supervisor.epoch == 1 && rig.supervisor.repository != nil && rig.supervisor.hostId == "h1")
        #expect(rig.servers.tokens == ["dyson1.tok"])
        #expect(await eventually { rig.connection.all == [
            .hubConnection(hostId: "h1", state: .connecting, epoch: 0),
            .hubConnection(hostId: "h1", state: .connected, epoch: 1),
        ] })
        let server = try #require(rig.servers.made.first)
        server.push("SessionStatus", #"["s1",{"status":"Active","isBusy":true,"queuedCount":2}]"#)
        server.push("ScratchChanged", #"["w"]"#) // unknown to iOS: dropped
        let expected = HubEvent.sessionStatus(sessionId: "s1", status: SessionStatusDto(status: "Active", isBusy: true, queuedCount: 2))
        #expect(await eventually { hub.all == [expected] && session.all == [expected] })
        let dirs = try await #require(rig.supervisor.repository).listWorkDirectories()
        #expect(dirs.isEmpty)
    }

    @Test func serverCloseAfterHandshakeReconnectsAndNeverRevokes() async throws {
        let rig = Rig()
        rig.start()
        #expect(await rig.waitFor(.connected))
        try #require(rig.servers.made.first).serverClose()
        #expect(await rig.waitFor(.reconnecting(attempt: 1, nextInS: 1)))
        #expect(rig.supervisor.repository == nil)
        #expect(await rig.pump { rig.supervisor.state == .connected })
        #expect(rig.supervisor.epoch == 2 && rig.servers.times == [0, 500])
        #expect(rig.creds.wiped.isEmpty && rig.meCalls.all.isEmpty)
    }

    @Test func closeRightAfterHandshakeBacksOffAndStaysOnTheLongStep() async {
        // The 4th connection of a device is closed by the server right after the handshake.
        let rig = Rig(fallback: { FakeHubServer(serverInfo: .close) })
        rig.start()
        #expect(await rig.pumpUntilConnections(4))
        #expect(rig.servers.times == [0, 500, 1500, 16500]) // 0.5 s, 1 s, then the 30 s step x 0.5
        #expect(rig.supervisor.epoch == 0 && rig.supervisor.state != .unauthorized)
        #expect(rig.creds.wiped.isEmpty && rig.meCalls.all.isEmpty)
    }

    @Test func revokedPushThenAbortIsUnauthorizedAndNotRetried() async throws {
        let rig = Rig()
        let hub = collectEvents(rig.bus, Topics.hub("h1"))
        rig.start()
        #expect(await rig.waitFor(.connected))
        let server = try #require(rig.servers.made.first)
        server.push("Revoked")
        server.abort()
        #expect(await rig.waitFor(.unauthorized))
        #expect(await eventually { hub.all == [.revoked] })
        #expect(rig.creds.wiped == ["h1"] && rig.supervisor.repository == nil)
        #expect(await rig.stayStopped(connections: 1))
        #expect(rig.supervisor.state == .unauthorized)
    }

    @Test(arguments: [("revoked", true), ("invalid_token", true), ("something_else", false)])
    func upgrade401ClassifiedByProblemTitle(title: String, wipes: Bool) async {
        let rig = Rig(
            [FakeHubServer(connectError: .upgradeRejected(status: 401, retryAfterS: nil))],
            me: .unauthorized(problem: ProblemDetails(title: title)))
        rig.start()
        if wipes {
            #expect(await rig.waitFor(.unauthorized))
            #expect(rig.creds.wiped == ["h1"] && rig.meCalls.all == ["dyson1.tok"])
            #expect(await rig.stayStopped(connections: 1))
        } else {
            #expect(await rig.waitFor(.offline(reason: ConnectionSupervisor.unreachableReason)))
            #expect(rig.creds.wiped.isEmpty && rig.meCalls.all == ["dyson1.tok"])
            #expect(await rig.pumpUntilConnections(2)) // retried, token kept
            #expect(await rig.waitFor(.connected))
        }
    }

    @Test(arguments: [
        ApiResult<MeDto>.unauthorized(problem: ProblemDetails(title: "something_else")), .unauthorized(problem: nil),
        .httpError(code: 403, problem: nil), .notFound,
    ])
    func inconclusiveUpgrade401BlocksAfterThreeRoundsWithoutWiping(me: ApiResult<MeDto>) async {
        let rig = Rig(me: me, fallback: { FakeHubServer(connectError: .upgradeRejected(status: 401, retryAfterS: nil)) })
        rig.start()
        #expect(await rig.pump { rig.supervisor.state == .unauthorized })
        // 3 rounds are not enough: it blocks on the first round at least 60 s after the first (backoff x 0.5).
        #expect(rig.servers.times == [0, 500, 1500, 3500, 7500, 15500, 30500, 45500, 60500])
        #expect(rig.meCalls.all.count == 9 && rig.creds.wiped.isEmpty)
        #expect(await rig.stayStopped(connections: 9))
    }

    /// A connect, or any connect error other than an upgrade 401, starts the count over.
    @Test(arguments: [true, false])
    func upgrade401RoundsResetOnConnectOrOtherError(connects: Bool) async throws {
        let unauthorized: @Sendable () -> FakeHubServer = { FakeHubServer(connectError: .upgradeRejected(status: 401, retryAfterS: nil)) }
        let third = connects ? FakeHubServer() : FakeHubServer(connectError: .unreachable)
        let rig = Rig([unauthorized(), unauthorized(), third], me: .unauthorized(problem: nil), fallback: unauthorized)
        rig.start()
        if connects {
            #expect(await rig.pump { rig.supervisor.state == .connected })
            try #require(rig.servers.made.last).serverClose()
        }
        #expect(await rig.pump { rig.supervisor.state == .unauthorized })
        // Counted again from the 4th connection: without the reset it would block at the first try 60 s after the 1st one.
        let times = rig.servers.times
        #expect(times.count > 4 && times[times.count - 1] - times[3] >= ConnectionSupervisor.minUnauthorizedMs)
        #expect(times[times.count - 2] - times[3] < ConnectionSupervisor.minUnauthorizedMs)
        if !connects { #expect(times == [0, 500, 1500, 3500, 7500, 15500, 30500, 45500, 60500, 75500]) }
        #expect(rig.creds.wiped.isEmpty)
    }

    @Test func upgrade401WithMeUnreachableKeepsBackingOff() async {
        let rig = Rig(me: .unreachable, fallback: { FakeHubServer(connectError: .upgradeRejected(status: 401, retryAfterS: nil)) })
        rig.start()
        #expect(await rig.pumpUntilConnections(6))
        #expect(rig.supervisor.state != .unauthorized && rig.creds.wiped.isEmpty)
    }

    @Test func silentServerInfoTimesOutAndBacksOff() async throws {
        let rig = Rig([FakeHubServer(serverInfo: .silent)])
        rig.start()
        let first = await eventually { rig.servers.made.first?.calls.map(\.target) == ["GetServerInfo"] }
        #expect(first)
        #expect(await eventually { rig.clock.sleeperCount >= 2 }) // keep-alive and the 10 s timeout
        rig.clock.advance(ConnectionSupervisor.serverInfoTimeoutMs - 1)
        try await Task.sleep(for: .milliseconds(20))
        #expect(rig.supervisor.state == .connecting)
        rig.clock.advance(1)
        #expect(await rig.waitFor(.reconnecting(attempt: 1, nextInS: 1)))
        #expect(try #require(rig.servers.made.first).closeCount >= 1 && rig.supervisor.epoch == 0)
        #expect(await rig.pump { rig.supervisor.state == .connected })
        #expect(rig.servers.times == [0, 10_500])
    }

    @Test func wipeKeepsThePin() throws {
        let suite = "test.sup.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let hosts = KnownHostsStore(defaults: defaults)
        hosts.savePendingPin(id: "h1", name: "Studio", address: "10.0.0.2", port: 47100, fingerprint: endpoint.fingerprint, api: 1)
        hosts.markPaired(id: "h1", deviceId: "dev", deviceName: "Phone")
        LiveCredentials(tokens: TokenStore(service: "test.sup.\(UUID().uuidString)"), hosts: hosts).wipe(hostId: "h1")
        let host = hosts.host(id: "h1")
        #expect(host?.fingerprint == endpoint.fingerprint && host?.deviceId == nil && host?.isPaired == true) // stays under Paired
    }

    @Test func upgrade429AndServerErrorNeverWipe() async {
        let limited = Rig([FakeHubServer(connectError: .upgradeRejected(status: 429, retryAfterS: 7))])
        limited.start()
        #expect(await limited.waitFor(.rateLimited(retryInS: 7)))
        #expect(await limited.pumpUntilConnections(2))
        #expect(limited.servers.times == [0, 7000])
        #expect(await limited.waitFor(.connected))

        let broken = Rig([FakeHubServer(connectError: .upgradeRejected(status: 500, retryAfterS: nil))])
        broken.start()
        #expect(await broken.waitFor(.offline(reason: ConnectionSupervisor.unreachableReason)))
        #expect(await broken.pumpUntilConnections(2))
        #expect(await broken.waitFor(.connected))
        #expect(limited.creds.wiped.isEmpty && broken.creds.wiped.isEmpty && limited.meCalls.all.isEmpty && broken.meCalls.all.isEmpty)
    }

    @Test func pinMismatchIsIdentityChangedAndNothingIsSent() async throws {
        let rig = Rig([FakeHubServer(connectError: .pinMismatch)])
        rig.start()
        #expect(await rig.waitFor(.identityChanged))
        #expect(rig.supervisor.epoch == 0 && rig.creds.wiped.isEmpty)
        #expect(try #require(rig.servers.made.first).sentRaw.isEmpty)
        #expect(await rig.stayStopped(connections: 1))
    }

    @Test func apiMismatchIsIncompatibleUntilRetryNow() async {
        let rig = Rig([FakeHubServer(serverInfo: apiTwo)])
        rig.start()
        #expect(await rig.waitFor(.incompatible(serverApi: 2)))
        #expect(rig.supervisor.epoch == 0 && rig.supervisor.repository == nil && rig.creds.wiped.isEmpty)
        #expect(await rig.stayStopped(connections: 1))
        rig.supervisor.retryNow() // after updating the desktop
        #expect(await rig.waitFor(.connected))
        #expect(rig.servers.made.count == 2)
    }

    @Test func missingServerApiIsIncompatible() async {
        let rig = Rig([FakeHubServer(serverInfo: .result(#"{"id":"h1","name":"S","ver":"1","api":0}"#))])
        rig.start()
        #expect(await rig.waitFor(.incompatible(serverApi: 0)))
    }

    @Test func unreachableBackoffGrowsAndNetworkChangeResetsIt() async {
        let rig = Rig(fallback: { FakeHubServer(connectError: .unreachable) })
        rig.start()
        #expect(await rig.pumpUntilConnections(5))
        #expect(rig.servers.times == [0, 500, 1500, 3500, 7500]) // full jitter at 0.5: 1, 2, 4, 8 s ceilings halved
        #expect(rig.supervisor.state == .offline(reason: ConnectionSupervisor.unreachableReason) || rig.supervisor.state == .connecting)
        #expect(await rig.waitFor(.offline(reason: ConnectionSupervisor.unreachableReason)))

        rig.path.send(false) // the phone lost its network
        #expect(await rig.waitFor(.offline(reason: nil)))
        #expect(rig.servers.made.count == 5)
        rig.path.send(true) // back: connects at once and the schedule starts over
        #expect(await rig.pumpUntilConnections(6))
        #expect(rig.servers.times.last == 7500)
        #expect(await rig.pumpUntilConnections(7))
        #expect(rig.servers.times.last == 8000)
    }

    @Test func retryNowSkipsTheWait() async {
        let rig = Rig([FakeHubServer(connectError: .unreachable)])
        rig.start()
        #expect(await rig.waitFor(.offline(reason: ConnectionSupervisor.unreachableReason)))
        rig.supervisor.retryNow()
        #expect(await rig.waitFor(.connected))
        #expect(rig.servers.times == [0, 0])
    }

    @Test func missingTokenIsUnauthorizedWithoutConnecting() async {
        let rig = Rig(creds: FakeCredentials(token: nil))
        rig.start()
        #expect(await rig.waitFor(.unauthorized))
        #expect(rig.servers.made.isEmpty)
    }

    @Test func backgroundClosesAndForegroundReconnects() async throws {
        let rig = Rig()
        rig.start()
        #expect(await rig.waitFor(.connected))
        rig.supervisor.enterBackground()
        #expect(await rig.waitFor(.idle))
        #expect(rig.supervisor.repository == nil)
        let first = try #require(rig.servers.made.first)
        #expect(await eventually { first.closeCount >= 1 })
        #expect(await rig.stayStopped(connections: 1))
        rig.supervisor.enterForeground()
        #expect(await rig.waitFor(.connected))
        #expect(rig.supervisor.epoch == 2 && rig.servers.made.count == 2)
    }

    @Test func disconnectStopsAndPublishes() async {
        let rig = Rig()
        rig.start()
        #expect(await rig.waitFor(.connected))
        rig.supervisor.disconnect(reason: .hosts)
        #expect(await rig.waitFor(.idle))
        #expect(rig.supervisor.hostId == nil)
        #expect(await eventually { rig.connection.all.contains(.userDisconnect(hostId: "h1", reason: .hosts)) })
        #expect(await rig.stayStopped(connections: 1))
    }

    @Test func keptMetaRootIsResubscribedOnReconnectAndReleasedOnDisconnect() async throws {
        let rig = Rig()
        rig.start()
        #expect(await rig.waitFor(.connected))
        let first = try #require(rig.servers.made.first)
        let subs = { (s: FakeHubServer) in s.calls.filter { $0.target == "Subscribe" || $0.target == "Unsubscribe" } }
        rig.supervisor.keepSubscribed("meta-w1")
        #expect(await eventually { subs(first) == [.init(target: "Subscribe", arguments: [.string("meta-w1")])] })
        // A conversation of the same session leaving the screen does not end it (per-owner refcount).
        final class Screen {}
        let screen = Screen()
        let repo = try #require(rig.supervisor.repository)
        try await repo.subscribe("meta-w1", owner: screen)
        try await repo.unsubscribe("meta-w1", owner: screen)
        #expect(!subs(first).contains { $0.target == "Unsubscribe" })
        // A drop and reconnect subscribes again on the new connection.
        first.serverClose()
        #expect(await rig.pump { rig.supervisor.state == .connected && rig.servers.made.count == 2 })
        let second = rig.servers.made[1]
        #expect(await eventually { subs(second) == [.init(target: "Subscribe", arguments: [.string("meta-w1")])] })
        // Another Meta root replaces it.
        rig.supervisor.keepSubscribed("meta-w2")
        #expect(await eventually { Array(subs(second).suffix(2)) == [
            .init(target: "Unsubscribe", arguments: [.string("meta-w1")]), .init(target: "Subscribe", arguments: [.string("meta-w2")]),
        ] })
        // Disconnect releases it: the next connection subscribes nothing.
        rig.supervisor.disconnect(reason: .hosts)
        #expect(rig.supervisor.keptSession == nil)
        rig.start()
        #expect(await rig.waitFor(.connected))
        let third = rig.servers.made[2]
        // Kept calls run in order: a leftover subscribe would come before this one.
        rig.supervisor.keepSubscribed("meta-w3")
        #expect(await eventually { !subs(third).isEmpty })
        #expect(subs(third) == [.init(target: "Subscribe", arguments: [.string("meta-w3")])])
    }

    @Test func rapidKeptMetaRootSwitchesLeaveOnlyTheLastSubscribed() async throws {
        let rig = Rig()
        rig.start()
        #expect(await rig.waitFor(.connected))
        let server = try #require(rig.servers.made.first)
        for id in ["a", "b", "c"] { rig.supervisor.keepSubscribed(id) }
        let expected: [FakeHubServer.Call] = [
            .init(target: "Subscribe", arguments: [.string("a")]),
            .init(target: "Unsubscribe", arguments: [.string("a")]), .init(target: "Subscribe", arguments: [.string("b")]),
            .init(target: "Unsubscribe", arguments: [.string("b")]), .init(target: "Subscribe", arguments: [.string("c")]),
        ]
        #expect(await eventually { server.calls.filter { $0.target.hasSuffix("ubscribe") } == expected })
    }

    @Test func switchingDesktopReleasesTheKeptMetaRoot() {
        let s = ConnectionSupervisor.fake(hostId: "h1")
        s.keepSubscribed("meta-w1")
        s.connect(to: HostEndpoint(id: "h1", address: "a", port: 1, fingerprint: ""))
        #expect(s.keptSession == "meta-w1")
        s.connect(to: HostEndpoint(id: "h2", address: "b", port: 1, fingerprint: ""))
        #expect(s.keptSession == nil)
    }

    @Test func fakeSupervisorNeedsNoNetwork() async throws {
        let bus = AppEventBus()
        let s = ConnectionSupervisor.fake(bus: bus, hostId: "fake")
        #expect(s.state == .connected && s.hostId == "fake")
        #expect(try await #require(s.repository).getServerInfo().api == Contract.apiMajor)
        let blocked = ConnectionSupervisor.fake(bus: bus, state: .unauthorized)
        #expect(blocked.state == .unauthorized && blocked.repository == nil)
    }
}
