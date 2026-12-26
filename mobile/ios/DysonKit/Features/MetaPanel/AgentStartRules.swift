import Foundation

/// Desktop agent modes: Drone, "Meta Agent Drone", Explore, "Dyson Bug Review" and the other *Review agents; anything else is Other.
nonisolated enum AgentKind: Equatable, Sendable { case drone, explore, review, other }

nonisolated func agentKind(_ agentMode: String) -> AgentKind {
    let m = agentMode.lowercased()
    if m.contains("review") { return .review }
    if m.hasPrefix("explore") { return .explore }
    if m.contains("drone") { return .drone }
    return .other
}

/// S6.d7: which drones of a snapshot count as "just started". Pure, so the rules are tested without a model.
nonisolated enum AgentStartRules {
    /// Returns the new known-id set and the drones to announce. Only top-level drones count (nested workers, explores and reviews
    /// never do). `known` only grows. A `silent` snapshot (the first of a connection) or a nil `known` (nothing seen yet)
    /// announces nothing and only records ids.
    static func detect(known: Set<String>?, agents: [AgentNodeDto], silent: Bool) -> (known: Set<String>, started: [AgentNodeDto]) {
        let drones = agents.filter { agentKind($0.agentMode) == .drone }
        let next = (known ?? []).union(drones.map(\.id))
        let started = silent || known == nil ? [] : drones.filter { !(known?.contains($0.id) ?? false) }
        return (next, started)
    }
}
