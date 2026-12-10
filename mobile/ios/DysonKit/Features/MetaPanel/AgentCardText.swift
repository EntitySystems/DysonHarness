import Foundation

// Port of the desktop DysonAgentCardText (plan 480) and the pure helpers of the Android Meta panel. Keep them in step.

/// Visual/semantic state of an agent card; `labelKey` is the status word (the UI never shows "Active").
nonisolated enum AgentCue: CaseIterable, Equatable, Sendable {
    case running, completed, failed, blocked, stopped, interrupted, unknown

    var labelKey: String {
        switch self {
        case .running: "meta_agent_status_running"
        case .completed: "meta_agent_status_done"
        case .failed: "meta_agent_status_failed"
        case .blocked: "meta_agent_status_blocked"
        case .stopped: "meta_agent_status_stopped"
        case .interrupted: "meta_agent_status_interrupted"
        case .unknown: "meta_agent_status_unknown"
        }
    }
}

/// Running when `isRunning`, else the DysonSessionStatus name (case-insensitive); anything else is Unknown.
nonisolated func agentCue(status: String?, isRunning: Bool) -> AgentCue {
    if isRunning { return .running }
    switch status?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
    case "active": return .running
    case "completed": return .completed
    case "failed": return .failed
    case "blocked": return .blocked
    case "stopped": return .stopped
    case "interrupted": return .interrupted
    default: return .unknown
    }
}

nonisolated extension AgentNodeDto {
    var cue: AgentCue { agentCue(status: status, isRunning: isRunning) }
}

/// The status word; Unknown shows the trimmed raw status, or "Unknown".
nonisolated func agentStatusLabel(_ cue: AgentCue, rawStatus: String? = nil) -> String {
    if cue == .unknown, let raw = rawStatus?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty { return raw }
    return L(cue.labelKey)
}

/// Friendly mode name: PascalCase raw values are split into words ("MetaAgentDrone" -> "Meta Agent Drone"); blank is "Agent".
nonisolated func agentModeLabel(_ agentMode: String?) -> String {
    let raw = agentMode?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
    if raw.isEmpty { return L("meta_agent_mode_default") }
    var out = ""
    var prev: Character?
    for c in raw {
        if let p = prev, c.isUppercase, p.isLowercase || p.isNumber { out.append(" ") }
        out.append(c)
        prev = c
    }
    return out
}

/// Trimmed title, else the mode label.
nonisolated func agentDisplayTitle(title: String?, agentMode: String?) -> String {
    let t = title?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
    return t.isEmpty ? agentModeLabel(agentMode) : t
}

/// Done count clamped to 0...total, or nil when there is no total.
nonisolated func agentTodoDone(done: Int?, total: Int?) -> Int? {
    guard let total, total > 0 else { return nil }
    return min(max(done ?? 0, 0), total)
}

/// "2 of 5 tasks complete", or nil when there is no total.
nonisolated func agentTodoAccessible(done: Int?, total: Int?) -> String? {
    guard let d = agentTodoDone(done: done, total: total), let total else { return nil }
    return L("meta_agent_todos_a11y", String(d), String(total))
}

/// True when the child label is non-blank and not the parent's (ordinal).
nonisolated func showNestedModelLabel(child: String?, parent: String?) -> Bool {
    guard let child, !child.isBlank else { return false }
    return child != parent
}

/// VoiceOver name, comma-joined: title with #id, mode, status, todos, activity, and the model label when it differs from
/// `parentModelLabel` (nil parent = always when present).
nonisolated func agentAccessibleName(_ agent: AgentNodeDto, parentModelLabel: String? = nil) -> String {
    let title = agentDisplayTitle(title: agent.title, agentMode: agent.agentMode)
    var parts = [agent.subagentId > 0 ? "\(title) #\(agent.subagentId)" : title, agentModeLabel(agent.agentMode), agentStatusLabel(agent.cue, rawStatus: agent.status)]
    if let t = agentTodoAccessible(done: agent.todoDone, total: agent.todoTotal) { parts.append(t) }
    if let a = agent.activity?.trimmingCharacters(in: .whitespacesAndNewlines), !a.isEmpty { parts.append(a) }
    if let m = agent.modelLabel, showNestedModelLabel(child: m, parent: parentModelLabel) { parts.append(m.trimmingCharacters(in: .whitespacesAndNewlines)) }
    return parts.joined(separator: ", ")
}

/// Title of the read-only agent log (S6 opened from S10): the agent title, else "#subagentId" (the child is not in ListSessions).
nonisolated func agentLogTitle(_ agent: AgentNodeDto) -> String {
    if let t = agent.title, !t.isBlank { return t }
    return "#\(agent.subagentId)"
}

/// Active plans first (server order), archived plans apart.
nonisolated func splitPlans(_ plans: [PlanDto]) -> (active: [PlanDto], archived: [PlanDto]) {
    (plans.filter { $0.archivedUtc == nil }, plans.filter { $0.archivedUtc != nil })
}

/// Localized plan status; an unknown status renders raw.
nonisolated func planStatusLabel(_ status: String) -> String {
    switch status.lowercased() {
    case "draft": L("meta_plan_status_draft")
    case "building": L("meta_plan_status_building")
    case "completed": L("meta_plan_status_completed")
    case "stale": L("meta_plan_status_stale")
    default: status
    }
}
