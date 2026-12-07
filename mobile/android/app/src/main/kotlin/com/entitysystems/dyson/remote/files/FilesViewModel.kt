package com.entitysystems.dyson.remote.files

import android.graphics.Bitmap
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.protocol.ScratchFileDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryListingDto
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/** The read-only hub calls the file viewer (S13) needs. [RemoteHub] is final, so tests implement this; [asFilesHub] adapts the real one. */
interface FilesHub {
    suspend fun getWorkFile(workDirectoryId: String, relativePath: String): HubResult<WorkFileDto>
    suspend fun listWorkDirectoryEntries(workDirectoryId: String, relativePath: String): HubResult<WorkDirectoryListingDto>
    suspend fun getScratchFile(workDirectoryId: String, scratchId: Long): HubResult<ScratchFileDto>
}

fun RemoteHub.asFilesHub(): FilesHub {
    val hub = this
    return object : FilesHub {
        override suspend fun getWorkFile(workDirectoryId: String, relativePath: String) = hub.getWorkFile(workDirectoryId, relativePath)
        override suspend fun listWorkDirectoryEntries(workDirectoryId: String, relativePath: String) =
            hub.listWorkDirectoryEntries(workDirectoryId, relativePath)
        override suspend fun getScratchFile(workDirectoryId: String, scratchId: Long) = hub.getScratchFile(workDirectoryId, scratchId)
    }
}

/** Why a load failed: [Kind.Unavailable] = an old desktop without the method; [Kind.Offline] = not connected; [Kind.Server] = the server's text in [detail]. */
data class FilesError(val kind: Kind, val detail: String = "") {
    enum class Kind { Unavailable, Offline, Server }
}

sealed interface FilesLoad<out T> {
    data object Loading : FilesLoad<Nothing>
    data class Failed(val error: FilesError) : FilesLoad<Nothing>
    data class Ready<T>(val value: T) : FilesLoad<T>
}

/** S13: the open file viewer. [path] is work-relative. */
data class FileViewerState(val path: String, val file: FilesLoad<WorkFileDto> = FilesLoad.Loading)

/** S13.dir: the open directory sheet; [path] is the directory being shown or loaded ("" = work root). */
data class DirectoryState(val path: String, val listing: FilesLoad<WorkDirectoryListingDto> = FilesLoad.Loading)

/** S13.scratch. */
data class ScratchState(val id: Long, val scratch: FilesLoad<ScratchFileDto> = FilesLoad.Loading)

data class FilesUiState(
    val file: FileViewerState? = null,
    val directory: DirectoryState? = null,
    val scratch: ScratchState? = null,
)

/**
 * S13 file viewer, directory sheet and scratch sheet state for one work directory. UI-only state in a [StateFlow]; no bus topic
 * (these are hub invocations, not pushes). The feed calls [open] with a [FuncRoute]; [FilesHost] renders whatever is open.
 * A file opened from a directory row opens over the directory sheet, which stays underneath.
 */
class FilesViewModel(
    private val hub: FilesHub,
    private val workDirId: String,
    val hostId: String,
    private val images: WorkImageCache,
) : ViewModel() {
    private val _state = MutableStateFlow(FilesUiState())
    val state: StateFlow<FilesUiState> = _state.asStateFlow()

    /** Paused media position (ms) per file path, so reopening the player resumes there (plan 464 §5.1). Main thread only. */
    val mediaPositionMs: MutableMap<String, Int> = mutableMapOf()

    private var fileJob: Job? = null
    private var dirJob: Job? = null
    private var scratchJob: Job? = null

    /** OpenFile, OpenFolder and OpenScratch; the plan sheet and the browser are the caller's business. */
    fun open(route: FuncRoute) {
        when (route) {
            is FuncRoute.OpenFile -> openFile(route.path)
            is FuncRoute.OpenFolder -> openDirectory(route.path)
            is FuncRoute.OpenScratch -> openScratch(route.id)
            is FuncRoute.OpenPlan, is FuncRoute.OpenUrl -> Unit
        }
    }

    // ---- file ----

    fun openFile(path: String) {
        _state.update { it.copy(file = FileViewerState(path)) }
        loadFile(path)
    }

    private fun loadFile(path: String) {
        fileJob?.cancel()
        fileJob = viewModelScope.launch {
            val r = hub.getWorkFile(workDirId, path)
            _state.update { s ->
                val v = s.file
                if (v == null || v.path != path) s else s.copy(file = v.copy(file = r.toLoad()))
            }
        }
    }

    fun retryFile() {
        val path = _state.value.file?.path ?: return
        _state.update { it.copy(file = FileViewerState(path)) }
        loadFile(path)
    }

    fun closeFile() {
        fileJob?.cancel()
        _state.update { it.copy(file = null) }
    }

    /**
     * Calls GetWorkFile once more for a fresh media token (the media endpoint answered 404: expired, or the desktop restarted).
     * Returns the new metadata, or null when that call failed; the open viewer is updated with it.
     */
    suspend fun refreshToken(path: String): WorkFileDto? {
        val r = hub.getWorkFile(workDirId, path)
        if (r !is HubResult.Ok) return null
        _state.update { s ->
            val v = s.file
            if (v == null || v.path != path) s else s.copy(file = v.copy(file = FilesLoad.Ready(r.value)))
        }
        return r.value
    }

    /** The picture for an `image` file: phone cache first, then the PC; one token refresh and retry on a 404. Null = failed. */
    suspend fun loadImage(file: WorkFileDto): Bitmap? {
        val token = file.mediaToken ?: return null
        val etag = file.etag ?: return null
        var result = images.load(workDirId, file.relativePath, etag, token)
        if (result is WorkImage.Expired) {
            val fresh = refreshToken(file.relativePath) ?: return null
            val freshToken = fresh.mediaToken ?: return null
            result = images.load(workDirId, file.relativePath, fresh.etag ?: etag, freshToken)
        }
        return (result as? WorkImage.Loaded)?.bitmap
    }

    // ---- directory ----

    fun openDirectory(path: String) {
        _state.update { it.copy(directory = DirectoryState(path)) }
        loadDirectory(path)
    }

    /** A folder row or breadcrumb segment inside the open sheet. */
    fun navigate(dir: String) = openDirectory(dir)

    private fun loadDirectory(path: String) {
        dirJob?.cancel()
        dirJob = viewModelScope.launch {
            val r = hub.listWorkDirectoryEntries(workDirId, path)
            _state.update { s ->
                val d = s.directory
                if (d == null || d.path != path) s else s.copy(directory = d.copy(listing = r.toLoad()))
            }
        }
    }

    fun retryDirectory() {
        val path = _state.value.directory?.path ?: return
        openDirectory(path)
    }

    fun closeDirectory() {
        dirJob?.cancel()
        _state.update { it.copy(directory = null) }
    }

    // ---- scratch ----

    fun openScratch(id: Long) {
        _state.update { it.copy(scratch = ScratchState(id)) }
        scratchJob?.cancel()
        scratchJob = viewModelScope.launch {
            val r = hub.getScratchFile(workDirId, id)
            _state.update { s ->
                val c = s.scratch
                if (c == null || c.id != id) s else s.copy(scratch = c.copy(scratch = r.toLoad()))
            }
        }
    }

    fun retryScratch() {
        val id = _state.value.scratch?.id ?: return
        openScratch(id)
    }

    fun closeScratch() {
        scratchJob?.cancel()
        _state.update { it.copy(scratch = null) }
    }
}

private fun <T> HubResult<T>.toLoad(): FilesLoad<T> = when (this) {
    is HubResult.Ok -> FilesLoad.Ready(value)
    is HubResult.Failed ->
        if (message.contains("Method does not exist", ignoreCase = true)) FilesLoad.Failed(FilesError(FilesError.Kind.Unavailable))
        else FilesLoad.Failed(FilesError(FilesError.Kind.Server, hubErrorDetail(message)))
    HubResult.NotConnected -> FilesLoad.Failed(FilesError(FilesError.Kind.Offline))
}

/** "Failed to invoke 'GetWorkFile' ... HubException: file_not_found" becomes "file_not_found". */
internal fun hubErrorDetail(message: String): String = message.substringAfterLast("HubException:", message).trim().trimEnd('.')
