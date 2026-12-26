import Foundation
import Testing
@testable import DysonKit

@MainActor
struct PairingModelTests {
    nonisolated static let ticket = String(repeating: "t", count: 43)

    /// Create answers with code 482913; polls answer `poll`.
    func transport(poll: String) -> FakeTransport {
        FakeTransport { req in
            switch req.httpMethod {
            case "POST": .json(200, #"{"ticketId":"\#(Self.ticket)","pairingCode":"482913","pollAfterMs":1000,"expiresInMs":300000}"#)
            case "GET": .json(200, poll)
            default: .json(204, "")
            }
        }
    }

    func model(_ env: AppEnvironment, name: String? = "Test phone") -> PairingModel {
        env.hosts.savePendingPin(id: "h", name: "Desk", address: "10.0.0.2", port: 47100, fingerprint: String(repeating: "ab", count: 32), api: 1)
        return PairingModel(env: env, host: env.hosts.host(id: "h")!, deviceName: name, clock: FakeClock())
    }

    @Test func acceptedSavesTokenBeforeReporting() async {
        let env = makeTestEnv(transport: transport(poll: #"{"status":"accepted","token":"dyson1.abc","deviceId":"dev1"}"#))
        let m = model(env)
        await m.request()
        #expect(await eventually { m.state == .accepted(deviceId: "dev1") })
        #expect(env.tokens.load(hostId: "h")?.token == "dyson1.abc")
        #expect(env.hosts.host(id: "h")?.isPaired == true)
        #expect(env.hosts.host(id: "h")?.deviceName == "Test phone")
        env.tokens.deleteAll()
    }

    @Test func deniedShowsOutcome() async {
        let env = makeTestEnv(transport: transport(poll: #"{"status":"denied"}"#))
        let m = model(env)
        await m.request()
        #expect(await eventually { m.state == .denied })
        #expect(env.tokens.load(hostId: "h") == nil)
    }

    @Test func leavingWhilePendingDeletesTicket() async {
        let t = FakeTransport { req in
            req.httpMethod == "POST"
                ? .json(200, #"{"ticketId":"\#(Self.ticket)","pairingCode":"482913","pollAfterMs":1000,"expiresInMs":300000}"#)
                : .json(204, "")
        }
        let env = makeTestEnv(transport: t)
        env.hosts.savePendingPin(id: "h", name: "Desk", address: "10.0.0.2", port: 47100, fingerprint: String(repeating: "ab", count: 32), api: 1)
        let m = PairingModel(env: env, host: env.hosts.host(id: "h")!, deviceName: "Phone", clock: FakeClock(blocking: true))
        await m.request()
        #expect(await eventually { if case .waiting(let code, _) = m.state { code == "482913" } else { false } })
        await m.leave()
        #expect(t.requests.contains { $0.httpMethod == "DELETE" && $0.url?.path == "/api/remote/auth/requests/\(Self.ticket)" })
        #expect(await eventually { m.state == .cancelled })
    }

    @Test func doubleRequestCreatesOneTicket() async {
        let t = transport(poll: #"{"status":"pending"}"#)
        let env = makeTestEnv(transport: t)
        env.hosts.savePendingPin(id: "h", name: "Desk", address: "10.0.0.2", port: 47100, fingerprint: String(repeating: "ab", count: 32), api: 1)
        let m = PairingModel(env: env, host: env.hosts.host(id: "h")!, deviceName: "Phone", clock: FakeClock(blocking: true))
        let first = Task { await m.request() }
        let second = Task { await m.request() } // double tap, or keyboard Go + button
        await first.value
        await second.value
        await m.request() // while the ticket is pending
        #expect(await eventually { if case .waiting = m.state { true } else { false } })
        #expect(t.requests.filter { $0.httpMethod == "POST" }.count == 1)
        await m.leave()
    }

    @Test func requestAgainCancelsTheOldClient() async {
        let t = FakeTransport { req in
            switch req.httpMethod {
            case "POST": .json(200, #"{"ticketId":"\#(Self.ticket)","pairingCode":"482913","pollAfterMs":1000,"expiresInMs":300000}"#)
            case "GET": .json(500, "")
            default: .json(204, "")
            }
        }
        let env = makeTestEnv(transport: t)
        let m = model(env)
        await m.request()
        #expect(await eventually { m.state == .failed })
        await m.request() // "Request again": the old ticket is deleted, one new one is created
        #expect(await eventually { t.requests.contains { $0.httpMethod == "DELETE" } })
        #expect(await eventually { t.requests.filter { $0.httpMethod == "POST" }.count == 2 })
        try? await Task.sleep(for: .milliseconds(50))
        #expect(t.requests.filter { $0.httpMethod == "POST" }.count == 2)
    }

    @Test func invalidDeviceNameDoesNotRequest() async {
        let t = transport(poll: #"{"status":"pending"}"#)
        let env = makeTestEnv(transport: t)
        let m = model(env, name: "  \u{202E}  ")
        #expect(!m.isValidName)
        await m.request()
        #expect(m.state == .idle)
        #expect(t.requests.isEmpty)
    }

    @Test func codeIsGroupedAndSpokenByDigit() {
        #expect(PairingModel.groupCode("482913") == "482 913")
        #expect(PairingModel.spokenCode("482913") == "4 8 2 9 1 3")
        #expect(PairingModel.defaultDeviceName.hasSuffix("(Dyson Remote)"))
    }
}
