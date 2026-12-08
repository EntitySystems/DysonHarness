package com.entitysystems.dyson.remote.conversation

import com.entitysystems.dyson.remote.protocol.AgentNodeDto

/** S6.d7: which drones of a snapshot count as "just started". Pure, so the rules are tested without a ViewModel. */
object AgentStartRules {
    /**
     * Returns the new known-id set and the drones to announce. Only top-level drones count (nested workers, explores and
     * reviews never do). [known] only grows. A [silent] snapshot (the first of a connection) or a null [known] (nothing seen
     * yet) announces nothing and only records ids.
     */
    fun detect(known: Set<String>?, agents: List<AgentNodeDto>, silent: Boolean): Pair<Set<String>, List<AgentNodeDto>> {
        val drones = agents.filter { agentKind(it.agentMode) == AgentKind.Drone }
        val next = (known ?: emptySet()) + drones.map { it.id }
        val announced = if (silent || known == null) emptyList() else drones.filter { it.id !in known }
        return next to announced
    }
}
