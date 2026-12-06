package com.entitysystems.dyson.remote.nav

import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.navigation3.runtime.NavBackStack
import androidx.navigation3.runtime.NavKey
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch

/** The whole back stack after opening a work directory's Meta root (S4 / S11): just that Meta conversation, so back leaves the app. */
internal fun metaRootStack(hostId: String, workDirId: String, metaSessionId: String): List<Route> =
    listOf(Route.Conversation(hostId, workDirId, metaSessionId, isMeta = true))

/** Opening [route]: when it is already on the stack, pop back to it instead of stacking a duplicate (equal keys share entry state). */
internal fun <T> stackAfterOpen(stack: List<T>, route: T): List<T> {
    val i = stack.indexOf(route)
    return if (i >= 0) stack.take(i + 1) else stack + route
}

internal fun NavBackStack<NavKey>.open(route: Route) {
    val next = stackAfterOpen(toList(), route)
    if (next.size > size) add(route) else while (size > next.size) removeAt(lastIndex)
}

internal fun NavBackStack<NavKey>.resetToMetaRoot(hostId: String, workDirId: String, metaSessionId: String) =
    resetTo(*metaRootStack(hostId, workDirId, metaSessionId).toTypedArray())

/** SignalR's answer from a desktop that predates the method (contract api stays 1, so this is the version signal). */
internal fun isMissingHubMethod(r: HubResult<*>): Boolean =
    r is HubResult.Failed && r.message.contains("Method does not exist", ignoreCase = true)

/**
 * Picking a work directory (S4 row or S11 item): OpenMetaSession (C25, find-or-create), then [onOpened]. One open at a time;
 * [openingId] drives the row's progress, [failed] the S0.b row (Retry opens the same directory again). An older desktop without
 * OpenMetaSession calls [onUnsupported] instead (the S5 session list).
 */
internal class MetaOpener(
    private val scope: CoroutineScope,
    private val openMeta: suspend (workDirId: String) -> HubResult<SessionDto>,
    private val onUnsupported: ((WorkDirectoryDto) -> Unit)? = null,
    private val onOpened: (WorkDirectoryDto, SessionDto) -> Unit,
) {
    var openingId by mutableStateOf<String?>(null)
        private set
    var failed by mutableStateOf<WorkDirectoryDto?>(null)
        private set

    fun open(dir: WorkDirectoryDto) {
        if (openingId != null) return
        openingId = dir.id
        failed = null
        scope.launch {
            val r = openMeta(dir.id)
            openingId = null
            when {
                r is HubResult.Ok -> onOpened(dir, r.value)
                onUnsupported != null && isMissingHubMethod(r) -> onUnsupported.invoke(dir)
                else -> failed = dir
            }
        }
    }
}
