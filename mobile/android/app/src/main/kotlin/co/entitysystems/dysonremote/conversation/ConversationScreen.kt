package co.entitysystems.dysonremote.conversation

import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.scrollBy
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListState
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.text.contextmenu.builder.item
import androidx.compose.foundation.text.contextmenu.modifier.appendTextContextMenuComponents
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.text.selection.rememberSelectionState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.automirrored.rounded.List
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.Menu
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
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
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.CustomAccessibilityAction
import androidx.compose.ui.semantics.customActions
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.a2ui.A2uiContext
import co.entitysystems.dysonremote.a2ui.A2uiSurface
import co.entitysystems.dysonremote.files.FuncRoute
import co.entitysystems.dysonremote.protocol.ActionDto
import co.entitysystems.dysonremote.protocol.ToolCallDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.ui.common.BannerState
import co.entitysystems.dysonremote.ui.common.ConnectionBanner
import co.entitysystems.dysonremote.ui.common.ErrorRow
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import co.entitysystems.dysonremote.files.FuncRouter

/** "Near the bottom": the last item's end is within this distance of the viewport end. */
internal const val NEAR_BOTTOM_DP = 48
private const val SCROLL_TO_END_PX = 1_000_000f
/** Frames the end must hold (nothing left to scroll) before a jump to the end is done; bounded by [SCROLL_SETTLE_MAX_FRAMES]. */
private const val SCROLL_SETTLE_FRAMES = 3
private const val SCROLL_SETTLE_MAX_FRAMES = 40
private const val OLDER_KEY = "older"
private fun turnKey(t: TurnDto) = "t-" + t.id
private fun pendingKey(id: String) = "p-$id"
private fun chipKey(c: AgentChip) = "agent:" + c.id
private fun tailKey(t: TurnDto) = "a-" + t.id
private fun actionsKey(t: TurnDto) = "x-" + t.id
private fun surfaceKey(t: TurnDto) = "k-" + t.id

/** A2UI: what the feed knows about the question a surface is bound to (C34 `questionId`). */
internal data class A2uiBinding(val questionBound: Boolean, val answered: Boolean)

/**
 * Bound = the surface names a question. Answered = that question is in [turns] with an answer. A question not in [turns] (an embedded
 * turn omits it) counts as open; the server rejects a stale action (`already answered`) and the VM then refetches.
 */
internal fun a2uiBinding(surface: JsonObject, turns: List<TurnDto>): A2uiBinding {
    val id = (surface["questionId"] as? JsonPrimitive)?.contentOrNull ?: return A2uiBinding(questionBound = false, answered = false)
    val answered = turns.any { it.question?.id == id && !it.question.isOpen() }
    return A2uiBinding(questionBound = true, answered = answered)
}

/** A2UI: a built-in func key from a surface goes through [FuncRouter]; an unrunnable func (or no route handler) is dropped. */
internal fun a2uiFuncHandler(onAction: ((FuncRoute) -> Unit)?): (String) -> Unit =
    { func -> FuncRouter.route(func)?.let { onAction?.invoke(it) } }

/** Chips by the turn they render after, and those whose anchor is null or not in [turns] (rendered before the pending bubbles). */
internal fun splitChips(turns: List<TurnDto>, chips: List<AgentChip>): Pair<Map<String, List<AgentChip>>, List<AgentChip>> {
    val ids = turns.mapTo(HashSet()) { it.id }
    val (anchored, orphans) = chips.partition { val a = it.afterTurnId; a != null && a in ids }
    return anchored.groupBy { it.afterTurnId!! } to orphans
}

/** C34c: [TurnDto.a2ui] is this turn's question card (bound form or host-derived card), so the feed draws no other card. */
internal fun TurnDto.a2uiIsQuestionCard(): Boolean {
    val q = question ?: return false
    return (a2ui?.get("questionId") as? JsonPrimitive)?.contentOrNull == q.id
}

/**
 * The lowest open (unanswered) question card among the visible feed items, by question id; null if none. The card is the turn's
 * A2UI surface item ("k-<id>", C34c). Pure so the primary-action rule can be tested without a layout.
 */
internal fun lowestVisibleOpenQuestion(visibleKeys: List<Any>, turns: List<TurnDto>): String? {
    val openByKey = turns.filter { it.a2uiIsQuestionCard() && it.question!!.isOpen() }.associate { surfaceKey(it) to it.question!!.id }
    return visibleKeys.mapNotNull { openByKey[it] }.lastOrNull()
}

/** Data-side identity of the feed (what the LazyColumn will show); first/last are item keys without the older-history loader. */
internal data class FeedKeys(val first: Any?, val last: Any?, val count: Int, val expectedItems: Int)

internal fun feedKeys(state: ConversationUiState, chips: List<AgentChip> = emptyList(), showToolLog: Boolean = false): FeedKeys {
    val entries = feedEntries(state, chips, showToolLog)
    return FeedKeys(entries.firstOrNull()?.key, entries.lastOrNull()?.key, entries.size, entries.size + if (state.hasMore) 1 else 0)
}

/** One LazyColumn item of the feed (the older-history loader is not one). [key] is the item key, [type] its contentType. */
internal sealed interface FeedEntry {
    val key: String
    val type: String

    /** The user bubble and comments; with [withTail] (no tool log: Meta root) also the agent message and question note, as one item. */
    data class TurnHead(val turn: TurnDto, val withTail: Boolean) : FeedEntry {
        override val key get() = turnKey(turn)
        override val type get() = if (withTail) "turn" else "head"
    }

    /** S6.d9i: assistant text of [round] (several texts of one round are joined). */
    data class Interim(val turn: TurnDto, val round: Int, val text: String) : FeedEntry {
        override val key get() = "i-${turn.id}-$round"
        override val type get() = "interim"
    }

    /** S6.d9a (+ S6.d9b when expanded). */
    data class Call(val turn: TurnDto, val call: ToolCallDto) : FeedEntry {
        override val key get() = "c-${turn.id}-${call.callId}"
        override val type get() = "call"
    }

    /** S6.d9h: [toggleable] on a completed turn that is not the newest; also carries the omitted-calls note. */
    data class LogHeader(val turn: TurnDto, val count: Int, val omitted: Int, val expanded: Boolean, val toggleable: Boolean) : FeedEntry {
        override val key get() = "h-" + turn.id
        override val type get() = "header"
    }

    /** S6.d3 + the S6.d4 fallback note of a split turn. */
    data class TurnTail(val turn: TurnDto) : FeedEntry {
        override val key get() = tailKey(turn)
        override val type get() = "tail"
    }

    /** S6.d10 (C28): the message action buttons of [turn], after its last own item and before its agent chips. */
    data class Actions(val turn: TurnDto, val actions: List<ActionDto>) : FeedEntry {
        override val key get() = actionsKey(turn)
        override val type get() = "actions"
    }

    /** A2UI: the surface [TurnDto.a2ui] of [turn], after the turn's own items. Rendered only when the screen has an a2ui context. */
    data class Surface(val turn: TurnDto, val surface: JsonObject) : FeedEntry {
        override val key get() = surfaceKey(turn)
        override val type get() = "a2ui"
    }

    data class Chip(val chip: AgentChip) : FeedEntry {
        override val key get() = chipKey(chip)
        override val type get() = "chip"
    }

    data class Pending(val send: PendingSend) : FeedEntry {
        override val key get() = pendingKey(send.clientMessageId)
        override val type get() = "pending"
    }
}

/**
 * The feed as a list of items, in order. Both the LazyColumn and [feedKeys] read this, so the count and the last key cannot drift.
 * [showToolLog] false (Meta root): exactly one item per turn, as before C27. True: the turn is split into head, per round the interim
 * text then its calls (or only the S6.d9h header for an older completed turn that is not in [expandedTurnLogs]), then the tail.
 */
internal fun feedEntries(
    state: ConversationUiState,
    chips: List<AgentChip> = emptyList(),
    showToolLog: Boolean = false,
    expandedTurnLogs: Set<String> = state.expandedTurnLogs,
): List<FeedEntry> {
    if (state.turns.isEmpty() && state.pending.isEmpty()) return emptyList() // an empty feed shows only the empty text
    val (byTurn, orphans) = splitChips(state.turns, chips)
    val newest = state.turns.lastOrNull()?.id
    val out = ArrayList<FeedEntry>()
    for (turn in state.turns) {
        // An old server sends no toolCalls/interimTexts: such a turn keeps the single item (and its conv_tool_calls chip).
        if (!showToolLog || (turn.toolCalls.isEmpty() && turn.interimTexts.none { it.text.isNotBlank() })) {
            out += FeedEntry.TurnHead(turn, withTail = true)
        } else {
            out += FeedEntry.TurnHead(turn, withTail = false)
            val interim = turn.interimTexts.filter { it.text.isNotBlank() }.groupBy({ it.round }, { it.text })
            val count = maxOf(turn.toolCallCount, turn.toolCalls.size)
            if (count > 0 || interim.isNotEmpty()) {
                val toggleable = count > 0 && turn.completedUtc != null && turn.id != newest
                val expanded = !toggleable || turn.id in expandedTurnLogs
                val omitted = (turn.toolCallCount - turn.toolCalls.size).coerceAtLeast(0)
                if (toggleable || omitted > 0) out += FeedEntry.LogHeader(turn, count, omitted, expanded, toggleable)
                if (expanded) {
                    val callsByRound = turn.toolCalls.groupBy { it.round }
                    for (round in (interim.keys + callsByRound.keys).toSortedSet()) {
                        interim[round]?.let { out += FeedEntry.Interim(turn, round, it.joinToString("\n\n")) }
                        callsByRound[round]?.forEach { out += FeedEntry.Call(turn, it) }
                    }
                }
            }
            if (!turn.assistantText.isNullOrBlank() || (turn.question != null && turn.a2ui == null)) out += FeedEntry.TurnTail(turn)
        }
        turn.a2ui?.let { out += FeedEntry.Surface(turn, it) }
        if (turn.actions.isNotEmpty()) out += FeedEntry.Actions(turn, turn.actions)
        byTurn[turn.id]?.forEach { out += FeedEntry.Chip(it) }
    }
    orphans.forEach { out += FeedEntry.Chip(it) }
    state.pending.forEach { out += FeedEntry.Pending(it) }
    return out
}

/** One observation of the feed: [lastSize] is -1 when the last item is not laid out. */
internal data class FeedSig(
    val firstKey: Any?,
    val lastKey: Any?,
    val count: Int,
    val lastSize: Int,
    val nearBottom: Boolean,
    val viewportEnd: Int,
    val expectedItems: Int = count,
    /** Changes when a tool row or log header is expanded or collapsed, or a detail lands: that growth is the user's tap, not new content. */
    val toggleStamp: Int = 0,
)

/** Pure: true when the last laid-out item is the list's last and its bottom is within [thresholdPx] of the viewport end. */
internal fun isNearBottom(totalItems: Int, lastVisibleIndex: Int?, lastVisibleBottom: Int?, viewportEnd: Int, thresholdPx: Int): Boolean {
    if (totalItems == 0) return true
    if (lastVisibleIndex == null || lastVisibleBottom == null || lastVisibleIndex != totalItems - 1) return false
    return lastVisibleBottom - viewportEnd <= thresholdPx
}

/**
 * Decides when the feed follows. [following] is the near-bottom state as of the last observation that was NOT a content
 * change, so an append (which pushes the old bottom out of view in the very next layout) still counts as "was near".
 */
internal class FollowTracker(var following: Boolean = true) {
    /** True when the feed should scroll to the end now. */
    fun onSig(prev: FeedSig?, next: FeedSig): Boolean {
        if (prev == null) return false
        if (next.firstKey != prev.firstKey) return false // prepend (older page) or reload: never scroll
        if (next.toggleStamp != prev.toggleStamp) return false // a tap on a row or header (or its detail landing) never scrolls
        val appended = next.lastKey != prev.lastKey
        val grew = !appended && prev.lastSize >= 0 && next.lastSize > prev.lastSize
        if (appended || grew) return following
        // Scroll or resize only: track the user's position. A viewport change (keyboard) is not a user move.
        if (next.viewportEnd == prev.viewportEnd) following = next.nearBottom
        return false
    }
}

private const val ChatCommentMenuKey = "dyson.chat.comment"

/**
 * S6.d8: the text renderer of one bubble becomes selectable (its own SelectionContainer, so a selection never spans two turns) with a
 * Comment item after Copy / Select all. The selection is cleared right away (many containers exist). Null [onComment] = plain text.
 */
@Composable
private fun commentWrapper(turnId: String, fromAgent: Boolean, onComment: ((String, Boolean, String) -> Unit)?): TextWrapper {
    if (onComment == null) return { it() }
    val label = stringResource(R.string.plan_comment_action)
    return { content ->
        val selection = rememberSelectionState()
        SelectionContainer(
            state = selection,
            modifier = Modifier.appendTextContextMenuComponents {
                if (selection.selectedTexts.any { it.text.isNotBlank() }) {
                    separator()
                    item(key = ChatCommentMenuKey, label = label) {
                        onComment(turnId, fromAgent, selection.selectedTexts.joinToString("\n") { it.text })
                        selection.clear()
                        close()
                    }
                }
            },
        ) { content() }
    }
}

/** The no-gesture path (TalkBack Actions, Switch Access): a Comment action that quotes the whole bubble. */
@Composable
private fun commentAction(turnId: String, fromAgent: Boolean, text: String, onComment: ((String, Boolean, String) -> Unit)?): Modifier {
    if (onComment == null || text.isBlank()) return Modifier
    val label = stringResource(R.string.plan_comment_action)
    // Merged so the bubble is one TalkBack stop that lists the action (the actions of an unmerged parent are not reachable).
    return Modifier.semantics(mergeDescendants = true) { customActions = listOf(CustomAccessibilityAction(label) { onComment(turnId, fromAgent, text); true }) }
}

/** Waits (briefly) until the LazyColumn has composed [expected] items, so a scroll target exists. */
private suspend fun awaitItems(listState: LazyListState, expected: Int) {
    withTimeoutOrNull(500) { snapshotFlow { listState.layoutInfo.totalItemsCount }.first { it >= expected } }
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
    modifier: Modifier = Modifier,
    /** Non-null only for Meta roots: adds the S6.g toggle and hosts the S10 panel. */
    meta: MetaPanelUi? = null,
    /** Attachments and the model sheet (items 1 of plan 446); defaults keep older callers compiling. */
    actions: ConversationActions = ConversationActions.None,
    /** Non-null on a Meta root: the top-left button is a menu (S11 drawer) instead of back. */
    onMenu: (() -> Unit)? = null,
    /** Agent session log opened from S10: the feed with live updates, no composer. */
    readOnly: Boolean = false,
    /** Non-null on a Meta root: renders the S6.d7 chips; the argument is the agent id. */
    onAgentChip: ((String) -> Unit)? = null,
    /** S6.d10: runs a phone action's validated route (opens a sheet or the browser); null = phone buttons render disabled. */
    onAction: ((FuncRoute) -> Unit)? = null,
    /** The route whose sheet is loading: its button(s) are disabled. */
    loadingAction: FuncRoute? = null,
    /** A2UI: builds the render context of a turn's surface (Meta root); null renders no surfaces. */
    a2uiContext: ((TurnDto) -> A2uiContext)? = null,
    /** S6.l: the Meta root's HUD drawer ([MetaHudDrawer]), drawn between the busy strip and the feed; null for other sessions. */
    hud: (@Composable () -> Unit)? = null,
) {
    val listState = rememberLazyListState()
    val appContext = LocalContext.current
    val pickScope = rememberCoroutineScope()
    val chatSnackbar = remember { SnackbarHostState() }
    // Only a Meta root with a send path, and never the read-only agent log, can comment on bubbles.
    val onComment: ((String, Boolean, String) -> Unit)? =
        if (meta != null && meta.state.commentsEnabled && !readOnly) { turnId, fromAgent, text -> meta.actions.onCommentStart(CommentTarget.Session, text, turnId, fromAgent) } else null
    val busy = state.isBusy
    // S10.g Show in chat: scroll to the question's turn once (the panel already closed itself); a turn outside the loaded page is skipped.
    val scrollTarget = meta?.state?.scrollToTurn
    LaunchedEffect(scrollTarget) {
        if (scrollTarget == null) return@LaunchedEffect
        val chips = if (onAgentChip != null) state.agentChips else emptyList()
        val index = feedEntries(state, chips, showToolLog = false).indexOfFirst { it.key == "t-$scrollTarget" }
        if (index >= 0) listState.scrollToItem(index + if (state.hasMore) 1 else 0)
        meta?.actions?.onScrolledToTurn?.invoke()
    }
    // The first load lands at the newest turn; later growth follows only while the user is at the bottom.
    val openCardId by remember(state.turns) {
        derivedStateOf { lowestVisibleOpenQuestion(listState.layoutInfo.visibleItemsInfo.map { it.key }, state.turns) }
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
                    if (onMenu != null) {
                        IconButton(onClick = onMenu, modifier = Modifier.testTag("S6.a.menu")) {
                            Icon(Icons.Rounded.Menu, contentDescription = stringResource(R.string.conv_menu_open))
                        }
                    } else {
                        IconButton(onClick = onBack) {
                            Icon(Icons.AutoMirrored.Rounded.ArrowBack, contentDescription = stringResource(R.string.common_back))
                        }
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
            hud?.invoke()
            Box(Modifier.weight(1f).fillMaxWidth()) {
                when {
                    state.loading -> Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { CircularProgressIndicator() }
                    state.error && state.turns.isEmpty() -> ErrorRow(stringResource(R.string.common_server_error), onRetryLoad)
                    // Held turns stay visible on a resync/subscribe error; the S0.b row sits above them.
                    else -> Column(Modifier.fillMaxSize()) {
                        if (state.error) ErrorRow(stringResource(R.string.common_server_error), onRetryLoad)
                        Box(Modifier.weight(1f)) { Feed(state, listState, onLoadOlder, onRetrySend, onAgentChip, onComment, chatSnackbar, actions, showToolLog = meta == null, onAction = onAction, loadingAction = loadingAction, a2uiContext = a2uiContext, onOpenQuestions = meta?.let { m -> { m.actions.onSelectTab(MetaTab.Questions); if (!m.state.panelOpen) m.actions.onToggle() } }) }
                    }
                }
                // S6.i / S6.j: floats at the feed's bottom-left, above the composer (this box ends where the composer starts, so it follows the keyboard).
                if (meta != null && !readOnly) ChatCommentsBubble(meta)
            }
            if (!readOnly) Composer(
                text = state.draft,
                onTextChange = onDraftChange,
                busy = busy,
                sendEnabled = connected && !state.loading,
                sendTonal = openCardId != null,
                showSendError = state.sendError,
                onSend = onSend,
                onStop = onStop,
                fieldEnabled = !state.loading,
                attachments = state.attachments,
                attachError = state.attachError,
                // Decode, downscale and encode off the main thread; the thumbnails and base64 come back as one batch.
                onAttach = { uris ->
                    pickScope.launch {
                        val batch = withContext(Dispatchers.IO) { prepareImages(appContext.contentResolver, uris) }
                        actions.onImages(batch)
                    }
                },
                onRemoveImage = actions.onRemoveImage,
                model = state.model,
                onModelClick = actions.onModelOpen,
            )
            if (!readOnly && state.model.sheetOpen) {
                ModelSheet(state.model, actions.onModelSelect, actions.onModelEffort, actions.onModelApply, actions.onModelDismiss)
            }
            if (meta != null && !readOnly) ChatComments(meta, chatSnackbar)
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
    onLoadOlder: () -> Unit,
    onRetrySend: (String) -> Unit,
    onAgentChip: ((String) -> Unit)? = null,
    /** Non-null only on a Meta root that can send: (turnId, fromAgent, quoted text). */
    onComment: ((String, Boolean, String) -> Unit)? = null,
    snackbar: SnackbarHostState? = null,
    actions: ConversationActions = ConversationActions.None,
    /** F43: classic sessions (no Meta panel) draw the tool log; the Meta root keeps one item per turn. */
    showToolLog: Boolean = false,
    onAction: ((FuncRoute) -> Unit)? = null,
    loadingAction: FuncRoute? = null,
    a2uiContext: ((TurnDto) -> A2uiContext)? = null,
    /** S6.d4 note tap: opens the S10 Questions tab (Meta root); null = the note is plain text. */
    onOpenQuestions: (() -> Unit)? = null,
) {
    val scope = rememberCoroutineScope()
    val chips = if (onAgentChip != null) state.agentChips else emptyList()
    val entries = feedEntries(state, chips, showToolLog)
    val copiedMessage = stringResource(R.string.tool_copied)
    // One clock for every Working row; it does not run while nothing is Working.
    val anyWorking = remember(state.turns, showToolLog) { showToolLog && state.turns.any { t -> t.toolCalls.any { it.status == "Working" } } }
    val ticker = rememberToolTicker(anyWorking)
    val now = remember(ticker) { { ticker.value } }
    val atBottom by remember { derivedStateOf { !listState.canScrollForward } }
    val newestCompleted = state.turns.lastOrNull { it.completedUtc != null }?.id
    val lastId = state.turns.lastOrNull()?.id

    // Reduced motion (F22): animator duration scale 0 means jump instead of animating the scroll.
    val context = LocalContext.current
    val reduceMotion = remember(context) {
        android.provider.Settings.Global.getFloat(context.contentResolver, android.provider.Settings.Global.ANIMATOR_DURATION_SCALE, 1f) == 0f
    }
    // Scrolls so the end of the last item is in view (also for an item taller than the viewport). Markdown bubbles parse after they
    // compose, so items that just scrolled in grow after the scroll: keep pushing to the end until it holds for a few frames.
    suspend fun scrollToEnd(animate: Boolean) {
        val last = listState.layoutInfo.totalItemsCount - 1
        if (last < 0) return
        val visible = listState.layoutInfo.visibleItemsInfo.any { it.index == last }
        if (!visible) { if (animate && !reduceMotion) listState.animateScrollToItem(last) else listState.scrollToItem(last) }
        var held = 0
        var frames = 0
        while (held < SCROLL_SETTLE_FRAMES && frames++ < SCROLL_SETTLE_MAX_FRAMES) {
            if (listState.canScrollForward) { listState.scrollBy(SCROLL_TO_END_PX); held = 0 } else held++
            withFrameNanos { }
        }
    }
    // Shared with the jump button: tapping it pins the feed to the end again so streaming text keeps following.
    val tracker = remember { FollowTracker() }

    // S6.d/S6.e follow rule: land at the newest turn once, then follow an append or growth of the last item only when the
    // user was near the bottom BEFORE the change (FollowTracker); never on a prepend (older page). ponytail: the near-bottom
    // latch is a heuristic from layout snapshots; ceiling: a fling that ends near the bottom within one frame of a push.
    val nearBottomPx = with(LocalDensity.current) { NEAR_BOTTOM_DP.dp.roundToPx() }
    val keys = rememberUpdatedState(feedKeys(state, chips, showToolLog))
    val toggleStamp = rememberUpdatedState(
        listOf(state.expandedCalls, state.expandedTurnLogs, state.toolDetails).hashCode(),
    )
    LaunchedEffect(listState, nearBottomPx) {
        var landed = false
        var prev: FeedSig? = null
        snapshotFlow {
            val k = keys.value
            val info = listState.layoutInfo
            val last = info.visibleItemsInfo.lastOrNull()
            val end = info.viewportEndOffset - info.afterContentPadding
            val near = isNearBottom(info.totalItemsCount, last?.index, last?.let { it.offset + it.size }, end, nearBottomPx)
            FeedSig(k.first, k.last, k.count, info.visibleItemsInfo.firstOrNull { it.key == k.last }?.size ?: -1, near, end, k.expectedItems, toggleStamp.value)
        }.collect { sig ->
            try {
                if (!landed) {
                    if (sig.count > 0) {
                        awaitItems(listState, sig.expectedItems)
                        scrollToEnd(animate = false)
                        landed = true
                        tracker.following = true
                    }
                } else if (tracker.onSig(prev, sig)) {
                    awaitItems(listState, sig.expectedItems)
                    scrollToEnd(animate = prev?.lastKey != sig.lastKey)
                }
            } catch (e: kotlin.coroutines.cancellation.CancellationException) {
                currentCoroutineContext().ensureActive() // a user drag cancels the animation; the collector lives on
            }
            prev = sig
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
                items(entries, key = { it.key }, contentType = { it.type }) { e ->
                    @Composable
                    fun HeadParts(turn: TurnDto) {
                            if (!turn.instruction.isNullOrBlank() || turn.imageCount > 0) {
                                val text = turn.instruction.orEmpty()
                                UserBubble(
                                    text, Modifier.testTag("S6.d2").then(commentAction(turn.id, false, text, onComment)), null, turn.imageCount,
                                    commentWrapper(turn.id, false, onComment), turn.images,
                                )
                            }
                            turn.comments.filter { it.isNotBlank() }.forEach {
                                UserBubble(it, Modifier.testTag("S6.d2").then(commentAction(turn.id, false, it, onComment)), null, 0, commentWrapper(turn.id, false, onComment))
                            }
                    }

                    @Composable
                    fun TailParts(turn: TurnDto, legacy: Boolean = false) {
                            turn.assistantText?.takeIf { it.isNotBlank() }?.let {
                                AgentMessage(
                                    turn, it, announce = turn.id == newestCompleted && turn.id == lastId,
                                    modifier = Modifier.testTag("S6.d3").then(commentAction(turn.id, true, it, onComment)),
                                    textWrapper = commentWrapper(turn.id, true, onComment),
                                    toolChip = !showToolLog || legacy,
                                )
                            }
                            // C34c: a question is drawn only through its A2UI card (the k- item); no a2ui (an old server) = the note.
                            if (turn.question != null && turn.a2ui == null) {
                                Text(
                                    stringResource(R.string.conv_question_answer_in_panel),
                                    Modifier.fillMaxWidth()
                                        .then(if (onOpenQuestions != null) Modifier.clickable(onClick = onOpenQuestions) else Modifier)
                                        .padding(vertical = 8.dp).testTag("S6.d4"),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = if (onOpenQuestions != null) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                    }

                    when (e) {
                        is FeedEntry.TurnHead -> Column { HeadParts(e.turn); if (e.withTail) TailParts(e.turn, legacy = true) }
                        is FeedEntry.TurnTail -> Column { TailParts(e.turn) }
                        is FeedEntry.Interim -> Column(Modifier.testTag("S6.d9")) { InterimText(e.text) }
                        is FeedEntry.LogHeader -> Column(Modifier.testTag("S6.d9")) {
                            ToolLogHeader(e.count, e.omitted, e.expanded, e.toggleable, onToggle = { actions.onToggleTurnLog(e.turn.id) })
                        }
                        is FeedEntry.Call -> Column(Modifier.testTag("S6.d9")) {
                            val id = toolCallKey(e.turn.id, e.call.callId)
                            val open = id in state.expandedCalls
                            ToolCallRow(e.call, open, now, onToggle = { actions.onToggleCall(e.turn.id, e.call.callId) })
                            if (open) ToolCallDetail(e.call, state.toolDetails[id], onCopied = { if (snackbar != null) scope.launch { snackbar.showSnackbar(copiedMessage) } })
                        }
                        is FeedEntry.Surface -> a2uiContext?.let { A2uiSurface(e.surface, e.turn.id, it(e.turn)) }
                        is FeedEntry.Actions -> ActionRow(e.actions, onAction, loadingAction)
                        is FeedEntry.Chip -> AgentStartedChip(e.chip, onOpen = { onAgentChip?.invoke(e.chip.id) })
                        is FeedEntry.Pending -> {
                            val p = e.send
                            if (p.failed) FailedBubble(p.text, onRetry = { onRetrySend(p.clientMessageId) }, imageCount = p.images.size)
                            else PendingBubble(p.text, p.queued, imageCount = p.images.size)
                        }
                    }
                }
            }
        }
        if (snackbar != null) SnackbarHost(snackbar, Modifier.align(Alignment.TopCenter).padding(8.dp))
        if (!atBottom && (state.turns.isNotEmpty() || state.pending.isNotEmpty())) {
            SmallFloatingActionButton(
                onClick = { tracker.following = true; scope.launch { scrollToEnd(animate = true) } },
                modifier = Modifier.align(Alignment.BottomEnd).padding(16.dp).testTag("S6.e"),
            ) {
                Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = stringResource(R.string.conv_new_messages))
            }
        }
    }
}
