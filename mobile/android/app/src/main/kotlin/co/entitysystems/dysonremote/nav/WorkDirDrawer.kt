package co.entitysystems.dysonremote.nav

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.systemGestureExclusion
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ExitToApp
import androidx.compose.material.icons.automirrored.rounded.List
import androidx.compose.material.icons.outlined.Settings
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DrawerValue
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalDrawerSheet
import androidx.compose.material3.ModalNavigationDrawer
import androidx.compose.material3.NavigationDrawerItem
import androidx.compose.material3.Text
import androidx.compose.material3.rememberDrawerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.conversation.rememberReduceMotion
import co.entitysystems.dysonremote.protocol.WorkDirectoryDto
import co.entitysystems.dysonremote.ui.common.ErrorRow
import kotlin.math.abs
import kotlinx.coroutines.flow.drop

/**
 * S11 host: a start-side modal drawer around the Meta root. [open] is hoisted (the S6.a menu button sets it); a scrim tap or swipe
 * closes the drawer itself and reports it through [onClose]. Reduced motion snaps instead of sliding.
 * With [onOpen] set, a drag from the start edge strip (see [edgeDragToOpen]) asks the host to open it, like the menu button; pass
 * null while another overlay (the Meta panel) is open, so the edge never opens the drawer underneath it.
 */
@Composable
internal fun WorkDirDrawerHost(
    open: Boolean,
    onClose: () -> Unit,
    drawerContent: @Composable () -> Unit,
    onOpen: (() -> Unit)? = null,
    content: @Composable () -> Unit,
) {
    val drawerState = rememberDrawerState(DrawerValue.Closed)
    val reduceMotion = rememberReduceMotion()
    LaunchedEffect(open, reduceMotion) {
        val target = if (open) DrawerValue.Open else DrawerValue.Closed
        if (reduceMotion) drawerState.snapTo(target) else if (open) drawerState.open() else drawerState.close()
    }
    LaunchedEffect(drawerState) {
        snapshotFlow { drawerState.currentValue }.drop(1).collect { if (it == DrawerValue.Closed) onClose() }
    }
    BackHandler(enabled = open, onBack = onClose)
    ModalNavigationDrawer(
        drawerState = drawerState,
        gesturesEnabled = drawerState.isOpen, // closing drags only; opening is the button or the narrow DrawerEdgeZone, so A2UI carousels/tables keep their horizontal drags
        drawerContent = {
            // The slot keeps a minimum width while empty: the drawer derives its Open/Closed anchors from the measured slot width, and a
            // sheet that vanishes on close measures 0 wide, collapses both anchors to one offset and snaps the state back to Open.
            Box(Modifier.widthIn(min = 240.dp)) { // ponytail: ~ the M3 ModalDrawerSheet minimum; a wider sheet only shifts the closed offset by a few dp
                // Not composed while closed, so a closed drawer has no nodes for TalkBack or tests.
                if (drawerState.currentValue == DrawerValue.Open || drawerState.targetValue == DrawerValue.Open) drawerContent()
            }
        },
        content = {
            val edge = onOpen != null && !open && drawerState.targetValue == DrawerValue.Closed
            Box(if (onOpen != null) Modifier.edgeDragToOpen(edge, onOpen) else Modifier) {
                content()
                // Exclusion only: no pointer input here, so taps and scrolls under the strip still reach the chat.
                if (edge) Box(Modifier.align(Alignment.CenterStart).width(EdgeZoneWidth).height(EdgeZoneHeight).systemGestureExclusion().testTag("S6.a.edge"))
            }
        },
    )
}

private val EdgeZoneWidth = 32.dp
// ponytail: Android honours at most 200dp of gesture exclusion per edge, so only this band of the left edge loses the back swipe; the rest (and the right edge) still goes back.
private val EdgeZoneHeight = 200.dp
private val EdgeOpenThreshold = 24.dp

/**
 * Watches touches on the Initial pass (before the chat sees them) without consuming them. A press that starts inside the start-edge
 * strip ([EdgeZoneWidth] x [EdgeZoneHeight], vertically centred) and then moves toward the end past [EdgeOpenThreshold], more
 * sideways than vertical, is consumed and calls [onOpen] once (the drawer then animates open on its own; it does not track the finger).
 * Every other gesture, including a vertical scroll or a tap that starts in the strip and any drag outside it (A2UI carousels,
 * tables), passes through untouched.
 */
@Composable
private fun Modifier.edgeDragToOpen(enabled: Boolean, onOpen: () -> Unit): Modifier {
    val currentEnabled by rememberUpdatedState(enabled)
    val currentOnOpen by rememberUpdatedState(onOpen)
    val rtl = LocalLayoutDirection.current == LayoutDirection.Rtl
    return pointerInput(rtl) {
        awaitEachGesture {
            val down = awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
            val fromEdge = if (rtl) size.width - down.position.x else down.position.x
            val bandTop = (size.height - EdgeZoneHeight.toPx()) / 2
            if (!currentEnabled || fromEdge > EdgeZoneWidth.toPx() || down.position.y < bandTop || down.position.y > bandTop + EdgeZoneHeight.toPx()) return@awaitEachGesture
            val threshold = EdgeOpenThreshold.toPx()
            while (true) {
                val change = awaitPointerEvent(PointerEventPass.Initial).changes.firstOrNull { it.id == down.id } ?: break
                if (!change.pressed) break
                val dx = (change.position.x - down.position.x).let { if (rtl) -it else it }
                val dy = abs(change.position.y - down.position.y)
                if (dy > threshold && dy > abs(dx)) break // a vertical scroll: the chat keeps it
                if (dx >= threshold && dx > dy) {
                    change.consume()
                    currentOnOpen()
                    break
                }
            }
        }
    }
}

/**
 * S11: stateless drawer sheet. S11.a header (host name, top-right S11.a.settings cog that opens the S12 sheet), S11.b work directory
 * rows (current one selected and checked), S11.c All sessions, S11.d Switch desktop. [openFailed] shows S0.b above the list (Retry picks it again).
 */
@Composable
internal fun WorkDirDrawerSheet(
    hostName: String,
    dirs: List<WorkDirectoryDto>,
    currentWorkDirId: String,
    openingId: String?,
    openFailed: WorkDirectoryDto?,
    onPick: (WorkDirectoryDto) -> Unit,
    onAllSessions: () -> Unit,
    onHosts: () -> Unit,
    onSettings: () -> Unit,
    modifier: Modifier = Modifier,
) {
    ModalDrawerSheet(modifier = modifier.testTag("S11")) {
        // The cog's 48 dp target is centred on the host name's line: the text block starts 10 dp lower than the button.
        Row(Modifier.fillMaxWidth().padding(start = 28.dp, end = 12.dp, top = 6.dp, bottom = 16.dp).testTag("S11.a")) {
            Column(Modifier.weight(1f).padding(top = 10.dp)) {
                Text(
                    hostName,
                    style = MaterialTheme.typography.titleLarge,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.semantics { heading() },
                )
                Text(stringResource(R.string.workdirs_title), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            IconButton(onClick = onSettings, modifier = Modifier.testTag("S11.a.settings")) {
                Icon(Icons.Outlined.Settings, contentDescription = stringResource(R.string.settings_title))
            }
        }
        if (openFailed != null) ErrorRow(stringResource(R.string.common_server_error), { onPick(openFailed) })
        LazyColumn(Modifier.weight(1f, fill = false).testTag("S11.b")) {
            items(dirs, key = { it.id }) { dir ->
                val current = dir.id == currentWorkDirId
                NavigationDrawerItem(
                    label = { Text(dir.name, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                    selected = current,
                    onClick = { if (openingId == null) onPick(dir) },
                    // Selection is never color alone: the current directory also carries a check.
                    badge = when {
                        openingId == dir.id -> ({ CircularProgressIndicator(Modifier.size(20.dp).testTag("S11.b.opening"), strokeWidth = 2.dp) })
                        current -> ({ Icon(Icons.Rounded.Check, contentDescription = stringResource(R.string.drawer_current), modifier = Modifier.testTag("S11.b.current")) })
                        else -> null
                    },
                    modifier = Modifier.padding(horizontal = 12.dp).testTag("S11.b.row"),
                )
            }
        }
        HorizontalDivider(Modifier.padding(vertical = 8.dp))
        NavigationDrawerItem(
            label = { Text(stringResource(R.string.drawer_all_sessions)) },
            icon = { Icon(Icons.AutoMirrored.Rounded.List, contentDescription = null) },
            selected = false,
            onClick = onAllSessions,
            modifier = Modifier.padding(horizontal = 12.dp).testTag("S11.c"),
        )
        NavigationDrawerItem(
            label = { Text(stringResource(R.string.workdirs_switch_host)) },
            icon = { Icon(Icons.AutoMirrored.Rounded.ExitToApp, contentDescription = null) },
            selected = false,
            onClick = onHosts,
            modifier = Modifier.padding(horizontal = 12.dp, vertical = 0.dp).testTag("S11.d"),
        )
    }
}
