package co.entitysystems.dysonremote.protocol

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.intOrNull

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

/**
 * C45 `GetMetaHud` result and `MetaHudChanged` payload: the Meta root's persistent HUD. [surface] is the C34 wire surface
 * (`surfaceId` `meta_hud_surface`), kept raw for [co.entitysystems.dysonremote.a2ui.A2uiSurface].
 */
@Serializable
data class MetaHudDto(val turnId: String, val surface: JsonObject) {
    val revision: Int get() = (surface["revision"] as? JsonPrimitive)?.intOrNull ?: 0
}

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
