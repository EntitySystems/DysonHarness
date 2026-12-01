package com.entitysystems.dyson.remote.pairing

import android.content.Context
import android.os.Build
import android.provider.Settings
import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.nav.Route
import com.entitysystems.dyson.remote.protocol.AuthRequestCreated
import com.entitysystems.dyson.remote.protocol.ContractCheck
import com.entitysystems.dyson.remote.protocol.checkContract
import com.entitysystems.dyson.remote.storage.HostStore
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.async
import kotlinx.coroutines.withContext
import kotlin.coroutines.cancellation.CancellationException
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** S3 states (plan 398, Pairing). [Waiting.rateLimitedInS] is the inline `pair_rate_limited` line while polling. */
sealed interface PairingUiState {
    data object Editing : PairingUiState
    data object Requesting : PairingUiState
    data class Waiting(val pairingCode: String, val elapsedS: Int, val rateLimitedInS: Int? = null) : PairingUiState
    data class RateLimited(val retryInS: Int, val tooManyPending: Boolean) : PairingUiState
    data object Unreachable : PairingUiState
    data object Denied : PairingUiState
    data object Expired : PairingUiState
    data object Ended : PairingUiState
    /** [message] null = show `common_server_error`. */
    data class Error(val message: String? = null) : PairingUiState
    data object Accepted : PairingUiState
}

data class PairingState(
    val hostName: String = "",
    val deviceName: String = "",
    val nameInvalid: Boolean = false,
    val ui: PairingUiState = PairingUiState.Editing,
    /** Consumable one-off navigation (accepted, identity changed, version gate); call [PairingViewModel.onNavHandled]. */
    val pendingNav: Route? = null,
)

/**
 * Pairing state machine (C4-C7, C10, C19, C20). The ticket survives configuration change and process recreation in
 * [savedState]; the token never goes there.
 */
class PairingViewModel(
    private val hostId: String,
    private val savedState: SavedStateHandle,
    private val hostStore: HostStore,
    private val api: PairingApi,
    /** Outlives this ViewModel: onCleared cannot use viewModelScope, which is already cancelled. */
    private val appScope: CoroutineScope,
    defaultDeviceName: String,
    private val appVersion: String,
    private val apiMajor: Int,
    /** Monotonic millis (SystemClock.elapsedRealtime); a parameter so tests can drive virtual time. */
    private val now: () -> Long,
) : ViewModel() {

    private val _state = MutableStateFlow(PairingState(deviceName = defaultDeviceName))
    val state: StateFlow<PairingState> = _state.asStateFlow()

    private var endpoint: HostEndpoint? = null
    private var pollJob: Job? = null
    private var tickJob: Job? = null
    private var requestJob: Job? = null
    private var rateLimitUntil: Long? = null // elapsedRealtime when the polling 429 ends

    private var ticketId: String?
        get() = savedState[KEY_TICKET]
        set(v) { savedState[KEY_TICKET] = v }
    private var pairingCode: String
        get() = savedState[KEY_CODE] ?: ""
        set(v) { savedState[KEY_CODE] = v }
    private var expiresInMs: Long
        get() = savedState[KEY_EXPIRES] ?: DEFAULT_EXPIRES_MS
        set(v) { savedState[KEY_EXPIRES] = v }
    private var startedAt: Long
        get() = savedState[KEY_STARTED] ?: 0L
        set(v) { savedState[KEY_STARTED] = v }

    init {
        viewModelScope.launch {
            val host = hostStore.host(hostId)
            endpoint = host?.endpoint
            _state.update { it.copy(hostName = host?.name ?: "") }
            if (ticketId != null) resume()
        }
    }

    fun onDeviceNameChange(value: String) = _state.update { it.copy(deviceName = value, nameInvalid = false) }

    /** "Request access" and "Request again". */
    fun onRequest() {
        if (requestJob?.isActive == true) return
        requestJob = viewModelScope.launch { request() }
    }

    /** Retry on Unreachable / Error: resumes the same ticket when one exists (C6), otherwise requests again. */
    fun onRetry() {
        if (ticketId != null) resume() else onRequest()
    }

    /** Cancel and Back while pending: best-effort DELETE, then the UI pops. */
    fun onCancel() {
        requestJob?.cancel()
        stopJobs()
        cancelTicket(appScope) // the screen pops right after, which cancels viewModelScope
    }

    fun onNavHandled() = _state.update { it.copy(pendingNav = null) }

    override fun onCleared() {
        // Leaving while pending (system back, swipe) must still DELETE; viewModelScope is cancelled by now.
        cancelTicket(appScope)
    }

    private fun cancelTicket(scope: CoroutineScope) {
        val ticket = ticketId ?: return
        val ep = endpoint ?: return
        clearTicket()
        scope.launch { api.cancel(ep, ticket) } // 404 (already terminal) and failures are ignored
    }

    private suspend fun request() {
        val host = hostStore.host(hostId)
        if (host == null || host.fingerprint.isBlank()) return setUi(PairingUiState.Error())
        endpoint = host.endpoint
        // Gate: the host's api must equal ours before any pairing call (checklist 2).
        when (checkContract(host.api, apiMajor)) {
            ContractCheck.Compatible -> Unit
            ContractCheck.UpdateApp -> return nav(Route.Blocked(hostId, BlockReason.UpdateApp))
            ContractCheck.UpdateDesktop -> return nav(Route.Blocked(hostId, BlockReason.UpdateDesktop))
        }
        val name = _state.value.deviceName.trim()
        if (!validDeviceName(name)) return _state.update { it.copy(nameInvalid = true) }
        _state.update { it.copy(deviceName = name) }
        while (true) {
            setUi(PairingUiState.Requesting)
            when (val r = createDetached(host.endpoint, name)) {
                is ApiResult.Ok -> {
                    ticketId = r.value.ticketId
                    pairingCode = r.value.pairingCode
                    expiresInMs = r.value.expiresInMs
                    startedAt = now()
                    rateLimitUntil = null
                    setUi(PairingUiState.Waiting(pairingCode, 0))
                    startTicker()
                    startPolling(r.value.pollAfterMs)
                    return
                }
                is ApiResult.RateLimited -> {
                    // Wait Retry-After (30 s for too_many_pending), counting down, then retry automatically.
                    for (left in r.retryAfterS downTo 1) {
                        setUi(PairingUiState.RateLimited(left, r.tooManyPending))
                        delay(1_000)
                    }
                }
                is ApiResult.Unreachable -> return setUi(PairingUiState.Unreachable)
                is ApiResult.PinMismatch -> return nav(Route.Blocked(hostId, BlockReason.IdentityChanged))
                else -> return setUi(PairingUiState.Error())
            }
        }
    }

    /**
     * The POST runs on [appScope]: leaving mid-flight must not abandon a ticket the server may already have created. If this
     * ViewModel is gone by the time a ticket comes back, that ticket is DELETEd.
     */
    private suspend fun createDetached(ep: HostEndpoint, name: String): ApiResult<AuthRequestCreated> {
        val call = appScope.async { api.createRequest(ep, name, appVersion) }
        return try {
            call.await()
        } catch (e: CancellationException) {
            appScope.launch { (call.await() as? ApiResult.Ok)?.let { api.cancel(ep, it.value.ticketId) } }
            throw e
        }
    }

    /** Resumes polling an existing ticket (after Unreachable/Error Retry, rotation or process recreation). */
    private fun resume() {
        val code = ticketId?.let { pairingCode } ?: return
        if (expired()) return finish(PairingUiState.Expired)
        stopJobs()
        setUi(PairingUiState.Waiting(code, elapsedS()))
        startTicker()
        startPolling(POLL_DEFAULT_MS)
    }

    private fun startTicker() {
        tickJob?.cancel()
        tickJob = viewModelScope.launch {
            while (isActive) {
                delay(1_000)
                if (expired()) return@launch finish(PairingUiState.Expired)
                val wait = rateLimitUntil?.let { ((it - now() + 999) / 1000).toInt().coerceAtLeast(0) }?.takeIf { it > 0 }
                _state.update {
                    val ui = it.ui
                    if (ui is PairingUiState.Waiting) it.copy(ui = ui.copy(elapsedS = elapsedS(), rateLimitedInS = wait)) else it
                }
            }
        }
    }

    private fun startPolling(firstDelayMs: Long) {
        pollJob?.cancel()
        pollJob = viewModelScope.launch {
            val ep = endpoint ?: return@launch
            val ticket = ticketId ?: return@launch
            var wait = clampDelay(firstDelayMs)
            var failures = 0
            while (isActive) {
                delay(wait)
                when (val r = api.poll(ep, ticket)) {
                    is ApiResult.Ok -> {
                        failures = 0
                        rateLimitUntil = null
                        val p = r.value
                        when (p.status) {
                            "pending" -> wait = clampDelay(p.retryAfterMs ?: POLL_DEFAULT_MS)
                            "denied" -> return@launch finish(PairingUiState.Denied)
                            "expired" -> return@launch finish(PairingUiState.Expired)
                            "accepted" -> return@launch accepted(p.token, p.deviceId)
                            else -> return@launch setUi(PairingUiState.Error())
                        }
                    }
                    // 404: unknown, cancelled or already delivered. Never poll that ticket again (C6).
                    is ApiResult.NotFound -> return@launch finish(PairingUiState.Ended)
                    is ApiResult.RateLimited -> {
                        wait = r.retryAfterS * 1_000L
                        rateLimitUntil = now() + wait
                        _state.update { s ->
                            val ui = s.ui
                            if (ui is PairingUiState.Waiting) s.copy(ui = ui.copy(rateLimitedInS = r.retryAfterS)) else s
                        }
                    }
                    is ApiResult.Unreachable -> {
                        // Retry silently at the same cadence; the 3rd consecutive failure shows Unreachable.
                        if (++failures >= MAX_NETWORK_FAILURES) return@launch setUi(PairingUiState.Unreachable)
                    }
                    is ApiResult.PinMismatch -> return@launch nav(Route.Blocked(hostId, BlockReason.IdentityChanged))
                    else -> return@launch setUi(PairingUiState.Error())
                }
            }
        }
    }

    /** The token is delivered exactly once (C5): store it first, only then report Accepted. */
    private suspend fun accepted(token: String?, deviceId: String?) {
        if (token == null || deviceId == null) return setUi(PairingUiState.Error())
        clearTicket() // delivered: nothing left to DELETE, even if the user leaves while this is saving
        // Back during the save cancels viewModelScope; the one-time token must still reach disk.
        val name = _state.value.deviceName
        val saved = withContext(NonCancellable) { hostStore.savePairing(hostId, token, deviceId, name) }
        if (!saved) return setUi(PairingUiState.Error())
        finish(PairingUiState.Accepted)
        nav(Route.WorkDirs(hostId))
    }

    /** Terminal outcome: the ticket is done on the server, so there is nothing left to DELETE. */
    private fun finish(ui: PairingUiState) {
        stopJobs()
        clearTicket()
        setUi(ui)
    }

    private fun stopJobs() {
        pollJob?.cancel()
        tickJob?.cancel()
    }

    private fun clearTicket() {
        savedState.remove<String>(KEY_TICKET)
        savedState.remove<String>(KEY_CODE)
    }

    private fun expired() = now() - startedAt >= expiresInMs
    private fun elapsedS() = ((now() - startedAt) / 1000).toInt().coerceAtLeast(0)
    private fun setUi(ui: PairingUiState) = _state.update { it.copy(ui = ui) }
    private fun nav(route: Route) = _state.update { it.copy(pendingNav = route) }

    companion object {
        private const val KEY_TICKET = "ticketId"
        private const val KEY_CODE = "pairingCode"
        private const val KEY_EXPIRES = "expiresInMs"
        private const val KEY_STARTED = "startedAtElapsed"
        private const val DEFAULT_EXPIRES_MS = 300_000L
        private const val POLL_DEFAULT_MS = 2_000L
        private const val MAX_NETWORK_FAILURES = 3

        fun clampDelay(ms: Long) = ms.coerceIn(1_000, 10_000)

        /** 1-64 chars after trimming; no control or bidi override characters (C4). */
        fun validDeviceName(name: String): Boolean =
            name.length in 1..64 && name.none { it.isISOControl() || it in BIDI }

        private val BIDI = "\u200E\u200F\u061C\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069".toSet()
    }
}

/** Prefill (plan 398, Pairing step 1): the user's device name, else "<manufacturer> <model>". */
fun defaultDeviceName(context: Context): String =
    Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME)?.takeIf { it.isNotBlank() }?.take(64)
        ?: "${Build.MANUFACTURER} ${Build.MODEL}".take(64)
