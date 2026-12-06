package com.entitysystems.dyson.remote.events

import com.entitysystems.dyson.remote.background.KeeperState
import com.entitysystems.dyson.remote.background.SourceState
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDto

sealed interface ConnectionEvent {
    /** Desktop hub connection changed; published by HubConnectionManager only when the state value changes. */
    data class HubConnection(val hostId: String?, val state: ConnState, val epoch: Int) : ConnectionEvent

    /** A ConnectionSource changed its coarse state (not every backoff tick); the cloud stub never publishes. */
    data class SourceChanged(val sourceId: String, val state: SourceState) : ConnectionEvent

    /** The user ended the connection: S1 (also switch host and Forget, both land there) or the notification's Disconnect. */
    data class UserDisconnect(val hostId: String?, val reason: DisconnectReason) : ConnectionEvent
}

enum class DisconnectReason { Hosts, Forget, Notification }

sealed interface MetaAgentsEvent {
    /** Full agent tree of a Meta root; the newest snapshot replaces the held one. */
    data class Snapshot(val sessionId: String, val agents: MetaAgentsDto) : MetaAgentsEvent

    /** A direct-child drone the client saw appear (S6.d7); published by MetaPanelViewModel, read by ConversationViewModel. */
    data class Started(val sessionId: String, val node: AgentNodeDto) : MetaAgentsEvent
}

sealed interface PlansEvent {
    /** Full plan list (archived included) of a work directory; the newest snapshot replaces the held one. */
    data class Snapshot(val workDirectoryId: String, val plans: List<PlanDto>) : PlansEvent
}

/** Keeper transitions (Off, Held, Waiting, Probing); [hostName] is the connected host's name, if known. */
data class KeeperChanged(val state: KeeperState, val hostName: String?)

sealed interface NotificationEvent {
    /**
     * An attention notification was tapped. [workDirId] / [sessionId] are null when the app could not tell (the session was never
     * opened in this process, or a plan notification); AppNav then lands on the host's work directories (S4).
     */
    data class Opened(val hostId: String, val workDirId: String?, val sessionId: String?) : NotificationEvent
}

/** Process visible or not (HubLifecycle ON_START / ON_STOP, published at once, before the 5 s hub grace). */
data class AppVisibility(val visible: Boolean)
