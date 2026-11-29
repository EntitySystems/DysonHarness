package com.entitysystems.dyson.remote.sessions

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.parseUtc
import java.time.Instant
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

data class SessionsUiState(
    val loading: Boolean = true,
    val refreshing: Boolean = false,
    /** S5.c */
    val meta: List<SessionDto> = emptyList(),
    /** S5.d */
    val other: List<SessionDto> = emptyList(),
    val error: Boolean = false,
) {
    val isEmpty get() = meta.isEmpty() && other.isEmpty()
}

/** Latest activity first; sessions without activity last. */
internal fun sortSessions(items: List<SessionDto>): List<SessionDto> =
    items.sortedByDescending { parseUtc(it.lastActivityUtc) ?: Instant.MIN }

/** S5. [load] is `{ hub.listSessions(workDirId) }`. Refreshes once connected and after every reconnect. */
class SessionsViewModel(
    private val load: suspend () -> HubResult<List<SessionDto>>,
    connState: StateFlow<ConnState>,
    connectedEpoch: StateFlow<Int>,
) : ViewModel() {
    private val _state = MutableStateFlow(SessionsUiState())
    val state: StateFlow<SessionsUiState> = _state.asStateFlow()

    init {
        viewModelScope.launch {
            combine(connState, connectedEpoch) { s, e -> if (s is ConnState.Connected) e else null }
                .distinctUntilChanged()
                .filterNotNull()
                .collectLatest { fetch() }
        }
    }

    fun onRefresh() {
        viewModelScope.launch { fetch() }
    }

    private suspend fun fetch() {
        _state.update { it.copy(refreshing = true, error = false) }
        when (val r = load()) {
            is HubResult.Ok -> {
                val sorted = sortSessions(r.value)
                _state.update { SessionsUiState(loading = false, meta = sorted.filter { s -> s.isMetaAgent }, other = sorted.filterNot { s -> s.isMetaAgent }) }
            }
            else -> _state.update { it.copy(loading = false, refreshing = false, error = true) }
        }
    }
}
