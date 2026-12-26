import Foundation
import Testing
@testable import DysonKit

/// Port of Android `AttentionRulesTest`.
struct AttentionRulesTests {
    private let on = AppSettings()

    private func question(_ id: String, answered: Bool = false) throws -> HubEvent {
        var q: [String: JSONValue] = ["id": .string(id), "question": .string("Which?")]
        if answered { q["answer"] = .object(["answeredUtc": .string("2026-01-01T00:00:01Z")]) }
        let turn = try JSONValue.object([
            "id": .string("t-\(id)"), "kind": .string("Question"), "startedUtc": .string("2026-01-01T00:00:00Z"), "question": .object(q),
        ]).decoded(TurnDto.self)
        return .turnUpserted(sessionId: "s1", turn: turn)
    }

    private func status(_ busy: Bool, session: String = "s1") -> HubEvent {
        .sessionStatus(sessionId: session, status: SessionStatusDto(status: busy ? "Active" : "Completed", isBusy: busy, queuedCount: 0))
    }

    private func agents(_ a: (String, String)...) -> HubEvent {
        let nodes = a.enumerated().map { i, p in
            AgentNodeDto(id: p.0, subagentId: i + 1, agentMode: "Drone", status: p.1, isRunning: false, children: [])
        }
        return .metaAgentsChanged(sessionId: "m1", agents: MetaAgentsDto(agents: nodes))
    }

    private func plans(_ status: String) -> HubEvent {
        .plansChanged(workDirectoryId: "w1", plans: [PlanDto(id: 7, title: "Plan seven", status: status, updatedUtc: "2026-01-01T00:00:00Z")])
    }

    private func run(_ events: [HubEvent], visible: Bool = false, settings: AppSettings? = nil) -> [NotificationSpec] {
        var memory = AttentionMemory()
        var out: [NotificationSpec] = []
        for e in events {
            let r = AttentionRules.decide(e, memory: memory, visible: visible, settings: settings ?? on)
            memory = r.memory
            out += r.specs
        }
        return out
    }

    @Test func unansweredQuestionNotifiesOncePerQuestionId() throws {
        let specs = run([try question("q1"), try question("q1"), try question("q2")])
        #expect(specs.map(\.kind) == [.question, .question])
        #expect(specs[0].sessionId == "s1")
    }

    @Test func answeredQuestionAndTurnsWithoutOneAreSilent() throws {
        #expect(run([try question("q1", answered: true)]).isEmpty)
        let plain = try JSONValue.object(["id": .string("t"), "kind": .string("Agent"), "startedUtc": .string("2026-01-01T00:00:00Z")])
            .decoded(TurnDto.self)
        #expect(run([.turnUpserted(sessionId: "s1", turn: plain)]).isEmpty)
    }

    @Test func busyToIdleNotifiesOnceAndIdleFirstDoesNot() {
        #expect(run([status(false)]).isEmpty)
        #expect(run([status(true), status(true), status(false), status(false)]).map(\.kind) == [.runDone])
        // Another session's idle is not this session's finish.
        #expect(run([status(true, session: "s1"), status(false, session: "s2")]).isEmpty)
    }

    @Test func firstAgentSnapshotIsABaselineAndNeverNotifies() {
        #expect(run([agents(("a", "Blocked"), ("b", "Failed"), ("c", "Completed"))]).isEmpty)
    }

    @Test func agentLeavingActiveNotifiesByNewStatus() {
        let specs = run([
            agents(("a", "Active"), ("b", "Active"), ("c", "Active"), ("d", "Active")),
            agents(("a", "Blocked"), ("b", "Failed"), ("c", "Completed"), ("d", "Active")),
            agents(("a", "Blocked"), ("b", "Failed"), ("c", "Completed"), ("d", "Active")), // unchanged: nothing more
        ])
        #expect(specs.map(\.kind) == [.agentBlocked, .agentFailed, .agentDone])
        #expect(specs.map(\.arg) == ["1", "2", "3"])
        #expect(specs[0].sessionId == "m1")
        #expect(specs[0].key == "agent:a")
    }

    @Test func rebaselineSilencesTheNextSnapshotAfterAReconnect() {
        var m = AttentionRules.decide(agents(("a", "Active")), memory: AttentionMemory(), visible: false, settings: on).memory
        m = m.rebaseline()
        #expect(AttentionRules.decide(agents(("a", "Completed")), memory: m, visible: false, settings: on).specs.isEmpty)
    }

    @Test func planBuildingToCompletedNotifies() {
        let specs = run([plans("Building"), plans("Building"), plans("Completed"), plans("Completed")])
        #expect(specs.map(\.kind) == [.planBuilt])
        #expect(specs[0].arg == "Plan seven")
        #expect(specs[0].workDirId == "w1")
        #expect(specs[0].key == "plan:7")
        #expect(run([plans("Completed")]).isEmpty) // first snapshot is the baseline
        #expect(run([plans("Draft"), plans("Completed")]).isEmpty)
    }

    @Test func visibleOrDisabledSuppressesSpecsButMemoryAdvances() throws {
        #expect(run([try question("q1"), status(true), status(false)], visible: true).isEmpty)
        var off = on
        off.notifyAttention = false
        #expect(run([try question("q1")], settings: off).isEmpty)
        // A question seen while visible is remembered: it does not notify later when the app is in the background.
        let seen = AttentionRules.decide(try question("q1"), memory: AttentionMemory(), visible: true, settings: on).memory
        #expect(AttentionRules.decide(try question("q1"), memory: seen, visible: false, settings: on).specs.isEmpty)
    }

    @Test func revokedPostsNothing() {
        #expect(run([.revoked]).isEmpty)
    }

    @Test func seenQuestionsAreCappedToTheNewest() throws {
        var m = AttentionMemory()
        for i in 0...AttentionRules.maxSeen {
            m = AttentionRules.decide(try question("q\(i)"), memory: m, visible: false, settings: on).memory
        }
        #expect(m.seenQuestions.count == AttentionRules.maxSeen)
        #expect(!m.seenQuestions.contains("q0") && m.seenQuestions.last == "q\(AttentionRules.maxSeen)")
    }
}
