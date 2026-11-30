package com.entitysystems.dyson.remote.discovery

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.nav.Route
import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.pairing.PairingApi
import com.entitysystems.dyson.remote.protocol.ContractCheck
import com.entitysystems.dyson.remote.protocol.InfoDto
import com.entitysystems.dyson.remote.protocol.checkContract
import com.entitysystems.dyson.remote.storage.HostStore
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

enum class ManualError { Unreachable, NotDyson, FingerprintMismatch }

/** S2.b content: what the desktop said and the address that answered. */
data class FingerprintStep(val info: InfoDto, val address: String, val port: Int)

data class ManualState(
    val host: String = "",
    val port: String,
    val loading: Boolean = false,
    val error: ManualError? = null,
    /** Non-null = S2.b, otherwise S2.a. */
    val step: FingerprintStep? = null,
    /** Consumable: S3 after "Fingerprint matches", S8.c when the contract major differs. */
    val pendingNav: Route? = null,
)

/**
 * S2: probe GET /info through the capture-only trust manager; the presented leaf hash must equal `info.fingerprint`;
 * only after the user confirms it against the desktop is the pin stored (trust on first use, C3).
 */
class ManualHostViewModel(
    private val api: PairingApi,
    private val hostStore: HostStore,
    private val apiMajor: Int,
    defaultPort: Int,
) : ViewModel() {
    private val _state = MutableStateFlow(ManualState(port = defaultPort.toString()))
    val state: StateFlow<ManualState> = _state.asStateFlow()

    fun onHostChange(v: String) = _state.update { it.copy(host = v, error = null) }
    fun onPortChange(v: String) = _state.update { it.copy(port = v.filter(Char::isDigit).take(5), error = null) }
    fun onNavHandled() = _state.update { it.copy(pendingNav = null) }

    /** Back to S2.a (the "Doesn't match" path closes the sheet; the host is not saved). */
    fun onReset() = _state.update { it.copy(step = null, error = null, loading = false) }

    fun onConnect() {
        val s = _state.value
        val host = s.host.trim().removePrefix("[").removeSuffix("]")
        val port = s.port.toIntOrNull()
        if (s.loading || host.isEmpty() || port == null || port !in 1..65535 || !HostEndpoint.isValidHost(host)) {
            return _state.update { it.copy(error = ManualError.Unreachable) }
        }
        _state.update { it.copy(loading = true, error = null) }
        viewModelScope.launch {
            val (result, seenHash) = api.probe(host, port)
            _state.update { st ->
                when {
                    result is ApiResult.Unreachable || result is ApiResult.PinMismatch -> st.copy(loading = false, error = ManualError.Unreachable)
                    result !is ApiResult.Ok -> st.copy(loading = false, error = ManualError.NotDyson)
                    !result.value.fingerprint.equals(seenHash, ignoreCase = true) -> st.copy(loading = false, error = ManualError.FingerprintMismatch)
                    else -> {
                        val info = result.value
                        when (checkContract(info.api, apiMajor)) {
                            ContractCheck.Compatible -> st.copy(loading = false, step = FingerprintStep(info, host, port))
                            ContractCheck.UpdateApp -> st.copy(loading = false, pendingNav = Route.Blocked(info.id, BlockReason.UpdateApp))
                            ContractCheck.UpdateDesktop -> st.copy(loading = false, pendingNav = Route.Blocked(info.id, BlockReason.UpdateDesktop))
                        }
                    }
                }
            }
        }
    }

    /** "Fingerprint matches": save the pin (unpaired) and go to S3. */
    fun onFingerprintMatches() {
        val step = _state.value.step ?: return
        viewModelScope.launch {
            val i = step.info
            hostStore.savePendingPin(i.id, i.name, step.address, step.port, i.fingerprint, i.api)
            _state.update { it.copy(pendingNav = Route.Pairing(i.id)) }
        }
    }
}

/** 4-character groups, 4 groups per line (S2.b). */
fun fingerprintLines(fp: String): List<String> = fp.chunked(4).chunked(4).map { it.joinToString(" ") }
