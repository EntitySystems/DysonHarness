package com.entitysystems.dyson.remote.nav

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ExitToApp
import androidx.compose.material.icons.automirrored.rounded.List
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DrawerValue
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalDrawerSheet
import androidx.compose.material3.ModalNavigationDrawer
import androidx.compose.material3.NavigationDrawerItem
import androidx.compose.material3.Text
import androidx.compose.material3.rememberDrawerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.conversation.rememberReduceMotion
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.ui.common.ErrorRow
import kotlinx.coroutines.flow.drop

/**
 * S11 host: a start-side modal drawer around the Meta root. [open] is hoisted (the S6.a menu button sets it); a scrim tap or swipe
 * closes the drawer itself and reports it through [onClose]. Reduced motion snaps instead of sliding.
 */
@Composable
internal fun WorkDirDrawerHost(
    open: Boolean,
    onClose: () -> Unit,
    drawerContent: @Composable () -> Unit,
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
        gesturesEnabled = drawerState.isOpen, // the menu button opens it; an edge swipe must not fight the system back gesture
        drawerContent = {
            // The slot keeps a minimum width while empty: the drawer derives its Open/Closed anchors from the measured slot width, and a
            // sheet that vanishes on close measures 0 wide, collapses both anchors to one offset and snaps the state back to Open.
            Box(Modifier.widthIn(min = 240.dp)) { // ponytail: ~ the M3 ModalDrawerSheet minimum; a wider sheet only shifts the closed offset by a few dp
                // Not composed while closed, so a closed drawer has no nodes for TalkBack or tests.
                if (drawerState.currentValue == DrawerValue.Open || drawerState.targetValue == DrawerValue.Open) drawerContent()
            }
        },
        content = content,
    )
}

/**
 * S11: stateless drawer sheet. S11.a header (host name), S11.b work directory rows (current one selected and checked),
 * S11.c All sessions, S11.d Switch desktop. [openFailed] shows S0.b above the list (Retry picks it again).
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
    modifier: Modifier = Modifier,
) {
    ModalDrawerSheet(modifier = modifier.testTag("S11")) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 28.dp, vertical = 16.dp).testTag("S11.a")) {
            Text(
                hostName,
                style = MaterialTheme.typography.titleLarge,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                modifier = Modifier.semantics { heading() },
            )
            Text(stringResource(R.string.workdirs_title), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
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
