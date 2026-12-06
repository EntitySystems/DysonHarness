package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable

/**
 * Meta panel DTOs (docs/remote/README.md, C21 agents and C22 plans). status is the desktop DysonSessionStatus name
 * (Active, Completed, Stopped, Failed, Interrupted, Blocked; unknown values render raw). Optional fields are absent on the wire.
 */
@Serializable
data class AgentNodeDto(
    val id: String,
    val subagentId: Int,
    val agentMode: String,
    val title: String? = null,
    val status: String,
    val isRunning: Boolean = false,
    val modelLabel: String? = null,
    val activity: String? = null,
    val todoDone: Int? = null,
    val todoTotal: Int? = null,
    val children: List<AgentNodeDto> = emptyList(),
)

/** Result of ListMetaAgents and payload of the MetaAgentsChanged push (a full snapshot). */
@Serializable
data class MetaAgentsDto(val agents: List<AgentNodeDto> = emptyList())

/** status: Draft | Building | Completed | Stale (unknown values render raw). archivedUtc set = archived. */
@Serializable
data class PlanDto(
    val id: Long,
    val title: String = "",
    val status: String,
    val updatedUtc: String,
    val archivedUtc: String? = null,
    val buildAgentId: String? = null,
)

/** GetPlan: the plan row plus its markdown body. */
@Serializable
data class PlanDetailDto(
    val id: Long,
    val title: String = "",
    val status: String,
    val updatedUtc: String,
    val archivedUtc: String? = null,
    val buildAgentId: String? = null,
    val markdown: String = "",
)
