package com.entitysystems.dyson.remote.share

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.conversation.MAX_MESSAGE_CHARS
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.hub.blockReason
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.protocol.SendPromptResult
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.storage.PairedHost
import com.entitysystems.dyson.remote.workdirs.sortWorkDirs
import java.io.File
import java.util.UUID
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/** The hub calls the share screen needs. [RemoteHub] is final, so tests implement this; [asShareHub] adapts the real one. */
interface ShareHub {
    suspend fun listWorkDirectories(): HubResult<List<WorkDirectoryDto>>
    suspend fun openMetaSession(workDirectoryId: String): HubResult<SessionDto>
    suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?): HubResult<SendPromptResult>
    suspend fun sendPromptWithUploads(sessionId: String, text: String?, clientMessageId: String?, uploadIds: List<String>): HubResult<SendPromptResult>
}

fun RemoteHub.asShareHub(): ShareHub {
    val hub = this
    return object : ShareHub {
        override suspend fun listWorkDirectories() = hub.listWorkDirectories()
        override suspend fun openMetaSession(workDirectoryId: String) = hub.openMetaSession(workDirectoryId)
        override suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?) = hub.sendPrompt(sessionId, text, clientMessageId)
        override suspend fun sendPromptWithUploads(sessionId: String, text: String?, clientMessageId: String?, uploadIds: List<String>) =
            hub.sendPromptWithUploads(sessionId, text, clientMessageId, uploadIds)
    }
}

enum class ShareErrorKind { Offline, Unpaired, Identity, UpdateDesktop, UpdateApp, TooLarge, TooMany, BadFile, Server, Desktop }

/** [message] is the desktop's own text for [ShareErrorKind.Desktop] (e.g. the open-on-desktop hint). */
data class ShareError(val kind: ShareErrorKind, val message: String? = null)

enum class SharePhase { Loading, NotPaired, Picking, Uploading, Error, Done }

/** Where to go once the send succeeded: the existing notification-tap extras of MainActivity. */
data class ShareTarget(val hostId: String, val workDirId: String, val sessionId: String)

data class ShareUiState(
    val phase: SharePhase = SharePhase.Loading,
    val hosts: List<PairedHost> = emptyList(),
    val hostId: String? = null,
    val conn: ConnState = ConnState.Idle,
    val dirs: List<WorkDirectoryDto> = emptyList(),
    val dirsLoading: Boolean = true,
    val dirsError: Boolean = false,
    val dirId: String? = null,
    val text: String = "",
    /** True until the intent's files are copied to the cache. */
    val reading: Boolean = true,
    val items: List<ShareItem> = emptyList(),
    /** Upload progress: index of the file in flight and its bytes sent. */
    val uploadIndex: Int = 0,
    val sentBytes: Long = 0,
    val error: ShareError? = null,
    val target: ShareTarget? = null,
) {
    /** A blocking connection state (revoked, pin changed, version) as an error; shown instead of a banner. */
    val blocked: ShareError?
        get() = when (conn.blockReason()) {
            BlockReason.Revoked -> ShareError(ShareErrorKind.Unpaired)
            BlockReason.IdentityChanged -> ShareError(ShareErrorKind.Identity)
            BlockReason.UpdateApp -> ShareError(ShareErrorKind.UpdateApp)
            BlockReason.UpdateDesktop -> ShareError(ShareErrorKind.UpdateDesktop)
            null -> null
        }

    /** Per-item problem: its own (too large, unreadable) or "over 8 files" for the ones past the limit. */
    fun issueOf(index: Int): ShareIssue? = items.getOrNull(index)?.issue ?: if (index >= MAX_SHARE_FILES) ShareIssue.OverCount else null

    val textTooLong get() = text.length > MAX_MESSAGE_CHARS

    val canSend: Boolean
        get() = (phase == SharePhase.Picking || phase == SharePhase.Error) && !reading &&
            conn is ConnState.Connected && hostId != null && dirId != null &&
            (text.isNotBlank() || items.isNotEmpty()) && !textTooLong && items.indices.none { issueOf(it) != null }

    val uploading get() = phase == SharePhase.Uploading

    /** 0..1 over the bytes of every file that must go up (files already uploaded count as sent). */
    val overallProgress: Float
        get() {
            val total = items.sumOf { it.size }
            if (total <= 0) return 0f
            val done = items.withIndex().sumOf { (i, it) -> if (it.uploadId != null) it.size else if (i == uploadIndex) sentBytes else 0L }
            return (done.toFloat() / total).coerceIn(0f, 1f)
        }
}

internal fun hubError(r: HubResult<*>): ShareError = when (r) {
    HubResult.NotConnected -> ShareError(ShareErrorKind.Offline)
    is HubResult.Failed -> when {
        r.message.contains("method does not exist", ignoreCase = true) || r.message.contains("method not found", ignoreCase = true) ->
            ShareError(ShareErrorKind.UpdateDesktop)
        r.message.contains("upload_not_found", ignoreCase = true) -> ShareError(ShareErrorKind.Server)
        else -> ShareError(ShareErrorKind.Desktop, r.message.substringAfter("HubException: ").trim())
    }
    is HubResult.Ok -> ShareError(ShareErrorKind.Server)
}

internal fun apiError(r: ApiResult<*>): ShareError = when (r) {
    is ApiResult.Ok -> ShareError(ShareErrorKind.Server)
    is ApiResult.HttpError -> ShareError(if (r.code == 413) ShareErrorKind.TooLarge else if (r.code == 400) ShareErrorKind.BadFile else ShareErrorKind.Server)
    is ApiResult.RateLimited -> ShareError(ShareErrorKind.TooMany)
    ApiResult.NotFound -> ShareError(ShareErrorKind.UpdateDesktop) // an old desktop has no uploads route
    ApiResult.ServerError -> ShareError(ShareErrorKind.Server)
    ApiResult.Unreachable -> ShareError(ShareErrorKind.Offline)
    ApiResult.PinMismatch -> ShareError(ShareErrorKind.Identity)
    is ApiResult.Unauthorized -> ShareError(ShareErrorKind.Unpaired)
}

private const val PROGRESS_STEP = 64L * 1024

/**
 * The share screen (S-SHARE). [loadHosts] is the paired hosts (only those with a token are offered); [lastHostId] preselects one;
 * [selectHost] points the hub at it (HubConnectionManager.setEndpoint). The cache copies in [workDir] are deleted when the
 * ViewModel is cleared (cancel, back or done).
 */
class ShareViewModel(
    private val loadHosts: suspend () -> List<PairedHost>,
    private val lastHostId: suspend () -> String?,
    private val selectHost: (PairedHost) -> Unit,
    connState: StateFlow<ConnState>,
    connectedEpoch: StateFlow<Int>,
    private val hub: ShareHub,
    private val uploader: ShareUpload,
    val workDir: File,
    private val io: CoroutineDispatcher = Dispatchers.IO,
    private val newMessageId: () -> String = { UUID.randomUUID().toString() },
) : ViewModel() {
    private val _state = MutableStateFlow(ShareUiState())
    val state: StateFlow<ShareUiState> = _state.asStateFlow()

    private var sendJob: Job? = null
    private var readStarted = false
    private val messageId by lazy(newMessageId)

    init {
        viewModelScope.launch {
            val hosts = loadHosts().filter { it.hasToken }
            if (hosts.isEmpty()) {
                _state.update { it.copy(phase = SharePhase.NotPaired, reading = false) }
                return@launch
            }
            val first = hosts.firstOrNull { it.id == lastHostId() } ?: hosts.first()
            _state.update { it.copy(phase = SharePhase.Picking, hosts = hosts, hostId = first.id) }
            selectHost(first)
        }
        viewModelScope.launch {
            combine(connState, connectedEpoch) { s, e -> s to e }.collectLatest { (s, _) ->
                _state.update { it.copy(conn = s) }
                if (s is ConnState.Connected) fetchDirs()
            }
        }
    }

    /** Copies the shared files once ([load] gets [workDir] and runs on the IO dispatcher); a recreated activity does not repeat it. */
    fun read(load: (File) -> ShareInput) {
        if (readStarted) return
        readStarted = true
        viewModelScope.launch {
            val input = withContext(io) { load(workDir) }
            _state.update { it.copy(text = input.text, items = input.items, reading = false) }
        }
    }

    private suspend fun fetchDirs() {
        _state.update { it.copy(dirsLoading = true, dirsError = false) }
        when (val r = hub.listWorkDirectories()) {
            is HubResult.Ok -> {
                val dirs = sortWorkDirs(r.value) // most recently opened first, so the first row is preselected
                _state.update { s -> s.copy(dirs = dirs, dirsLoading = false, dirId = dirs.firstOrNull { it.id == s.dirId }?.id ?: dirs.firstOrNull()?.id) }
            }
            else -> _state.update { it.copy(dirsLoading = false, dirsError = true) }
        }
    }

    fun onRetryDirs() {
        viewModelScope.launch { fetchDirs() }
    }

    fun onHost(id: String) {
        val s = _state.value
        if (s.uploading || id == s.hostId) return
        val host = s.hosts.firstOrNull { it.id == id } ?: return
        // Upload ids are bound to the host that staged them: after a switch every file goes up again.
        _state.update {
            it.copy(
                hostId = id, dirs = emptyList(), dirId = null, dirsLoading = true, dirsError = false, error = null,
                items = it.items.map { item -> item.copy(uploadId = null) },
            )
        }
        selectHost(host)
    }

    fun onDir(id: String) {
        if (!_state.value.uploading) _state.update { it.copy(dirId = id) }
    }

    fun onText(text: String) {
        if (!_state.value.uploading) _state.update { it.copy(text = text) }
    }

    fun onRemove(id: String) {
        if (_state.value.uploading) return
        _state.value.items.firstOrNull { it.id == id }?.file?.delete()
        _state.update { s -> s.copy(items = s.items.filterNot { it.id == id }) }
    }

    /** Also the Retry after an error: files already uploaded are not sent again, the text is kept. */
    fun onSend() {
        if (!_state.value.canSend) return
        _state.update { it.copy(phase = SharePhase.Uploading, error = null, uploadIndex = 0, sentBytes = 0) }
        sendJob = viewModelScope.launch { send() }
    }

    private fun fail(e: ShareError) = _state.update { it.copy(phase = SharePhase.Error, error = e) }

    private suspend fun send() {
        val s = _state.value
        val host = s.hosts.firstOrNull { it.id == s.hostId } ?: return fail(ShareError(ShareErrorKind.Unpaired))
        val dirId = s.dirId ?: return
        val session = when (val r = hub.openMetaSession(dirId)) { // C25: find-or-create, so retrying is harmless
            is HubResult.Ok -> r.value
            else -> return fail(hubError(r))
        }
        for ((i, item) in s.items.withIndex()) {
            if (item.uploadId != null) continue
            val file = item.file ?: return fail(ShareError(ShareErrorKind.Server))
            _state.update { it.copy(uploadIndex = i, sentBytes = 0) }
            var last = 0L
            val r = uploader.upload(host, file, item.name) { sent ->
                if (sent - last >= PROGRESS_STEP || sent >= item.size) {
                    last = sent
                    _state.update { it.copy(sentBytes = sent) }
                }
            }
            when (r) {
                is ApiResult.Ok -> _state.update { cur -> cur.copy(items = cur.items.map { if (it.id == item.id) it.copy(uploadId = r.value.uploadId) else it }) }
                else -> return fail(apiError(r))
            }
        }
        val ids = _state.value.items.mapNotNull { it.uploadId }
        val text = s.text.trim()
        val sent = if (ids.isEmpty()) hub.sendPrompt(session.id, text, messageId) else hub.sendPromptWithUploads(session.id, text.ifEmpty { null }, messageId, ids)
        when (sent) {
            is HubResult.Ok -> _state.update { it.copy(phase = SharePhase.Done, target = ShareTarget(host.id, dirId, session.id)) }
            else -> {
                // Staged uploads are single-use and expire: after a rejected send they must go up again on Retry.
                if (sent is HubResult.Failed && sent.message.contains("upload_not_found", ignoreCase = true)) {
                    _state.update { cur -> cur.copy(items = cur.items.map { it.copy(uploadId = null) }) }
                }
                fail(hubError(sent))
            }
        }
    }

    /** Cancel: stop an upload in flight; the cache is wiped in [onCleared] when the activity finishes. */
    fun onCancel() {
        sendJob?.cancel()
    }

    internal fun wipe() {
        workDir.deleteRecursively()
    }

    override fun onCleared() = wipe()
}
