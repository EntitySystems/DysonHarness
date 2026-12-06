package com.entitysystems.dyson.remote.background

import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.DisconnectReason
import com.entitysystems.dyson.remote.discovery.DiscoveryRepository
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubConnectionManager
import com.entitysystems.dyson.remote.storage.HostStore
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.mapNotNull
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

/** Coarse state of one connection source. [Lost] is decided by the keeper's 2-minute grace, never by a source. */
sealed interface SourceState {
    data object Idle : SourceState
    data object Connecting : SourceState
    data class Connected(val hostId: String?, val label: String) : SourceState
    data object Lost : SourceState

    /** [revoked] = the host must be forgotten (Unauthorized, IdentityChanged); false = version mismatch. */
    data class Blocked(val revoked: Boolean) : SourceState
}

/** Something that can keep Dyson connected: the desktop hub today, a cloud connection later (D11). */
interface ConnectionSource {
    val id: String
    val state: StateFlow<SourceState>

    /** Scan and connect to [hostId] once (an exact reconnect tick, <= 30 s); true when connected. */
    suspend fun tryConnect(hostId: String): Boolean

    /** Scan only (an inexact tick, no foreground service): true when [hostId] was seen within [timeoutMs]. */
    suspend fun isNearby(hostId: String, timeoutMs: Long): Boolean

    /** The user ended the connection: drop the hold and the endpoint. */
    fun release()
}

/**
 * The desktop hub as a source. Maps [ConnState] to a coarse [SourceState] and publishes [ConnectionEvent.SourceChanged] only when
 * that value changes: backoff countdowns change [ConnState] every second. Releases on [ConnectionEvent.UserDisconnect].
 * Collects on [scope] and never blocks the publisher; subscribed before it returns (UNDISPATCHED).
 */
class DesktopConnectionSource(
    private val bus: AppEventBus,
    private val hubManager: HubConnectionManager,
    private val hostStore: HostStore,
    scope: CoroutineScope,
    private val discovery: DiscoveryRepository,
    /** True while the app is visible: a failed probe then leaves the endpoint to the screen that is using it. */
    private val isVisible: () -> Boolean = { false },
) : ConnectionSource {
    override val id = "desktop"
    private val _state = MutableStateFlow<SourceState>(SourceState.Idle)
    override val state: StateFlow<SourceState> = _state

    init {
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            bus.subscribe(Topics.Connection).collect { e ->
                when (e) {
                    is ConnectionEvent.HubConnection -> publish(map(e.hostId, e.state))
                    // S1 already called setEndpoint(null) itself; repeating it here would race a quick S1 -> S4 tap.
                    is ConnectionEvent.UserDisconnect -> if (e.reason != DisconnectReason.Hosts) release()
                    is ConnectionEvent.SourceChanged -> Unit
                }
            }
        }
    }

    private suspend fun map(hostId: String?, s: ConnState): SourceState = when (s) {
        ConnState.Idle -> SourceState.Idle
        ConnState.Connected -> SourceState.Connected(hostId, hostId?.let { hostStore.host(it)?.name }.orEmpty())
        ConnState.Connecting, is ConnState.Reconnecting, is ConnState.Unreachable, is ConnState.RateLimited, ConnState.Offline -> SourceState.Connecting
        ConnState.Unauthorized, ConnState.IdentityChanged -> SourceState.Blocked(revoked = true)
        is ConnState.VersionMismatch -> SourceState.Blocked(revoked = false)
    }

    private fun publish(next: SourceState) {
        if (_state.value == next) return
        _state.value = next
        bus.publish(Topics.Connection, ConnectionEvent.SourceChanged(id, next))
    }

    private suspend fun scan(hostId: String, timeoutMs: Long) = withTimeoutOrNull(timeoutMs) {
        // The timeout cancels the NSD flow, which releases the multicast lock.
        discovery.discover().mapNotNull { d -> d.hosts.firstOrNull { it.id == hostId && it.compatible && it.bestAddress != null } }.first()
    }

    override suspend fun isNearby(hostId: String, timeoutMs: Long): Boolean = scan(hostId, timeoutMs) != null

    /** Discover the host (<= 10 s, else the stored address once), hold the hub, wait for Connected or a block (<= 20 s). Never touches tokens or pins. */
    override suspend fun tryConnect(hostId: String): Boolean {
        val host = hostStore.host(hostId) ?: return false
        var ep = host.endpoint
        scan(hostId, DISCOVER_MS)?.let { seen ->
            val address = checkNotNull(seen.bestAddress)
            hostStore.updateAddress(hostId, address, seen.port)
            ep = ep.copy(address = address, port = seen.port)
        }
        hubManager.setEndpoint(ep)
        hubManager.setHeld(true)
        val last = withTimeoutOrNull(CONNECT_MS) {
            hubManager.state.first { it == ConnState.Connected || it == ConnState.Unauthorized || it == ConnState.IdentityChanged || it is ConnState.VersionMismatch }
        }
        if (last == ConnState.Connected) return true
        // ponytail: a connect that lands between the timeout and this check is dropped; the next tick finds it Connected.
        if (!isVisible() && hubManager.state.value != ConnState.Connected) {
            hubManager.setHeld(false)
            hubManager.setEndpoint(null)
        }
        return false
    }

    override fun release() {
        hubManager.setHeld(false)
        hubManager.setEndpoint(null)
    }
}

private const val DISCOVER_MS = 10_000L
private const val CONNECT_MS = 20_000L

/** ponytail: stub for the future cloud connection (D11). Idle forever, never connects, never publishes. */
class CloudConnectionSource : ConnectionSource {
    override val id = "cloud"
    override val state: StateFlow<SourceState> = MutableStateFlow(SourceState.Idle)
    override suspend fun tryConnect(hostId: String): Boolean = false
    override suspend fun isNearby(hostId: String, timeoutMs: Long): Boolean = false
    override fun release() = Unit
}
