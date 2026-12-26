import Foundation
import Testing
@testable import DysonKit

struct AgentStartRulesTests {
    private func node(_ id: String, mode: String = "Drone") -> AgentNodeDto {
        AgentNodeDto(id: id, subagentId: 1, agentMode: mode, title: nil, status: "Active", isRunning: true, modelLabel: nil, activity: nil,
                     todoDone: nil, todoTotal: nil, children: [])
    }

    @Test func firstSnapshotIsSilentButRecorded() {
        let r = AgentStartRules.detect(known: nil, agents: [node("a"), node("b")], silent: false)
        #expect(r.started.isEmpty && r.known == ["a", "b"])
        let s = AgentStartRules.detect(known: ["a"], agents: [node("a"), node("b")], silent: true)
        #expect(s.started.isEmpty && s.known == ["a", "b"])
    }

    @Test func newDroneIsAnnouncedOnce() {
        let first = AgentStartRules.detect(known: ["a"], agents: [node("a"), node("b")], silent: false)
        #expect(first.started.map(\.id) == ["b"])
        let again = AgentStartRules.detect(known: first.known, agents: [node("a"), node("b")], silent: false)
        #expect(again.started.isEmpty)
    }

    @Test func onlyDronesCount() {
        let r = AgentStartRules.detect(
            known: [], agents: [node("e", mode: "Explore"), node("r", mode: "Dyson Bug Review"), node("m", mode: "Meta Agent Drone"), node("x", mode: "Plan")],
            silent: false)
        #expect(r.started.map(\.id) == ["m"])
        #expect(agentKind("Drone") == .drone && agentKind("Explore") == .explore && agentKind("Security Review") == .review && agentKind("") == .other)
    }

    @Test func knownOnlyGrowsSoALeavingAndReturningDroneIsNotReannounced() {
        let left = AgentStartRules.detect(known: ["a", "b"], agents: [node("a")], silent: false)
        #expect(left.known == ["a", "b"])
        let back = AgentStartRules.detect(known: left.known, agents: [node("a"), node("b")], silent: false)
        #expect(back.started.isEmpty)
    }

    @Test func nestedDronesNeverStart() {
        var parent = node("p")
        parent.children = [node("child")]
        let r = AgentStartRules.detect(known: ["p"], agents: [parent], silent: false)
        #expect(r.started.isEmpty && r.known == ["p"])
    }
}
