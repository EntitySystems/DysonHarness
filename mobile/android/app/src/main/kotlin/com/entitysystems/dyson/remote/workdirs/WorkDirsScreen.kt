package com.entitysystems.dyson.remote.workdirs

import android.text.format.DateUtils
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.Card
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.TextButton
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ExitToApp
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.unit.dp
import androidx.compose.ui.text.style.TextOverflow
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.protocol.parseUtc
import com.entitysystems.dyson.remote.ui.common.BannerState
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.ConnectionBanner
import com.entitysystems.dyson.remote.ui.common.EmptyState
import com.entitysystems.dyson.remote.ui.common.ErrorRow

/** "5 minutes ago" for a server timestamp, or null when absent or malformed. */
internal fun relativeTimeText(utc: String?): String? = parseUtc(utc)?.let {
    DateUtils.getRelativeTimeSpanString(it.toEpochMilli(), System.currentTimeMillis(), DateUtils.MINUTE_IN_MILLIS).toString()
}

/** S4.d: inline card shown when the system says a rationale applies; no snackbar (LAYOUT rule). */
@Composable
private fun NotifRationaleCard(prompt: NotifPrompt) {
    Card(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp).testTag("S4.d")) {
        Column(Modifier.padding(16.dp)) {
            Text(stringResource(R.string.notif_rationale), style = MaterialTheme.typography.bodyLarge)
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                TextButton(onClick = prompt.onNotNow, modifier = Modifier.testTag("S4.d.notnow")) { Text(stringResource(R.string.notif_not_now)) }
                TextButton(onClick = prompt.onAllow, modifier = Modifier.testTag("S4.d.allow")) { Text(stringResource(R.string.notif_allow)) }
            }
        }
    }
}

/**
 * S4: stateless. S4.a top bar, S4.b banner, S4.c list. A tap opens the work directory's Meta root (C25): [openingId] is the row
 * in flight (progress, taps ignored), [openFailed] the directory whose open failed (S0.b above the list, Retry opens it again).
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun WorkDirsScreen(
    hostName: String,
    state: WorkDirsUiState,
    banner: BannerState,
    onRetryNow: () -> Unit,
    onRefresh: () -> Unit,
    onOpen: (WorkDirectoryDto) -> Unit,
    onSwitchHost: () -> Unit,
    modifier: Modifier = Modifier,
    openingId: String? = null,
    openFailed: WorkDirectoryDto? = null,
    notifPrompt: NotifPrompt? = null,
) {
    Scaffold(
        modifier = modifier.testTag("S4"),
        topBar = {
            TopAppBar(
                modifier = Modifier.testTag("S4.a"),
                title = {
                    Column {
                        Text(hostName, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(
                            stringResource(R.string.workdirs_title),
                            style = androidx.compose.material3.MaterialTheme.typography.bodySmall,
                            color = androidx.compose.material3.MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                },
                actions = {
                    IconButton(onClick = onSwitchHost, modifier = Modifier.testTag("S4.a.switch")) {
                        Icon(Icons.AutoMirrored.Rounded.ExitToApp, contentDescription = stringResource(R.string.workdirs_switch_host))
                    }
                },
            )
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize()) {
            ConnectionBanner(banner, onRetryNow)
            if (notifPrompt?.showCard == true) NotifRationaleCard(notifPrompt)
            if (openFailed != null) ErrorRow(stringResource(R.string.common_server_error), { onOpen(openFailed) })
            when {
                state.loading && !state.error -> CenteredLoading()
                state.error && state.items.isEmpty() -> ErrorRow(stringResource(R.string.common_server_error), onRefresh)
                state.items.isEmpty() -> EmptyState(
                    title = stringResource(R.string.workdirs_empty_title),
                    body = stringResource(R.string.workdirs_empty_body),
                )
                else -> PullToRefreshBox(isRefreshing = state.refreshing, onRefresh = onRefresh, modifier = Modifier.fillMaxSize()) {
                    LazyColumn(Modifier.fillMaxSize().testTag("S4.c")) {
                        items(state.items, key = { it.id }) { dir ->
                            val opening = openingId == dir.id
                            val loading = stringResource(R.string.common_loading)
                            ListItem(
                                modifier = Modifier.clickable(enabled = openingId == null) { onOpen(dir) }
                                    .semantics { if (opening) stateDescription = loading }
                                    .testTag("S4.c.row"),
                                headlineContent = { Text(dir.name, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                                supportingContent = { Text(dir.path, maxLines = 1, overflow = TextOverflow.MiddleEllipsis) },
                                trailingContent = if (opening) {
                                    { CircularProgressIndicator(Modifier.size(20.dp).testTag("S4.c.opening"), strokeWidth = 2.dp) }
                                } else relativeTimeText(dir.lastOpenedUtc)?.let { { Text(it) } },
                            )
                        }
                    }
                }
            }
        }
    }
}
