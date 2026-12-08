package com.entitysystems.dyson.remote.discovery

import android.text.format.DateUtils
import androidx.compose.foundation.Image
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.MoreVert
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.AssistChip
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.LargeTopAppBar
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.parseUtc
import com.entitysystems.dyson.remote.ui.common.EmptyState
import com.entitysystems.dyson.remote.ui.common.ErrorRow

/** S1: stateless. Sheets (S2, S9) are hosted by the caller so the nav layer controls them. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun HostsScreen(
    state: HostsUiState,
    onPairedClick: (PairedRow) -> Unit,
    onDiscoveredClick: (DiscoveredHost) -> Unit,
    onForget: (String) -> Unit,
    onEnterAddress: () -> Unit,
    onAbout: () -> Unit,
    onRetryDiscovery: () -> Unit,
    modifier: Modifier = Modifier,
    onSettings: () -> Unit = {},
) {
    var forgetting by rememberSaveable { mutableStateOf<String?>(null) }
    var overflow by remember { mutableStateOf(false) }
    val scroll = TopAppBarDefaults.exitUntilCollapsedScrollBehavior()
    Scaffold(
        modifier = modifier.testTag("S1").nestedScroll(scroll.nestedScrollConnection),
        topBar = {
            LargeTopAppBar(
                modifier = Modifier.testTag("S1.a"),
                scrollBehavior = scroll,
                // S1.a logo: decorative DysonHarness mark (F33); the title text carries the meaning.
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        Image(painterResource(R.drawable.dyson_logo), contentDescription = null, modifier = Modifier.size(28.dp).testTag("S1.a.logo"))
                        Text(stringResource(R.string.hosts_title))
                    }
                },
                actions = {
                    IconButton(onClick = onEnterAddress, modifier = Modifier.testTag("S1.a.enter")) {
                        Icon(Icons.Rounded.Add, contentDescription = stringResource(R.string.hosts_enter_address))
                    }
                    Box {
                        IconButton(onClick = { overflow = true }, modifier = Modifier.testTag("S1.a.overflow")) {
                            Icon(Icons.Rounded.MoreVert, contentDescription = null)
                        }
                        DropdownMenu(expanded = overflow, onDismissRequest = { overflow = false }) {
                            DropdownMenuItem(
                                text = { Text(stringResource(R.string.hosts_settings)) },
                                onClick = { overflow = false; onSettings() },
                                modifier = Modifier.testTag("S1.a.settings"),
                            )
                            DropdownMenuItem(
                                text = { Text(stringResource(R.string.hosts_about)) },
                                onClick = { overflow = false; onAbout() },
                                modifier = Modifier.testTag("S1.a.about"),
                            )
                        }
                    }
                },
            )
        },
    ) { padding ->
        val empty = state.paired.isEmpty() && state.onNetwork.isEmpty()
        when {
            empty && state.discoveryFailed -> ErrorRow(stringResource(R.string.hosts_discovery_failed), onRetryDiscovery, Modifier.padding(padding))
            empty -> EmptyState(
                title = stringResource(R.string.hosts_empty_title),
                body = stringResource(R.string.hosts_empty_body),
                modifier = Modifier.padding(padding).testTag("S1.d"),
                actionLabel = stringResource(R.string.hosts_enter_address),
                onAction = onEnterAddress,
            )
            else -> LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(top = padding.calculateTopPadding(), bottom = padding.calculateBottomPadding())) {
                if (state.discoveryFailed) item(key = "failed") { ErrorRow(stringResource(R.string.hosts_discovery_failed), onRetryDiscovery) }
                if (state.paired.isNotEmpty()) {
                    item(key = "h-paired") { SectionHeader(R.string.hosts_paired, scanning = false, Modifier.testTag("S1.b")) }
                    items(state.paired, key = { "p-" + it.host.id }) { row ->
                        PairedRowItem(row, onClick = { onPairedClick(row) }, onForget = { forgetting = row.host.id })
                    }
                }
                if (state.onNetwork.isNotEmpty()) {
                    item(key = "h-net") { SectionHeader(R.string.hosts_on_network, scanning = state.scanning, Modifier.testTag("S1.c")) }
                    items(state.onNetwork, key = { "d-" + it.id }) { host -> DiscoveredRow(host) { onDiscoveredClick(host) } }
                }
            }
        }
    }
    forgetting?.let { id ->
        AlertDialog(
            onDismissRequest = { forgetting = null },
            title = { Text(stringResource(R.string.hosts_forget_confirm_title)) },
            text = { Text(stringResource(R.string.hosts_forget_confirm_body)) },
            confirmButton = {
                TextButton(onClick = { forgetting = null; onForget(id) }, modifier = Modifier.testTag("S1.b.forget_confirm")) {
                    Text(stringResource(R.string.hosts_forget), color = MaterialTheme.colorScheme.error)
                }
            },
            dismissButton = { TextButton(onClick = { forgetting = null }) { Text(stringResource(R.string.common_cancel)) } },
        )
    }
}

@Composable
private fun SectionHeader(titleRes: Int, scanning: Boolean, modifier: Modifier = Modifier) {
    ListItem(
        modifier = modifier,
        headlineContent = { Text(stringResource(titleRes), style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary) },
        trailingContent = if (scanning) {
            { CircularProgressIndicator(Modifier.size(16.dp), strokeWidth = 2.dp) }
        } else null,
    )
}

@Composable
private fun PairedRowItem(row: PairedRow, onClick: () -> Unit, onForget: () -> Unit) {
    var menu by remember { mutableStateOf(false) }
    val lastUsed = parseUtc(row.host.pairedUtc)?.let {
        DateUtils.getRelativeTimeSpanString(it.toEpochMilli(), System.currentTimeMillis(), DateUtils.MINUTE_IN_MILLIS).toString()
    }
    val status = stringResource(if (row.online) R.string.hosts_online else R.string.hosts_offline)
    ListItem(
        modifier = Modifier.clickable(onClick = onClick).testTag("S1.b.row"),
        headlineContent = { Text(row.host.name) },
        supportingContent = { Text(listOfNotNull(status, lastUsed).joinToString(" · ")) },
        trailingContent = {
            Box {
                IconButton(onClick = { menu = true }, modifier = Modifier.testTag("S1.b.overflow")) {
                    Icon(Icons.Rounded.MoreVert, contentDescription = stringResource(R.string.hosts_forget))
                }
                DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                    DropdownMenuItem(
                        text = { Text(stringResource(R.string.hosts_forget)) },
                        onClick = { menu = false; onForget() },
                        modifier = Modifier.testTag("S1.b.forget"),
                    )
                }
            }
        },
    )
}

@Composable
private fun DiscoveredRow(host: DiscoveredHost, onClick: () -> Unit) {
    ListItem(
        modifier = Modifier.clickable(onClick = onClick).testTag("S1.c.row"),
        headlineContent = { Text(host.name) },
        supportingContent = host.ver?.let { { Text(it) } },
        trailingContent = if (!host.compatible) {
            { AssistChip(onClick = onClick, label = { Text(stringResource(R.string.hosts_incompatible)) }) }
        } else null,
    )
}
