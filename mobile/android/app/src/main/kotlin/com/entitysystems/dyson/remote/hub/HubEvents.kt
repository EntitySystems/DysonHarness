package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDto
import com.entitysystems.dyson.remote.protocol.SessionStatusDto
import com.entitysystems.dyson.remote.protocol.TurnDto

/** Server to client hub events (C12). Unknown events are ignored by the router. */
sealed interface HubEvent {
    data class TurnUpserted(val sessionId: String, val turn: TurnDto) : HubEvent
    data class SessionStatus(val sessionId: String, val status: SessionStatusDto) : HubEvent
    data object Revoked : HubEvent

    /** C21: full agent tree of a Meta root. */
    data class MetaAgentsChanged(val sessionId: String, val agents: MetaAgentsDto) : HubEvent

    /** C22: full plan list of a work directory. */
    data class PlansChanged(val workDirectoryId: String, val plans: List<PlanDto>) : HubEvent
}

/** Result of a hub call: expected failures are values, never exceptions. */
sealed interface HubResult<out T> {
    data class Ok<T>(val value: T) : HubResult<T>

    /** A HubException from the server; [message] is its text, e.g. `unknown_turn`. */
    data class Failed(val message: String) : HubResult<Nothing>

    /** Not connected (or the socket died mid-call). */
    data object NotConnected : HubResult<Nothing>
}
