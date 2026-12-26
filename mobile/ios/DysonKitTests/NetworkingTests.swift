import Foundation
import Network
import Security
import Testing
@testable import DysonKit

private let ticket = String(repeating: "T", count: 43)

private func created(poll: Int = 2000, expires: Int = 300_000, ticket: String = ticket) -> ApiResult<AuthRequestCreated> {
    .ok(AuthRequestCreated(ticketId: ticket, pairingCode: "123-456", pollAfterMs: poll, expiresInMs: expires))
}

private func poll(_ status: String, retry: Int? = nil, token: String? = nil, device: String? = nil) -> ApiResult<AuthPoll> {
    .ok(AuthPoll(status: status, retryAfterMs: retry, token: token, deviceId: device))
}

struct PairingStateMachineTests {
    private func waiting(now: Int = 0, poll: Int = 2000, expires: Int = 300_000) -> PairingStateMachine {
        var m = PairingStateMachine()
        _ = m.handle(.start(nowMs: now))
        _ = m.handle(.created(created(poll: poll, expires: expires), nowMs: now))
        return m
    }

    @Test func startCreatesThenPollsAtClampedDelay() {
        var m = PairingStateMachine()
        #expect(m.handle(.start(nowMs: 0)) == [.create])
        #expect(m.state == .requesting)
        #expect(m.handle(.start(nowMs: 0)).isEmpty) // already running
        #expect(m.handle(.created(created(poll: 50), nowMs: 0)) == [.poll(afterMs: 1000)])
        #expect(m.state == .waiting(code: "123-456", rateLimitedInS: nil))
        #expect(m.ticketId == ticket)
        #expect(PairingStateMachine.clampPoll(60_000) == 10_000)
    }

    @Test func pendingHonoursServerDelayClamped() {
        var m = waiting()
        #expect(m.handle(.polled(poll("pending", retry: 500), nowMs: 10)) == [.poll(afterMs: 1000)])
        #expect(m.handle(.polled(poll("pending", retry: 99_000), nowMs: 20)) == [.poll(afterMs: 10_000)])
        #expect(m.handle(.polled(poll("pending"), nowMs: 30)) == [.poll(afterMs: 2000)]) // no hint: the ticket's default
    }

    @Test func invalidTicketIdFails() {
        var m = PairingStateMachine()
        _ = m.handle(.start(nowMs: 0))
        #expect(m.handle(.created(created(ticket: "short"), nowMs: 0)).isEmpty)
        #expect(m.state == .failed && m.ticketId == nil)
    }

    @Test func createdFailures() {
        func run(_ r: ApiResult<AuthRequestCreated>) -> (PairingStateMachine.State, [PairingStateMachine.Effect]) {
            var m = PairingStateMachine()
            _ = m.handle(.start(nowMs: 0))
            let e = m.handle(.created(r, nowMs: 0))
            return (m.state, e)
        }
        #expect(run(.unreachable).0 == .unreachable)
        #expect(run(.pinMismatch).0 == .identityChanged)
        #expect(run(.serverError).0 == .failed)
        let limited = run(.rateLimited(retryAfterS: 7, tooManyPending: true))
        #expect(limited.0 == .rateLimited(retryInS: 7, tooManyPending: true) && limited.1 == [.restart(afterMs: 7000)])
    }

    @Test func rateLimitedCreateCanRestart() {
        var m = PairingStateMachine()
        _ = m.handle(.start(nowMs: 0))
        _ = m.handle(.created(.rateLimited(retryAfterS: 5, tooManyPending: false), nowMs: 0))
        #expect(m.handle(.start(nowMs: 5000)) == [.create])
    }

    @Test func notFoundEndsAndNeverPollsAgain() {
        var m = waiting()
        #expect(m.handle(.polled(.notFound, nowMs: 10)).isEmpty)
        #expect(m.state == .ended && m.ticketId == nil)
        #expect(m.handle(.polled(poll("pending"), nowMs: 20)).isEmpty)
        #expect(m.handle(.cancel).isEmpty) // nothing to delete
    }

    @Test func deniedAndExpiredDropTheTicket() {
        var d = waiting()
        #expect(d.handle(.polled(poll("denied"), nowMs: 10)).isEmpty && d.state == .denied && d.ticketId == nil)
        var e = waiting()
        #expect(e.handle(.polled(poll("expired"), nowMs: 10)).isEmpty && e.state == .expired)
    }

    @Test func threeUnreachablesThenRetryResumesSameTicket() {
        var m = waiting()
        #expect(m.handle(.polled(.unreachable, nowMs: 10)) == [.poll(afterMs: 2000)])
        #expect(m.handle(.polled(.unreachable, nowMs: 20)) == [.poll(afterMs: 2000)])
        #expect(m.handle(.polled(.unreachable, nowMs: 30)).isEmpty)
        #expect(m.state == .unreachable && m.ticketId == ticket)
        #expect(m.handle(.retry(nowMs: 40)) == [.poll(afterMs: 2000)])
        #expect(m.state == .waiting(code: "123-456", rateLimitedInS: nil))
        #expect(m.handle(.polled(.unreachable, nowMs: 50)) == [.poll(afterMs: 2000)]) // counter was reset
    }

    @Test func retryPastDeadlineExpires() {
        var m = waiting(expires: 5000)
        for t in [1, 2, 3] { _ = m.handle(.polled(.unreachable, nowMs: t)) }
        #expect(m.handle(.retry(nowMs: 6000)).isEmpty && m.state == .expired)
    }

    @Test func retryWithoutTicketRequestsAgain() {
        var m = PairingStateMachine()
        _ = m.handle(.start(nowMs: 0))
        _ = m.handle(.created(.unreachable, nowMs: 0))
        #expect(m.handle(.retry(nowMs: 1)) == [.create])
    }

    @Test func pollRateLimitKeepsWaitingWithInlineLine() {
        var m = waiting()
        #expect(m.handle(.polled(.rateLimited(retryAfterS: 9, tooManyPending: false), nowMs: 10)) == [.poll(afterMs: 9000)])
        #expect(m.state == .waiting(code: "123-456", rateLimitedInS: 9))
    }

    @Test func pollPinMismatchIsIdentityChanged() {
        var m = waiting()
        #expect(m.handle(.polled(.pinMismatch, nowMs: 10)).isEmpty && m.state == .identityChanged)
    }

    @Test func acceptedPersistsBeforeReportingAccepted() {
        var m = waiting()
        let fx = m.handle(.polled(poll("accepted", token: "dyson1.abc", device: "dev-1"), nowMs: 10))
        #expect(fx == [.persist(token: "dyson1.abc", deviceId: "dev-1")])
        #expect(m.ticketId == nil && m.isPersisting)
        #expect(m.state == .waiting(code: "123-456", rateLimitedInS: nil)) // not accepted until saved
        #expect(m.handle(.cancel).isEmpty) // saving cannot be cancelled
        #expect(m.handle(.persisted(true)).isEmpty)
        #expect(m.state == .accepted(deviceId: "dev-1"))
    }

    @Test func persistFailureFails() {
        var m = waiting()
        _ = m.handle(.polled(poll("accepted", token: "dyson1.abc", device: "d"), nowMs: 10))
        _ = m.handle(.persisted(false))
        #expect(m.state == .failed)
    }

    @Test func acceptedWithBadPayloadFails() {
        for p in [poll("accepted", token: "nope", device: "d"), poll("accepted", token: "dyson1.x", device: nil), poll("accepted", token: nil, device: "d")] {
            var m = waiting()
            #expect(m.handle(.polled(p, nowMs: 10)).isEmpty && m.state == .failed)
        }
    }

    @Test func acceptedIsHonouredPastLocalDeadline() {
        var m = waiting(expires: 5000)
        let fx = m.handle(.polled(poll("accepted", token: "dyson1.abc", device: "d"), nowMs: 9000))
        #expect(fx == [.persist(token: "dyson1.abc", deviceId: "d")])
        var late = waiting(expires: 5000)
        #expect(late.handle(.polled(poll("pending"), nowMs: 9000)).isEmpty && late.state == .expired)
    }

    @Test func tickExpiresAtDeadline() {
        var m = waiting(expires: 5000)
        #expect(m.handle(.tick(nowMs: 4999)).isEmpty && m.state != .expired)
        #expect(m.handle(.tick(nowMs: 5000)).isEmpty && m.state == .expired && m.ticketId == nil)
    }

    @Test func cancelDeletesTheTicket() {
        var m = waiting()
        #expect(m.handle(.cancel) == [.delete(ticketId: ticket)])
        #expect(m.state == .cancelled && m.ticketId == nil)
        #expect(m.handle(.polled(poll("pending"), nowMs: 5)).isEmpty) // a late poll result is ignored
    }

    @Test func cancelWhileRequestingHasNothingToDeleteYet() {
        var m = PairingStateMachine()
        _ = m.handle(.start(nowMs: 0))
        #expect(m.handle(.cancel).isEmpty && m.state == .cancelled)
        #expect(m.handle(.created(created(), nowMs: 1)).isEmpty) // ignored: the client deletes that stray ticket itself
    }
}

struct PairingClientTests {
    private func makeTransport(script: @escaping @Sendable (URLRequest, Int) -> FakeTransport.Reply) -> FakeTransport {
        let polls = Box<Int>()
        return FakeTransport { req in
            if req.httpMethod == "GET" { polls.append(1) }
            return script(req, polls.all.count)
        }
    }

    private let createdBody = #"{"ticketId":"\#(ticket)","pairingCode":"123-456","pollAfterMs":2000,"expiresInMs":300000}"#

    @Test func happyPathSavesTokenBeforeAccepted() async throws {
        let body = createdBody
        let transport = makeTransport { req, n in
            if req.httpMethod == "POST" { return .json(200, body) }
            return n < 2 ? .json(200, #"{"status":"pending"}"#) : .json(200, #"{"status":"accepted","token":"dyson1.tok","deviceId":"dev-9"}"#)
        }
        let states = Box<PairingStateMachine.State>()
        let saved = Box<String>()
        let client = PairingClient(
            http: HttpClient(address: "10.0.0.5", port: 47100, transport: transport), deviceName: "iPhone", appVersion: "0.1",
            clock: FakeClock(),
            save: { token, device in saved.append("\(token)|\(device)"); return true },
            onState: { states.append($0) })
        await client.start()
        #expect(await eventually { states.all.last == .accepted(deviceId: "dev-9") })
        #expect(saved.all == ["dyson1.tok|dev-9"])
        #expect(states.all.first == .requesting)
        let posts = transport.requests.filter { $0.httpMethod == "POST" }
        #expect(posts.count == 1 && posts[0].url?.path == "/api/remote/auth/requests")
        let sent = try JSONDecoder().decode(JSONValue.self, from: #require(posts[0].httpBody))
        #expect(sent["platform"]?.string == "ios" && sent["deviceName"]?.string == "iPhone")
        #expect(!transport.requests.contains { $0.httpMethod == "DELETE" })
    }

    @Test func saveFailureEndsFailed() async {
        let body = createdBody
        let transport = makeTransport { req, _ in
            req.httpMethod == "POST" ? .json(200, body) : .json(200, #"{"status":"accepted","token":"dyson1.tok","deviceId":"d"}"#)
        }
        let states = Box<PairingStateMachine.State>()
        let client = PairingClient(
            http: HttpClient(address: "10.0.0.5", port: 47100, transport: transport), deviceName: "iPhone", appVersion: "0.1",
            clock: FakeClock(), save: { _, _ in false }, onState: { states.append($0) })
        await client.start()
        #expect(await eventually { states.all.last == .failed })
        #expect(!states.all.contains { if case .accepted = $0 { true } else { false } })
    }

    @Test func cancelSendsDeleteForTheTicket() async {
        let body = createdBody
        let transport = makeTransport { req, _ in req.httpMethod == "POST" ? .json(200, body) : .json(204, "") }
        let states = Box<PairingStateMachine.State>()
        let client = PairingClient(
            http: HttpClient(address: "10.0.0.5", port: 47100, transport: transport), deviceName: "iPhone", appVersion: "0.1",
            clock: FakeClock(blocking: true), save: { _, _ in true }, onState: { states.append($0) })
        await client.start()
        #expect(await eventually { states.all.last == .waiting(code: "123-456", rateLimitedInS: nil) })
        await client.cancel()
        #expect(await client.state == .cancelled)
        let deletes = transport.requests.filter { $0.httpMethod == "DELETE" }
        #expect(deletes.count == 1 && deletes[0].url?.path == "/api/remote/auth/requests/\(ticket)")
    }

    @Test func unreachableHostEndsUnreachable() async {
        let transport = FakeTransport { _ in throw URLError(.cannotConnectToHost) }
        let states = Box<PairingStateMachine.State>()
        let client = PairingClient(
            http: HttpClient(address: "10.0.0.5", port: 47100, transport: transport), deviceName: "iPhone", appVersion: "0.1",
            clock: FakeClock(), save: { _, _ in true }, onState: { states.append($0) })
        await client.start()
        #expect(await eventually { states.all.last == .unreachable })
    }
}

struct HttpClientTests {
    private func client(_ reply: FakeTransport.Reply) -> (HttpClient, FakeTransport) {
        let t = FakeTransport { _ in reply }
        return (HttpClient(address: "192.168.1.9", port: 47100, transport: t), t)
    }

    @Test func infoIsUnauthenticatedGetOverHttps() async throws {
        let (c, t) = client(.json(200, #"{"id":"i","name":"PC","ver":"2.0","api":1,"fingerprint":"aa"}"#))
        let r = await c.info()
        #expect(r.value?.name == "PC")
        let req = try #require(t.requests.first)
        #expect(req.url?.absoluteString == "https://192.168.1.9:47100/api/remote/info")
        #expect(req.value(forHTTPHeaderField: "Authorization") == nil)
        #expect(req.value(forHTTPHeaderField: "User-Agent") == "DysonRemote-iOS")
    }

    @Test func meSendsBearerToken() async throws {
        let (c, t) = client(.json(200, #"{"deviceId":"d","name":"n","platform":"ios","createdUtc":"2026-12-06T10:05:31Z"}"#))
        #expect(await c.me(token: "dyson1.x").value?.deviceId == "d")
        #expect(t.requests.first?.value(forHTTPHeaderField: "Authorization") == "Bearer dyson1.x")
    }

    @Test func statusMapping() async throws {
        let revoked = String(decoding: try TestFixtures.data("problem-revoked"), as: UTF8.self)
        let invalid = String(decoding: try TestFixtures.data("problem-invalid-token"), as: UTF8.self)
        let tooMany = String(decoding: try TestFixtures.data("problem-too-many-pending"), as: UTF8.self)
        let limited = String(decoding: try TestFixtures.data("problem-rate-limited"), as: UTF8.self)

        let r401 = await client(.json(401, revoked)).0.me(token: "t")
        #expect(r401.revoked)
        let i401 = await client(.json(401, invalid)).0.me(token: "t")
        #expect(!i401.revoked && { if case .unauthorized = i401 { true } else { false } }())
        #expect(await client(.json(404, "")).0.pollAuthRequest(ticketId: ticket) == .notFound)
        #expect(await client(.json(503, "")).0.me(token: "t") == .serverError)
        #expect(await client(.json(200, "not json")).0.me(token: "t") == .serverError)
        #expect(await client(.json(400, "{}")).0.me(token: "t") == .httpError(code: 400, problem: ProblemDetails.parse(Data("{}".utf8))))

        #expect(await client(.json(429, tooMany)).0.createAuthRequest(deviceName: "n", appVersion: "1") == .rateLimited(retryAfterS: 30, tooManyPending: true))
        #expect(await client(.json(429, limited, headers: ["Retry-After": "12"])).0.createAuthRequest(deviceName: "n", appVersion: "1") == .rateLimited(retryAfterS: 12, tooManyPending: false))
        #expect(await client(.json(429, limited)).0.createAuthRequest(deviceName: "n", appVersion: "1") == .rateLimited(retryAfterS: 5, tooManyPending: false))
        #expect(await client(.json(429, limited, headers: ["Retry-After": "999999"])).0.createAuthRequest(deviceName: "n", appVersion: "1") == .rateLimited(retryAfterS: 3600, tooManyPending: false))
        #expect(await client(.json(429, limited, headers: ["Retry-After": "0"])).0.createAuthRequest(deviceName: "n", appVersion: "1") == .rateLimited(retryAfterS: 1, tooManyPending: false))
    }

    @Test func transportFailuresMap() async {
        let down = HttpClient(address: "10.0.0.1", port: 1, transport: FakeTransport { _ in throw URLError(.timedOut) })
        #expect(await down.me(token: "t") == .unreachable)
        let pin = HttpClient(address: "10.0.0.1", port: 1, transport: FakeTransport { _ in throw TransportError.pinMismatch })
        #expect(await pin.me(token: "t") == .pinMismatch)
    }

    @Test func invalidHostIsUnreachableWithoutSending() async {
        let t = FakeTransport { _ in .json(200, "{}") }
        let c = HttpClient(address: "bad host/x", port: 1, transport: t)
        #expect(await c.me(token: "t") == .unreachable)
        #expect(t.requests.isEmpty)
        #expect(HostEndpoint.isValidHost("fe80::1") && HostEndpoint.isValidHost("192.168.1.2") && !HostEndpoint.isValidHost("a b") && !HostEndpoint.isValidHost(""))
    }

    @Test func ipv6AddressIsBracketed() {
        let c = HttpClient(address: "fe80::1", port: 47100, transport: FakeTransport { _ in .json(200, "{}") })
        #expect(c.url(["api"])?.absoluteString == "https://[fe80::1]:47100/api")
    }
}

struct PinnedSessionDelegateTests {
    @Test func pinMatchAcceptsAndMismatchRejects() throws {
        let der = try TestFixtures.testCertificateDER()
        let hash = Fingerprint.sha256Hex(der)
        #expect(hash == "cc3331da65d285c01f992a7f04855623ccc057496fbb6dd9d6a5588243379395")

        let ok = PinnedSessionDelegate(pin: hash.uppercased()) // case-insensitive
        #expect(ok.accepts(leafDER: der) && !ok.consumeMismatch())
        #expect(ok.capturedLeafHash == hash)

        let bad = PinnedSessionDelegate(pin: String(repeating: "0", count: 64))
        #expect(!bad.accepts(leafDER: der))
        #expect(bad.consumeMismatch() && !bad.consumeMismatch()) // reported once
        #expect(!bad.accepts(leafDER: nil))
    }

    @Test func captureAcceptsAnyCertificateAndRecordsHash() throws {
        let der = try TestFixtures.testCertificateDER()
        let d = PinnedSessionDelegate(mode: .capture)
        #expect(d.capturedLeafHash == nil)
        #expect(d.accepts(leafDER: der) && d.capturedLeafHash == Fingerprint.sha256Hex(der))
        #expect(!d.accepts(leafDER: nil))
    }

    @Test func extractsLeafFromTrust() throws {
        let der = try TestFixtures.testCertificateDER()
        let cert = try #require(SecCertificateCreateWithData(nil, der as CFData))
        var trust: SecTrust?
        #expect(SecTrustCreateWithCertificates(cert, SecPolicyCreateBasicX509(), &trust) == errSecSuccess)
        let t = try #require(trust)
        #expect(PinnedSessionDelegate.leafDER(of: t) == der)
        #expect(PinnedSessionDelegate(pin: Fingerprint.sha256Hex(der)).accepts(trust: t))
        #expect(!PinnedSessionDelegate(pin: String(repeating: "1", count: 64)).accepts(trust: t))
    }
}

struct ManualHostProbeTests {
    private func probe(info: String?, hash: String?, throwing: Bool = false, status: Int = 200) -> ManualHostProbe {
        ManualHostProbe(makeClient: { address, port in
            let capture = PinnedSessionDelegate(mode: .capture)
            if let hash { _ = capture.accepts(leafDER: Data(hash.utf8)) }
            let transport = FakeTransport { _ in
                if throwing { throw URLError(.cannotConnectToHost) }
                return .json(status, info ?? "")
            }
            return (HttpClient(address: address, port: port, transport: transport), capture)
        })
    }

    private func infoJson(_ fp: String) -> String { #"{"id":"i","name":"PC","ver":"2","api":1,"fingerprint":"\#(fp)"}"# }

    @Test func okWhenPresentedHashEqualsInfoFingerprint() async {
        let seen = Fingerprint.sha256Hex(Data("cert".utf8))
        let r = await probe(info: infoJson(seen), hash: "cert").probe(address: "10.0.0.2", port: 47100)
        guard case .ok(let info, let fp) = r else { Issue.record("got \(r)"); return }
        #expect(info.id == "i" && fp == seen)
    }

    @Test func mismatchNotDysonAndUnreachable() async {
        let other = String(repeating: "a", count: 64)
        #expect(await probe(info: infoJson(other), hash: "cert").probe(address: "10.0.0.2", port: 47100) == .fingerprintMismatch)
        #expect(await probe(info: infoJson("short"), hash: "cert").probe(address: "10.0.0.2", port: 47100) == .notDyson)
        #expect(await probe(info: "<html>", hash: "cert", status: 404).probe(address: "10.0.0.2", port: 47100) == .notDyson)
        #expect(await probe(info: nil, hash: nil, throwing: true).probe(address: "10.0.0.2", port: 47100) == .unreachable)
        #expect(await probe(info: infoJson(other), hash: nil).probe(address: "10.0.0.2", port: 47100) == .unreachable) // no cert was seen
        #expect(await probe(info: nil, hash: nil).probe(address: "bad host", port: 47100) == .unreachable)
        #expect(await probe(info: nil, hash: nil).probe(address: "10.0.0.2", port: 70000) == .unreachable)
    }
}

struct DiscoveryMergeTests {
    private func svc(_ name: String, id: String?, iface: String = "en0") -> DiscoveryMerge.Service {
        var txt = ["name": name, "api": "1", "tls": "1", "fp": String(repeating: "a", count: 64)]
        if let id { txt["id"] = id }
        return .init(serviceName: name, txt: txt, endpoint: .service(name: name + iface, type: "_dysonharness._tcp", domain: "local", interface: nil))
    }

    @Test func dedupesByIdDropsIdlessAndSortsByName() {
        let hosts = DiscoveryMerge.hosts(from: [svc("Zed", id: "z"), svc("Alpha", id: "a"), svc("Alpha (2)", id: "a", iface: "en1"), svc("NoId", id: nil)])
        #expect(hosts.map(\.id) == ["a", "z"])
        #expect(hosts[0].endpoints.count == 2 && hosts[0].compatible)
    }
}
