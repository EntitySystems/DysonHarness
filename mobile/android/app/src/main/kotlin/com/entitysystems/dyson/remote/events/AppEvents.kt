package com.entitysystems.dyson.remote.events

import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDto

sealed interface ConnectionEvent {
    /** Desktop hub connection changed; published by HubConnectionManager only when the state value changes. */
    data class HubConnection(val hostId: String?, val state: ConnState, val epoch: Int) : ConnectionEvent
}

sealed interface MetaAgentsEvent {
    /** Full agent tree of a Meta root; the newest snapshot replaces the held one. */
    data class Snapshot(val sessionId: String, val agents: MetaAgentsDto) : MetaAgentsEvent
}

sealed interface PlansEvent {
    /** Full plan list (archived included) of a work directory; the newest snapshot replaces the held one. */
    data class Snapshot(val workDirectoryId: String, val plans: List<PlanDto>) : PlansEvent
}

/** Process visible or not (HubLifecycle ON_START / ON_STOP, published at once, before the 5 s hub grace). */
data class AppVisibility(val visible: Boolean)
