package com.entitysystems.dyson.remote.a2ui

import com.entitysystems.dyson.remote.protocol.AgentNodeDto

/**
 * What a SubagentTasks row shows (port of `DysonA2uiSubagentTasks.Build`). Derived from the C21 agent tree, so there is no new
 * contract: the desktop strings are the same ("Agent #N not found.", "Agent #N was stopped.", title "Agent" when blank, X/N pill).
 */
internal sealed interface SubagentCard {
    /** Card text instead of a row: the agent is not in the tree, or it was stopped. */
    data class Note(val agentId: Int, val stopped: Boolean) : SubagentCard

    data class Row(
        val agentId: Int,
        val title: String,
        val status: String,
        val isRunning: Boolean,
        val complete: Int,
        val total: Int,
        /** The session the row opens (C21 `id`, for `onOpenAgent`). */
        val openId: String,
        val children: List<AgentNodeDto>,
    ) : SubagentCard {
        val pill: String get() = "$complete/$total"
    }
}

/** First node with [AgentNodeDto.subagentId] == [agentId] anywhere in the tree (depth first), or null. */
internal fun findAgent(agents: List<AgentNodeDto>, agentId: Int): AgentNodeDto? {
    for (a in agents) {
        if (a.subagentId == agentId) return a
        findAgent(a.children, agentId)?.let { return it }
    }
    return null
}

/** Card for [agentId] in [agents]; a missing agent is a "not found" note. Never throws. */
internal fun buildSubagentCard(agents: List<AgentNodeDto>, agentId: Int): SubagentCard =
    cardOf(findAgent(agents, agentId), agentId)

internal fun cardOf(node: AgentNodeDto?, agentId: Int = node?.subagentId ?: 0): SubagentCard {
    if (node == null) return SubagentCard.Note(agentId, stopped = false)
    if (node.status == "Stopped") return SubagentCard.Note(agentId, stopped = true)
    return SubagentCard.Row(
        agentId = agentId,
        title = node.title?.takeIf { it.isNotBlank() } ?: "Agent",
        status = node.status,
        isRunning = node.status == "Active", // same one-field rule as the desktop (the latest turn is not read)
        complete = node.todoDone ?: 0,
        total = node.todoTotal ?: 0,
        openId = node.id,
        children = node.children,
    )
}
