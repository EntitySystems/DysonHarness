package com.entitysystems.dyson.remote.sessions

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SuggestionChip
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.pulltorefresh.PullToRefreshBox
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.ui.common.BannerState
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.ConnectionBanner
import com.entitysystems.dyson.remote.ui.common.EmptyState
import com.entitysystems.dyson.remote.ui.common.ErrorRow
import com.entitysystems.dyson.remote.ui.theme.LocalDysonColors
import com.entitysystems.dyson.remote.workdirs.relativeTimeText

/** S5: stateless. S5.a top bar, S5.b banner, S5.c Meta Agent section, S5.d Other sessions. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SessionsScreen(
    workDirName: String,
    state: SessionsUiState,
    banner: BannerState,
    onRetryNow: () -> Unit,
    onRefresh: () -> Unit,
    onOpen: (SessionDto) -> Unit,
    onBack: () -> Unit,
    modifier: Modifier = Modifier,
) {
    Scaffold(
        modifier = modifier.testTag("S5"),
        topBar = {
            TopAppBar(
                modifier = Modifier.testTag("S5.a"),
                title = { Text(workDirName, maxLines = 1, overflow = TextOverflow.Ellipsis) },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Rounded.ArrowBack, contentDescription = stringResource(R.string.common_back))
                    }
                },
            )
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize()) {
            ConnectionBanner(banner, onRetryNow)
            when {
                state.loading && !state.error -> CenteredLoading()
                state.error && state.isEmpty -> ErrorRow(stringResource(R.string.common_server_error), onRefresh)
                state.isEmpty -> EmptyState(
                    title = stringResource(R.string.sessions_empty_title),
                    body = stringResource(R.string.sessions_empty_body),
                )
                else -> PullToRefreshBox(isRefreshing = state.refreshing, onRefresh = onRefresh, modifier = Modifier.fillMaxSize()) {
                    LazyColumn(Modifier.fillMaxSize()) {
                        if (state.meta.isNotEmpty()) {
                            item(key = "h-meta") { Header(R.string.sessions_meta, Modifier.testTag("S5.c")) }
                            items(state.meta, key = { it.id }) { SessionRow(it, onOpen) }
                        }
                        if (state.other.isNotEmpty()) {
                            item(key = "h-other") { Header(R.string.sessions_other, Modifier.testTag("S5.d")) }
                            items(state.other, key = { it.id }) { SessionRow(it, onOpen) }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun Header(titleRes: Int, modifier: Modifier) {
    ListItem(
        modifier = modifier,
        headlineContent = { Text(stringResource(titleRes), style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary) },
    )
}

@Composable
private fun SessionRow(session: SessionDto, onOpen: (SessionDto) -> Unit) {
    val busy = session.isBusy
    val statusText = stringResource(if (busy) R.string.sessions_busy else R.string.sessions_idle)
    val dot = if (busy) LocalDysonColors.current.success else MaterialTheme.colorScheme.outline
    ListItem(
        modifier = Modifier.clickable { onOpen(session) }.testTag("S5.row"),
        leadingContent = {
            Box(Modifier.size(12.dp).semantics { stateDescription = statusText }.background(dot, CircleShape))
        },
        headlineContent = { Text(session.title?.takeIf { it.isNotBlank() } ?: session.agentMode, maxLines = 1, overflow = TextOverflow.Ellipsis) },
        supportingContent = { Text(listOfNotNull(session.agentMode, relativeTimeText(session.lastActivityUtc)).joinToString(" · ")) },
        trailingContent = if (session.queuedCount > 0) {
            { SuggestionChip(onClick = { onOpen(session) }, label = { Text(stringResource(R.string.sessions_queued, session.queuedCount)) }) }
        } else null,
    )
}
