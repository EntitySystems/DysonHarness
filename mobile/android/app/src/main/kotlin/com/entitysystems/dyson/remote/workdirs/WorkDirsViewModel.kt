package com.entitysystems.dyson.remote.workdirs

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.protocol.parseUtc
import java.time.Instant
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

data class WorkDirsUiState(
    /** True until the first load finishes (success or failure). */
    val loading: Boolean = true,
    val refreshing: Boolean = false,
    val items: List<WorkDirectoryDto> = emptyList(),
    val error: Boolean = false,
)

/** Most recently opened first; never opened last, then by name. */
internal fun sortWorkDirs(items: List<WorkDirectoryDto>): List<WorkDirectoryDto> =
    items.sortedWith(
        compareByDescending<WorkDirectoryDto> { parseUtc(it.lastOpenedUtc) ?: Instant.MIN }.thenBy { it.name.lowercase() },
    )

/**
 * S4. [load] is `RemoteHub::listWorkDirectories` (the hub class is final, so tests pass a lambda). Loads once connected
 * and again after every reconnect ([connectedEpoch]).
 */
class WorkDirsViewModel(
    private val load: suspend () -> HubResult<List<WorkDirectoryDto>>,
    connState: StateFlow<ConnState>,
    connectedEpoch: StateFlow<Int>,
) : ViewModel() {
    private val _state = MutableStateFlow(WorkDirsUiState())
    val state: StateFlow<WorkDirsUiState> = _state.asStateFlow()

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
            is HubResult.Ok -> _state.update { WorkDirsUiState(loading = false, items = sortWorkDirs(r.value)) }
            else -> _state.update { it.copy(loading = false, refreshing = false, error = true) }
        }
    }
}
