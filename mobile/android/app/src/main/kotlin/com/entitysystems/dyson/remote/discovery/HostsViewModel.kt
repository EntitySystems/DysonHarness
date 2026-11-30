package com.entitysystems.dyson.remote.discovery

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.nav.Route
import com.entitysystems.dyson.remote.protocol.ContractCheck
import com.entitysystems.dyson.remote.protocol.checkContract
import com.entitysystems.dyson.remote.storage.HostStore
import com.entitysystems.dyson.remote.storage.PairedHost
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.onStart
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/** S1.b row. [online] = currently discovered; [identityChanged] = discovered with a different certificate pin (F6). */
data class PairedRow(val host: PairedHost, val online: Boolean, val identityChanged: Boolean)

data class HostsUiState(
    val paired: List<PairedRow> = emptyList(),
    val onNetwork: List<DiscoveredHost> = emptyList(),
    val scanning: Boolean = true,
    val discoveryFailed: Boolean = false,
)

@OptIn(ExperimentalCoroutinesApi::class)
class HostsViewModel(
    private val hostStore: HostStore,
    discovery: DiscoveryRepository,
    private val apiMajor: Int,
) : ViewModel() {

    private val scan = MutableStateFlow(0) // bumped to restart a failed scan
    private val nav = MutableStateFlow<Route?>(null)

    val state: StateFlow<HostsUiState> = combine(
        hostStore.hosts,
        scan.flatMapLatest { discovery.discover().onStart { emit(Discovery()) } },
    ) { stored, found -> merge(stored, found) }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), HostsUiState())

    /** One-off navigation target; the screen calls [onNavHandled] after using it. */
    val pendingNav: StateFlow<Route?> = nav

    fun onNavHandled() { nav.value = null }

    fun onRetryDiscovery() = scan.update { it + 1 }

    fun onForget(hostId: String) {
        viewModelScope.launch { hostStore.forget(hostId) }
    }

    /** Tap on a paired row: identity changed -> S8.b; version gate -> S8.c; no token -> pair again; else S4. */
    fun onPairedClick(row: PairedRow) {
        val h = row.host
        val found = discovered[h.id]
        viewModelScope.launch {
            // Keep a working address: only replace it when none is stored or discovery no longer reports it.
            // The port (SRV) is always refreshed, since the desktop port is configurable.
            if (found != null && !row.identityChanged) {
                val keep = h.lastAddress.isNotBlank() && h.lastAddress in found.addresses
                val address = if (keep) h.lastAddress else found.bestAddress
                if (address != null && (address != h.lastAddress || found.port != h.port)) hostStore.updateAddress(h.id, address, found.port)
            }
            nav.value = when {
                row.identityChanged -> Route.Blocked(h.id, BlockReason.IdentityChanged)
                else -> gate(h.id, h.api) ?: if (h.hasToken) Route.WorkDirs(h.id) else Route.Pairing(h.id)
            }
        }
    }

    /** Tap on a discovered row: incompatible -> S8.c; otherwise remember its pin and go to S3. */
    fun onDiscoveredClick(host: DiscoveredHost) {
        viewModelScope.launch {
            if (!host.compatible) {
                // api mismatch says which side to update; a missing tls/fp means this desktop cannot be paired.
                nav.value = gate(host.id, host.api) ?: Route.Blocked(host.id, BlockReason.UpdateDesktop)
                return@launch
            }
            val address = host.bestAddress ?: return@launch
            hostStore.savePendingPin(host.id, host.name, address, host.port, host.fp ?: return@launch, host.api ?: return@launch)
            nav.value = Route.Pairing(host.id)
        }
    }

    private var discovered: Map<String, DiscoveredHost> = emptyMap()

    private fun gate(hostId: String, api: Int?): Route? = when (checkContract(api, apiMajor)) {
        ContractCheck.Compatible -> null
        ContractCheck.UpdateApp -> Route.Blocked(hostId, BlockReason.UpdateApp)
        ContractCheck.UpdateDesktop -> Route.Blocked(hostId, BlockReason.UpdateDesktop)
    }

    private fun merge(stored: List<PairedHost>, found: Discovery): HostsUiState {
        discovered = found.hosts.associateBy { it.id }
        // Only hosts that completed pairing are "paired"; a pinned-but-unpaired entry shows up through discovery.
        val pairedHosts = stored.filter { it.pairedUtc != null }.sortedByDescending { it.pairedUtc }
        val rows = pairedHosts.map { h ->
            val d = discovered[h.id]
            PairedRow(h, online = d != null, identityChanged = d?.fp != null && !d.fp.equals(h.fingerprint, ignoreCase = true))
        }
        val pairedIds = pairedHosts.map { it.id }.toSet()
        return HostsUiState(rows, found.hosts.filter { it.id !in pairedIds }, scanning = !found.failed, discoveryFailed = found.failed)
    }
}
