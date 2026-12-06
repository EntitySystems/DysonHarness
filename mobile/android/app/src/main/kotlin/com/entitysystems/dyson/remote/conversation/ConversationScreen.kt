package com.entitysystems.dyson.remote.conversation

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.automirrored.rounded.List
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SmallFloatingActionButton
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.movableContentOf
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.remember
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.entitysystems.dyson.remote.ui.common.BannerState
import com.entitysystems.dyson.remote.ui.common.ConnectionBanner
import com.entitysystems.dyson.remote.ui.common.ErrorRow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.launch

private const val OLDER_KEY = "older"
private fun turnKey(t: TurnDto) = "t-" + t.id
private fun pendingKey(id: String) = "p-$id"

/**
 * The lowest open (unanswered, not submitting) question card among the visible feed items, by turn id; null if none.
 * Pure so the primary-action rule can be tested without a layout.
 */
internal fun lowestVisibleOpenQuestion(visibleKeys: List<Any>, turns: List<TurnDto>, submitting: Set<String>): String? {
    val openByKey = turns
        .filter { it.question != null && it.question.isOpen() && it.question.id !in submitting }
        .associate { turnKey(it) to it.question!!.id }
    return visibleKeys.mapNotNull { openByKey[it] }.lastOrNull()
}

/** S6: stateless. S6.a top bar, S6.b banner, S6.c busy strip, S6.d feed, S6.e jump to latest, S6.f composer. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ConversationScreen(
    title: String,
    state: ConversationUiState,
    banner: BannerState,
    connected: Boolean,
    onRetryNow: () -> Unit,
    onRetryLoad: () -> Unit,
    onBack: () -> Unit,
    onDraftChange: (String) -> Unit,
    onSend: () -> Unit,
    onStop: () -> Unit,
    onRetrySend: (String) -> Unit,
    onLoadOlder: () -> Unit,
    onAnswer: (questionId: String, selected: List<String>, customText: String?) -> Unit,
    modifier: Modifier = Modifier,
    /** Non-null only for Meta roots: adds the S6.g toggle and hosts the S10 panel. */
    meta: MetaPanelUi? = null,
) {
    val listState = rememberLazyListState()
    val busy = state.isBusy
    // The first load lands at the newest turn; later growth follows only while the user is at the bottom.
    val openCardId by remember(state.turns, state.submitting) {
        derivedStateOf {
            lowestVisibleOpenQuestion(listState.layoutInfo.visibleItemsInfo.map { it.key }, state.turns, state.submitting)
        }
    }
    val screen: @Composable () -> Unit = { Scaffold(
        modifier = modifier.testTag("S6"),
        topBar = {
            TopAppBar(
                modifier = Modifier.testTag("S6.a"),
                title = {
                    Column {
                        Text(title, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        val status = stringResource(if (busy) R.string.conv_status_busy else R.string.conv_status_idle)
                        val queued = if (state.queuedCount > 0) " · " + stringResource(R.string.conv_queued, state.queuedCount) else ""
                        Text(status + queued, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Rounded.ArrowBack, contentDescription = stringResource(R.string.common_back))
                    }
                },
                actions = {
                    if (meta != null) {
                        val state = stringResource(if (meta.state.panelOpen) R.string.meta_panel_state_open else R.string.meta_panel_state_closed)
                        IconButton(
                            onClick = meta.actions.onToggle,
                            modifier = Modifier.testTag("S6.g").semantics { stateDescription = state },
                        ) {
                            Icon(Icons.AutoMirrored.Rounded.List, contentDescription = stringResource(R.string.meta_panel_open))
                        }
                    }
                },
            )
        },
    ) { padding ->
        Column(Modifier.padding(padding).fillMaxSize()) {
            ConnectionBanner(banner, onRetryNow)
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth().testTag("S6.c"))
            Box(Modifier.weight(1f).fillMaxWidth()) {
                when {
                    state.loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
                    state.error && state.turns.isEmpty() -> ErrorRow(stringResource(R.string.common_server_error), onRetryLoad)
                    // Held turns stay visible on a resync/subscribe error; the S0.b row sits above them.
                    else -> Column(Modifier.fillMaxSize()) {
                        if (state.error) ErrorRow(stringResource(R.string.common_server_error), onRetryLoad)
                        Box(Modifier.weight(1f)) { Feed(state, listState, openCardId, onLoadOlder, onRetrySend, onAnswer) }
                    }
                }
            }
            Composer(
                text = state.draft,
                onTextChange = onDraftChange,
                busy = busy,
                sendEnabled = connected && !state.loading,
                sendTonal = openCardId != null,
                showSendError = state.sendError,
                onSend = onSend,
                onStop = onStop,
                fieldEnabled = !state.loading,
            )
        }
    } }
    // Movable: the S6 subtree keeps its state (composer cursor, scroll) when meta flips null -> non-null or the host switches layout.
    val currentScreen by rememberUpdatedState(screen)
    val movableScreen = remember { movableContentOf { currentScreen() } }
    if (meta == null) movableScreen() else MetaPanelHost(meta, movableScreen)
}

@Composable
private fun Feed(
    state: ConversationUiState,
    listState: LazyListState,
    openCardId: String?,
    onLoadOlder: () -> Unit,
    onRetrySend: (String) -> Unit,
    onAnswer: (String, List<String>, String?) -> Unit,
) {
    val scope = rememberCoroutineScope()
    val atBottom by remember { derivedStateOf { !listState.canScrollForward } }
    val newestCompleted = state.turns.lastOrNull { it.completedUtc != null }?.id
    val lastId = state.turns.lastOrNull()?.id

    // Land on the newest turn once, then follow new items only while already at the bottom.
    var landed by remember { mutableStateOf(false) }
    // Reduced motion (F22): animator duration scale 0 means jump instead of animating the scroll.
    val context = LocalContext.current
    val reduceMotion = remember(context) {
        android.provider.Settings.Global.getFloat(context.contentResolver, android.provider.Settings.Global.ANIMATOR_DURATION_SCALE, 1f) == 0f
    }
    suspend fun scrollTo(index: Int) = if (reduceMotion) listState.scrollToItem(index) else listState.animateScrollToItem(index)
    val count = state.turns.size + state.pending.size
    LaunchedEffect(count, lastId) {
        val last = listState.layoutInfo.totalItemsCount - 1
        if (last < 0) return@LaunchedEffect
        if (!landed) {
            listState.scrollToItem(last)
            landed = true
        } else if (atBottom) {
            scrollTo(last)
        }
    }
    // Reaching the top loads older history.
    LaunchedEffect(listState, state.hasMore) {
        snapshotFlow { listState.firstVisibleItemIndex == 0 && listState.canScrollBackward.not() }
            .distinctUntilChanged()
            .filter { it && state.hasMore }
            .collect { onLoadOlder() }
    }

    Box(Modifier.fillMaxSize()) {
        if (state.turns.isEmpty() && state.pending.isEmpty()) {
            Text(
                stringResource(R.string.conv_empty),
                Modifier.align(Alignment.Center).padding(32.dp).testTag("S6.d"),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        } else {
            LazyColumn(Modifier.fillMaxSize().testTag("S6.d"), state = listState) {
                if (state.hasMore) {
                    item(key = OLDER_KEY) {
                        Box(Modifier.fillMaxWidth().clickable(onClick = onLoadOlder).padding(12.dp).testTag("S6.d1"), contentAlignment = Alignment.Center) {
                            if (state.loadingOlder) CircularProgressIndicator(Modifier.padding(4.dp)) else Text(stringResource(R.string.conv_load_older), color = MaterialTheme.colorScheme.primary)
                        }
                    }
                }
                items(state.turns, key = { turnKey(it) }) { turn ->
                    Column {
                        turn.instruction?.takeIf { it.isNotBlank() }?.let { UserBubble(it, Modifier.testTag("S6.d2")) }
                        turn.assistantText?.takeIf { it.isNotBlank() }?.let {
                            AgentMessage(turn, it, announce = turn.id == newestCompleted && turn.id == lastId, modifier = Modifier.testTag("S6.d3"))
                        }
                        turn.question?.let { q ->
                            Box(Modifier.testTag("S6.d4")) {
                                QuestionCard(
                                    question = q,
                                    submitting = q.id in state.submitting,
                                    hasError = q.id in state.questionErrors,
                                    primary = q.id == openCardId,
                                    onSubmit = { selected, custom -> onAnswer(q.id, selected, custom) },
                                )
                            }
                        }
                    }
                }
                items(state.pending, key = { pendingKey(it.clientMessageId) }) { p ->
                    if (p.failed) FailedBubble(p.text, onRetry = { onRetrySend(p.clientMessageId) })
                    else PendingBubble(p.text, p.queued)
                }
            }
        }
        if (!atBottom && (state.turns.isNotEmpty() || state.pending.isNotEmpty())) {
            SmallFloatingActionButton(
                onClick = { scope.launch { scrollTo(listState.layoutInfo.totalItemsCount - 1) } },
                modifier = Modifier.align(Alignment.BottomEnd).padding(16.dp).testTag("S6.e"),
            ) {
                Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = stringResource(R.string.conv_new_messages))
            }
        }
    }
}
