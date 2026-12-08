package com.entitysystems.dyson.remote.settings

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.storage.AppSettings
import com.entitysystems.dyson.remote.storage.SettingsStore
import com.entitysystems.dyson.remote.storage.clampInterval
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch

/** S12. Rows apply immediately (no Save). [state] is null until the file is read. */
class SettingsViewModel(private val store: SettingsStore) : ViewModel() {
    val state: StateFlow<AppSettings?> = store.data.stateIn(viewModelScope, SharingStarted.Eagerly, null)

    fun onKeepConnected(on: Boolean) = edit { it.copy(keepConnected = on) }
    fun onAutoReconnect(on: Boolean) = edit { it.copy(autoReconnect = on) }
    fun onInterval(minutes: Int) = edit { it.copy(intervalMin = clampInterval(minutes)) }
    fun onNotifyAttention(on: Boolean) = edit { it.copy(notifyAttention = on) }

    /** The runtime notification permission request has returned (granted or not): never ask unprompted again. */
    fun onNotifPromptShown() = edit { it.copy(notifPromptShown = true) }

    private fun edit(transform: (AppSettings) -> AppSettings) {
        viewModelScope.launch { store.update(transform) }
    }
}
