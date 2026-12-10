import Foundation
import Testing
@testable import DysonKit

private func makeClient(_ server: FakeHubServer = FakeHubServer()) -> (HubClient, ManualClock, FakeHubServer) {
    let clock = ManualClock()
    return (HubClient(channel: server, clock: clock), clock, server)
}

struct HubClientTests {
    @Test func handshakeThenCompletionResult() async throws {
        let (client, _, server) = makeClient(FakeHubServer(answers: ["ListWorkDirectories": .result(#"[{"id":"w","name":"n","path":"/p"}]"#)]))
        try await client.connect()
        let dirs: [WorkDirectoryDto] = try await client.invoke("ListWorkDirectories")
        #expect(dirs.map(\.id) == ["w"])
        #expect(server.sentRaw.first == HubFraming.handshake)
        #expect(server.calls == [.init(target: "ListWorkDirectories", arguments: [])])
        let info: ServerInfo = try await client.invoke("GetServerInfo")
        #expect(info.api == 1 && info.name == "Studio")
        await client.close()
    }

    @Test func argumentsArePositionalWithExplicitNull() async throws {
        let (client, _, server) = makeClient()
        try await client.connect()
        _ = try await client.invokeRaw("GetConversation", [.string("s1"), .null, .string("t9"), .int(50)])
        #expect(server.calls.last == .init(target: "GetConversation", arguments: [.string("s1"), .null, .string("t9"), .int(50)]))
        await client.close()
    }

    @Test func voidCompletionAndServerError() async throws {
        let (client, _, _) = makeClient(FakeHubServer(answers: ["Subscribe": .void, "GetConversation": .error("unknown_turn")]))
        try await client.connect()
        #expect(try await client.invokeRaw("Subscribe", [.string("s1")]) == nil)
        do {
            _ = try await client.invokeRaw("GetConversation", [.string("s1")])
            Issue.record("expected a HubError")
        } catch let e as HubError {
            #expect(e == .server("unknown_turn") && e.isUnknownTurn)
        }
        await client.close()
    }

    @Test func undecodableResultIsDecodingError() async throws {
        let (client, _, _) = makeClient(FakeHubServer(answers: ["ListWorkDirectories": .result(#"{"nope":1}"#)]))
        try await client.connect()
        await #expect(throws: HubError.decoding) { let _: [WorkDirectoryDto] = try await client.invoke("ListWorkDirectories") }
        await client.close()
    }

    @Test func handshakeErrorThrows() async {
        let (client, _, _) = makeClient(FakeHubServer(handshake: #"{"error":"Requested protocol 'x' is not available."}"#))
        await #expect(throws: HubError.handshake("Requested protocol 'x' is not available.")) { try await client.connect() }
        var last: HubClientEvent?
        for await e in client.events { last = e }
        #expect(last == .closed(.transport))
    }

    @Test func upgradeStatusIsSurfaced() async {
        let (client, _, _) = makeClient(FakeHubServer(connectError: .upgradeRejected(status: 401, retryAfterS: nil)))
        await #expect(throws: WebSocketError.upgradeRejected(status: 401, retryAfterS: nil)) { try await client.connect() }
    }

    @Test func invokeBeforeConnectFails() async {
        let (client, _, _) = makeClient()
        await #expect(throws: HubError.closed) { try await client.invokeRaw("GetServerInfo") }
    }

    @Test func oversizedInvocationIsRefusedAndNotSent() async throws {
        let (client, _, server) = makeClient()
        try await client.connect()
        let big = JSONValue.string(String(repeating: "a", count: Contract.maxSendBytes))
        await #expect(throws: HubError.tooLarge) { try await client.invokeRaw("SendPrompt", [big]) }
        #expect(server.calls.isEmpty)
        await client.close()
    }

    @Test func pushesAreStreamedAndFramesReassembled() async throws {
        let (client, _, server) = makeClient()
        try await client.connect()
        var it = client.events.makeAsyncIterator()
        server.serve(bytes: #"{"type":1,"target":"A","arg"#)
        server.serve(bytes: "uments\":[1]}\u{1e}{\"type\":6}\u{1e}{\"type\":99}\u{1e}not json\u{1e}")
        server.push("B", #"["x",null]"#)
        #expect(await it.next() == .push(target: "A", arguments: [.int(1)]))
        #expect(await it.next() == .push(target: "B", arguments: [.string("x"), .null])) // ping, unknown type and garbage are skipped
        await client.close()
    }

    @Test func serverCloseFailsPendingCallsAndEndsStream() async throws {
        let (client, _, server) = makeClient(FakeHubServer(answers: ["Slow": .silent]))
        try await client.connect()
        let call = Task { try await client.invokeRaw("Slow") }
        #expect(await eventually { server.calls.count == 1 })
        server.serverClose("bye")
        let result = await call.result
        #expect(throws: HubError.closed) { try result.get() }
        var last: HubClientEvent?
        for await e in client.events { last = e }
        #expect(last == .closed(.server("bye")))
        await #expect(throws: HubError.closed) { try await client.invokeRaw("X") }
    }

    @Test func cancelledCallThrowsCancellationAndFreesItsSlot() async throws {
        let (client, _, server) = makeClient(FakeHubServer(answers: ["Slow": .silent]))
        try await client.connect()
        let call = Task { try await client.invokeRaw("Slow") }
        #expect(await eventually { server.calls.count == 1 })
        call.cancel()
        let result = await call.result
        #expect(throws: CancellationError.self) { try result.get() }
        var cleared = false
        for _ in 0..<200 where !cleared {
            cleared = await client.pendingCount == 0
            if !cleared { try await Task.sleep(for: .milliseconds(5)) }
        }
        #expect(cleared)
        await client.close()
    }

    @Test func socketDropEndsStream() async throws {
        let (client, _, server) = makeClient()
        try await client.connect()
        server.abort()
        var last: HubClientEvent?
        for await e in client.events { last = e }
        #expect(last == .closed(.transport))
    }

    @Test func pingAfterIdleThenDeadAfterSilence() async throws {
        let (client, clock, server) = makeClient()
        try await client.connect()
        #expect(await eventually { clock.sleeperCount == 1 })
        clock.advance(14_999)
        try await Task.sleep(for: .milliseconds(20))
        #expect(server.pings == 0)
        clock.advance(1)
        #expect(await eventually { server.pings == 1 })
        #expect(await eventually { clock.sleeperCount == 1 })
        clock.advance(15_000) // 30 s without anything from the server
        var last: HubClientEvent?
        for await e in client.events { last = e }
        #expect(last == .closed(.silent))
        #expect(server.pings == 1 && server.closeCount >= 1)
    }

    @Test func receivingKeepsTheConnectionAlive() async throws {
        let (client, clock, server) = makeClient()
        try await client.connect()
        #expect(await eventually { clock.sleeperCount == 1 })
        clock.advance(15_000)
        #expect(await eventually { server.pings == 1 })
        server.serve(raw: #"{"type":6}"#) // the server's own keep-alive
        #expect(await eventually { clock.sleeperCount == 1 })
        clock.advance(15_000) // 30 s since the handshake, 15 s since the last frame
        #expect(await eventually { server.pings == 2 })
        await client.close()
    }

    @Test func localCloseIsReported() async throws {
        let (client, _, _) = makeClient()
        try await client.connect()
        await client.close()
        var last: HubClientEvent?
        for await e in client.events { last = e }
        #expect(last == .closed(.local))
    }
}

struct RemoteRepositoryTests {
    private let status = JSONValue.object(["status": .string("Active"), "isBusy": .bool(true), "queuedCount": .int(2)])

    private func collect(_ bus: AppEventBus, _ topic: Topic<HubEvent>) -> Box<HubEvent> {
        let box = Box<HubEvent>()
        let stream = bus.subscribe(topic)
        Task { for await e in stream { box.append(e) } }
        return box
    }

    @Test func sessionStatusGoesToHostAndSessionTopics() async {
        let bus = AppEventBus()
        let repo = RemoteRepository.fake(hostId: "h1", bus: bus)
        let host = collect(bus, Topics.hub("h1")), session = collect(bus, Topics.session("s1")), other = collect(bus, Topics.session("s2"))
        repo.route(target: "SessionStatus", arguments: [.string("s1"), status])
        let expected = HubEvent.sessionStatus(sessionId: "s1", status: SessionStatusDto(status: "Active", isBusy: true, queuedCount: 2))
        #expect(await eventually { host.all == [expected] && session.all == [expected] })
        #expect(other.all.isEmpty)
    }

    @Test func unknownAndMalformedEventsAreDropped() async {
        let bus = AppEventBus()
        let repo = RemoteRepository.fake(hostId: "h1", bus: bus)
        let host = collect(bus, Topics.hub("h1"))
        repo.route(target: "ScratchChanged", arguments: [.string("w")]) // C40, desktop-only
        repo.route(target: "SomethingNew", arguments: [])
        repo.route(target: "SessionStatus", arguments: [.string("s1")]) // missing argument
        repo.route(target: "SessionStatus", arguments: [.int(1), status])
        repo.route(target: "SessionStatus", arguments: [.string("s1"), status])
        #expect(await eventually { host.all.count == 1 })
        #expect(host.all.first.map { if case .sessionStatus = $0 { true } else { false } } == true)
    }

    @Test func revokedNotifiesSupervisorThenPublishes() async {
        let bus = AppEventBus()
        let called = Box<Int>()
        let repo = RemoteRepository(hostId: "h1", bus: bus, invoke: { _, _ in nil }, onRevoked: { called.append(1) })
        let host = collect(bus, Topics.hub("h1"))
        repo.route(target: "Revoked", arguments: [])
        #expect(called.all == [1])
        #expect(await eventually { host.all == [.revoked] })
    }

    @Test func typedCalls() async throws {
        let repo = RemoteRepository.fake(hostId: "h1", bus: AppEventBus(), workDirectories: [WorkDirectoryDto(id: "w", name: "n", path: "/p", lastOpenedUtc: nil)])
        #expect(try await repo.getServerInfo().api == Contract.apiMajor)
        #expect(try await repo.listWorkDirectories().map(\.id) == ["w"])
    }
}
