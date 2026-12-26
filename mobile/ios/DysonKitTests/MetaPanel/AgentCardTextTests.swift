import Foundation
import Testing
@testable import DysonKit

struct AgentCardTextTests {
    private func node(status: String = "Active", running: Bool = false, title: String? = nil, mode: String = "Drone", id: Int = 3,
                      model: String? = nil, activity: String? = nil, done: Int? = nil, total: Int? = nil) -> AgentNodeDto {
        AgentNodeDto(id: "n", subagentId: id, agentMode: mode, title: title, status: status, isRunning: running, modelLabel: model,
                     activity: activity, todoDone: done, todoTotal: total, children: [])
    }

    @Test func cueFollowsRunningThenStatus() {
        #expect(agentCue(status: "Completed", isRunning: true) == .running)
        #expect(agentCue(status: " active ", isRunning: false) == .running)
        #expect(agentCue(status: "COMPLETED", isRunning: false) == .completed)
        #expect(agentCue(status: "Failed", isRunning: false) == .failed)
        #expect(agentCue(status: "Blocked", isRunning: false) == .blocked)
        #expect(agentCue(status: "Stopped", isRunning: false) == .stopped)
        #expect(agentCue(status: "Interrupted", isRunning: false) == .interrupted)
        #expect(agentCue(status: "Weird", isRunning: false) == .unknown)
        #expect(agentCue(status: nil, isRunning: false) == .unknown)
    }

    @Test func statusLabelsNeverShowActive() {
        #expect(agentStatusLabel(.running, rawStatus: "Active") == L("meta_agent_status_running"))
        #expect(agentStatusLabel(.completed) == L("meta_agent_status_done"))
        #expect(agentStatusLabel(.unknown, rawStatus: "  Paused ") == "Paused")
        #expect(agentStatusLabel(.unknown, rawStatus: " ") == L("meta_agent_status_unknown"))
        #expect(AgentCue.allCases.count == 7)
    }

    @Test func modeLabelSplitsPascalCase() {
        #expect(agentModeLabel("MetaAgentDrone") == "Meta Agent Drone")
        #expect(agentModeLabel("Meta Agent Drone") == "Meta Agent Drone")
        #expect(agentModeLabel("Explore") == "Explore")
        #expect(agentModeLabel("  ") == L("meta_agent_mode_default"))
        #expect(agentModeLabel(nil) == L("meta_agent_mode_default"))
    }

    @Test func displayTitleFallsBackToMode() {
        #expect(agentDisplayTitle(title: "  Fix it ", agentMode: "Drone") == "Fix it")
        #expect(agentDisplayTitle(title: " ", agentMode: "MetaAgentDrone") == "Meta Agent Drone")
        #expect(agentLogTitle(node(title: "Roster")) == "Roster")
        #expect(agentLogTitle(node(title: nil, id: 7)) == "#7")
    }

    @Test func todosAreClamped() {
        #expect(agentTodoDone(done: 2, total: 5) == 2)
        #expect(agentTodoDone(done: 9, total: 5) == 5)
        #expect(agentTodoDone(done: -1, total: 5) == 0)
        #expect(agentTodoDone(done: nil, total: 5) == 0)
        #expect(agentTodoDone(done: 1, total: 0) == nil)
        #expect(agentTodoDone(done: 1, total: nil) == nil)
        #expect(agentTodoAccessible(done: 2, total: 5) == L("meta_agent_todos_a11y", "2", "5"))
        #expect(agentTodoAccessible(done: 2, total: nil) == nil)
    }

    @Test func nestedModelLabelOnlyWhenItDiffers() {
        #expect(showNestedModelLabel(child: "A", parent: "A") == false)
        #expect(showNestedModelLabel(child: "A", parent: "B"))
        #expect(showNestedModelLabel(child: "A", parent: nil))
        #expect(showNestedModelLabel(child: " ", parent: "B") == false)
        #expect(showNestedModelLabel(child: nil, parent: "B") == false)
    }

    @Test func accessibleNameJoinsParts() {
        let a = node(running: true, title: "Add panel", model: "Sonnet", activity: " Editing ", done: 2, total: 5)
        let name = agentAccessibleName(a)
        #expect(name == ["Add panel #3", "Drone", L("meta_agent_status_running"), L("meta_agent_todos_a11y", "2", "5"), "Editing", "Sonnet"].joined(separator: ", "))
        #expect(!agentAccessibleName(a, parentModelLabel: "Sonnet").contains("Sonnet"))
    }

    @Test func plansSplitActiveFromArchivedAndLabelStatus() throws {
        let plans: [PlanDto] = try TestFixtures.decode("hub-plans")
        let s = splitPlans(plans)
        #expect(s.active.map(\.id) == [14, 13, 12, 11] && s.archived.map(\.id) == [9])
        #expect(planStatusLabel("Building") == L("meta_plan_status_building"))
        #expect(planStatusLabel("stale") == L("meta_plan_status_stale"))
        #expect(planStatusLabel("Odd") == "Odd")
    }
}
