package com.entitysystems.dyson.remote.events

import com.entitysystems.dyson.remote.hub.ConnState

sealed interface ConnectionEvent {
    /** Desktop hub connection changed; published by HubConnectionManager only when the state value changes. */
    data class HubConnection(val hostId: String?, val state: ConnState, val epoch: Int) : ConnectionEvent
}

/** Process visible or not (HubLifecycle ON_START / ON_STOP, published at once, before the 5 s hub grace). */
data class AppVisibility(val visible: Boolean)
