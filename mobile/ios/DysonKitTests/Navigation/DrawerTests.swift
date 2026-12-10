import Foundation
import Testing
@testable import DysonKit

@MainActor
struct DrawerTests {
    let dirA = WorkDirectoryDto(id: "w1", name: "Alpha", path: "/a", lastOpenedUtc: nil)
    let dirB = WorkDirectoryDto(id: "w2", name: "beta", path: "/b", lastOpenedUtc: "2026-12-01T10:00:00Z")
    let dirC = WorkDirectoryDto(id: "w3", name: "Gamma", path: "/c", lastOpenedUtc: "2026-12-05T10:00:00.1234567Z")

    @Test func workDirsSortRecentFirstNeverOpenedLastThenName() {
        let never2 = WorkDirectoryDto(id: "w4", name: "aardvark", path: "/d", lastOpenedUtc: nil)
        #expect(sortWorkDirs([dirA, dirB, dirC, never2]).map(\.id) == ["w3", "w2", "w4", "w1"])
    }

    @Test func sessionsSortByActivityDescending() throws {
        let s: [SessionDto] = try TestFixtures.decode("hub-sessions")
        #expect(sortSessions(s.reversed()).map(\.agentMode) == ["Work", "Meta Agent", "Plan"])
    }

    @Test func openingAMetaRootResetsTheStack() {
        let stack = NavStack.metaRootStack(hostId: "h", workDir: dirA, sessionId: "meta-w1", title: "Meta Agent")
        #expect(stack == [.conversation(hostId: "h", workDir: dirA, sessionId: "meta-w1", isMetaRoot: true, title: "Meta Agent")])
    }

    @Test func allSessionsPopsToAnExistingS5() {
        let s5 = Route.sessions(hostId: "h", workDir: dirA)
        let meta = NavStack.metaRootStack(hostId: "h", workDir: dirA, sessionId: "meta-w1")[0]
        let classic = Route.conversation(hostId: "h", workDir: dirA, sessionId: "s-1", isMetaRoot: false, title: nil)
        #expect(NavStack.pushSessions([meta], hostId: "h", workDir: dirA) == [meta, s5])
        #expect(NavStack.pushSessions([meta, s5, classic], hostId: "h", workDir: dirA) == [meta, s5])
        #expect(NavStack.pushSessions([meta, s5], hostId: "h", workDir: dirA) == [meta, s5])
        #expect(NavStack.pushSessions([meta, s5], hostId: "h", workDir: dirB).count == 3) // another directory: a new S5
    }

    @Test func drawerListsDirsAndOpensOthersOnly() async throws {
        let bus = AppEventBus()
        let (repo, calls) = makeRepo(bus: bus) { t, a in
            switch t {
            case "ListWorkDirectories": .array([dirA, dirB, dirC].map { .object(["id": .string($0.id), "name": .string($0.name), "path": .string($0.path), "lastOpenedUtc": JSONValue.string($0.lastOpenedUtc)]) })
            case "OpenMetaSession": .object(["id": .string("meta-\(a[0].string ?? "")"), "agentMode": .string("Meta Agent"), "status": .string("Active"), "isMetaAgent": .bool(true)])
            default: nil
            }
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = WorkDirDrawerModel(supervisor: sup, currentWorkDirId: "w2")
        await m.load()
        #expect(m.dirs.map(\.id) == ["w3", "w2", "w1"])
        #expect(m.isCurrent(dirB))
        #expect(await m.open(dirB) == nil)
        #expect(calls.all.filter { $0.target == "OpenMetaSession" }.isEmpty)
        let opened = await m.open(dirC)
        #expect(opened?.id == "meta-w3" && m.opening == nil && m.failure == nil)
    }

    @Test func drawerLoadFailureShowsErrorAndRetryClearsIt() async throws {
        let bus = AppEventBus()
        let fail = Box<Bool>()
        let (repo, _) = makeRepo(bus: bus) { t, _ in
            guard t == "ListWorkDirectories" else { return nil }
            if fail.all.isEmpty { fail.append(true); throw HubError.server("boom") }
            return .array([.object(["id": .string("w1"), "name": .string("Alpha"), "path": .string("/a"), "lastOpenedUtc": .null])])
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = WorkDirDrawerModel(supervisor: sup, currentWorkDirId: "w1")
        #expect(m.reloadKey == sup.epoch)
        await m.load()
        #expect(m.loadFailed && m.dirs.isEmpty)
        await m.load()
        #expect(!m.loadFailed && m.dirs.map(\.id) == ["w1"])
    }

    @Test func failedOpenSetsFailureAndRetryWorks() async throws {
        let bus = AppEventBus()
        let fail = Box<Bool>()
        let (repo, _) = makeRepo(bus: bus) { t, _ in
            if t == "OpenMetaSession" {
                if fail.all.isEmpty { fail.append(true); throw HubError.server("boom") }
                return .object(["id": .string("meta-w1"), "agentMode": .string("Meta Agent"), "status": .string("Active"), "isMetaAgent": .bool(true)])
            }
            return nil
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = WorkDirsModel(supervisor: sup)
        #expect(await m.open(dirA) == nil)
        #expect(m.openFailed == dirA && m.opening == nil)
        #expect(await m.open(dirA)?.id == "meta-w1")
        #expect(m.openFailed == nil)
    }

    @Test func sessionsModelSplitsMetaAndFollowsStatusPushes() async throws {
        let bus = AppEventBus()
        let fixture = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-sessions"))
        let (repo2, _) = makeRepo(bus: bus) { t, _ in t == "ListSessions" ? fixture : nil }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo2)
        let m = SessionsModel(supervisor: sup, bus: bus, workDir: dirA)
        let task = Task { await m.run() }
        #expect(await eventually { !m.loading })
        #expect(m.meta.map(\.agentMode) == ["Meta Agent"] && m.other.map(\.agentMode) == ["Work", "Plan"])
        repo2.route(target: "SessionStatus", arguments: [.string("c3d4e5f6-a7b8-4c9d-8e1f-2a3b4c5d6e7f"),
                                                         .object(["status": .string("Active"), "isBusy": .bool(true), "queuedCount": .int(1)])])
        #expect(await eventually { m.other.last?.isBusy == true })
        #expect(m.other.last?.queuedCount == 1)
        task.cancel()
    }
}
