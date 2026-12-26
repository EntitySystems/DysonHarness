package co.entitysystems.dysonremote.conversation

import androidx.activity.compose.BackHandler
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.animateContentSize
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.scaleIn
import androidx.compose.animation.scaleOut
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.contextmenu.builder.item
import androidx.compose.foundation.text.contextmenu.modifier.appendTextContextMenuComponents
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.text.selection.rememberSelectionState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.Send
import androidx.compose.material.icons.rounded.Build
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material.icons.rounded.CheckCircle
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.Create
import androidx.compose.material.icons.rounded.Delete
import androidx.compose.material.icons.rounded.Edit
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.KeyboardArrowRight
import androidx.compose.material.icons.rounded.KeyboardArrowUp
import androidx.compose.material.icons.rounded.List
import androidx.compose.material.icons.rounded.Search
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material.icons.rounded.Warning
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Badge
import androidx.compose.material3.BadgedBox
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DrawerValue
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.ModalDrawerSheet
import androidx.compose.material3.ModalNavigationDrawer
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.PrimaryTabRow
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Surface
import androidx.compose.material3.Tab
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.VerticalDivider
import androidx.compose.material3.rememberDrawerState
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.TransformOrigin
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.shape.RoundedCornerShape
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import co.entitysystems.dysonremote.protocol.PendingQuestionDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.ui.common.CenteredLoading
import co.entitysystems.dysonremote.ui.common.EmptyState
import co.entitysystems.dysonremote.ui.common.ErrorRow
import co.entitysystems.dysonremote.ui.theme.DysonMono
import co.entitysystems.dysonremote.ui.theme.LocalDysonColors
import co.entitysystems.dysonremote.workdirs.relativeTimeText
import kotlinx.coroutines.flow.drop

/** What S6 needs to host the S10 panel: the state and the callbacks. Null for sessions that are not Meta roots. */
class MetaPanelUi(val state: MetaPanelUiState, val actions: MetaPanelActions)

private val WIDE_BREAKPOINT = 840.dp
private val PANE_WIDTH = 360.dp
private const val NESTED_CAP = 3

// ---- pure helpers (unit tested) ----

enum class AgentKind { Drone, Explore, Review, Other }

/** Desktop agent modes: Drone, "Meta Agent Drone", Explore, "Dyson Bug Review" and the other *Review agents; anything else is Other. */
internal fun agentKind(agentMode: String): AgentKind = when {
    agentMode.contains("review", ignoreCase = true) -> AgentKind.Review
    agentMode.startsWith("explore", ignoreCase = true) -> AgentKind.Explore
    agentMode.contains("drone", ignoreCase = true) -> AgentKind.Drone
    else -> AgentKind.Other
}

/** Title of the read-only agent log (S6 opened from S10): the agent title, else "#subagentId" (the child is not in ListSessions). */
internal fun agentLogTitle(agent: AgentNodeDto): String = agent.title?.takeIf { it.isNotBlank() } ?: "#${agent.subagentId}"

/** Active plans first (server order), archived plans apart. */
internal fun splitPlans(plans: List<PlanDto>): Pair<List<PlanDto>, List<PlanDto>> = plans.partition { it.archivedUtc == null }

// ---- container: end-side modal drawer (compact) / permanent pane (wide) ----

@Composable
internal fun rememberReduceMotion(): Boolean {
    val context = LocalContext.current
    return remember(context) {
        android.provider.Settings.Global.getFloat(context.contentResolver, android.provider.Settings.Global.ANIMATOR_DURATION_SCALE, 1f) == 0f
    }
}

/**
 * Hosts [content] (the S6 scaffold) with the S10 panel. Under 840 dp wide: a modal drawer from the end edge; from 840 dp: a permanent
 * 360 dp pane after a divider. Both follow [MetaPanelUiState.panelOpen], which S6.g toggles.
 * [content] is movable (see ConversationScreen), so switching between the two modes keeps its state.
 */
@Composable
fun MetaPanelHost(meta: MetaPanelUi, content: @Composable () -> Unit) {
    val open = meta.state.panelOpen
    BoxWithConstraints(Modifier.fillMaxSize()) {
        if (maxWidth >= WIDE_BREAKPOINT) {
            Row(Modifier.fillMaxSize()) {
                Box(Modifier.weight(1f).fillMaxHeight()) { content() }
                if (open) {
                    VerticalDivider()
                    Surface(
                        modifier = Modifier.width(PANE_WIDTH).fillMaxHeight().testTag("S10").windowInsetsPadding(WindowInsets.statusBars),
                        color = MaterialTheme.colorScheme.surfaceContainerLow,
                    ) { MetaPanelContent(meta.state, meta.actions) }
                }
            }
        } else {
            EndDrawer(meta, sheetWidth = minOf(PANE_WIDTH, maxWidth * 0.85f), content)
        }
    }
}

/**
 * ponytail: Compose has no end-anchored ModalNavigationDrawer, so the layout direction is flipped around it and flipped back
 * for the drawer content and the screen. Upgrade path: material3's own end drawer if it ships.
 */
@Composable
private fun EndDrawer(meta: MetaPanelUi, sheetWidth: androidx.compose.ui.unit.Dp, content: @Composable () -> Unit) {
    val open = meta.state.panelOpen
    val direction = LocalLayoutDirection.current
    val flipped = if (direction == LayoutDirection.Ltr) LayoutDirection.Rtl else LayoutDirection.Ltr
    val drawerState = rememberDrawerState(DrawerValue.Closed)
    val reduceMotion = rememberReduceMotion()
    LaunchedEffect(open, reduceMotion) {
        val target = if (open) DrawerValue.Open else DrawerValue.Closed
        if (reduceMotion) drawerState.snapTo(target) else if (open) drawerState.open() else drawerState.close()
    }
    // A scrim tap or swipe closes the drawer itself: tell the state. The initial value is dropped.
    LaunchedEffect(drawerState) {
        snapshotFlow { drawerState.currentValue }.drop(1).collect { if (it == DrawerValue.Closed) meta.actions.onClose() }
    }
    BackHandler(enabled = open, onBack = meta.actions.onClose)
    CompositionLocalProvider(LocalLayoutDirection provides flipped) {
        ModalNavigationDrawer(
            drawerState = drawerState,
            gesturesEnabled = drawerState.isOpen, // an edge swipe must not fight the conversation list
            drawerContent = {
                CompositionLocalProvider(LocalLayoutDirection provides direction) {
                    ModalDrawerSheet(
                        modifier = Modifier.width(sheetWidth).testTag("S10"),
                        drawerShape = RoundedCornerShape(topStart = 16.dp, bottomStart = 16.dp),
                    ) {
                        // Not composed while closed, so a closed panel has no nodes for TalkBack or tests.
                        if (drawerState.currentValue == DrawerValue.Open || drawerState.targetValue == DrawerValue.Open) {
                            MetaPanelContent(meta.state, meta.actions)
                        }
                    }
                }
            },
            content = { CompositionLocalProvider(LocalLayoutDirection provides direction) { content() } },
        )
    }
}

// ---- panel ----

/** S10: stateless. S10.a header, S10.b tabs, S10.c agents / S10.d plans (S10.e states), S10.f plan sheet. */
@Composable
fun MetaPanelContent(state: MetaPanelUiState, actions: MetaPanelActions, modifier: Modifier = Modifier) {
    Column(modifier.fillMaxSize()) {
        Row(
            Modifier.fillMaxWidth().padding(start = 16.dp, end = 4.dp).testTag("S10.a"),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Text(
                stringResource(R.string.meta_panel_title),
                style = MaterialTheme.typography.titleLarge,
                modifier = Modifier.weight(1f).semantics { heading() },
            )
            IconButton(onClick = actions.onClose, modifier = Modifier.testTag("S10.a.close")) {
                Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.meta_panel_close))
            }
        }
        val agentsLabel = stringResource(R.string.meta_panel_tab_agents)
        val plansLabel = stringResource(R.string.meta_panel_tab_plans)
        val agentCount = (state.agents as? Loadable.Ready)?.value?.size
        val planCount = (state.plans as? Loadable.Ready)?.value?.let { splitPlans(it).first.size }
        val questionsLabel = stringResource(R.string.meta_panel_tab_questions)
        val questionCount = (state.questions as? Loadable.Ready)?.value?.size
        PrimaryTabRow(selectedTabIndex = state.selectedTab.ordinal, modifier = Modifier.testTag("S10.b"), containerColor = Color.Transparent) {
            Tab(
                selected = state.selectedTab == MetaTab.Agents,
                onClick = { actions.onSelectTab(MetaTab.Agents) },
                text = { Text(tabLabel(agentsLabel, agentCount), maxLines = 1) },
                modifier = Modifier.testTag("S10.b.agents"),
            )
            Tab(
                selected = state.selectedTab == MetaTab.Plans,
                onClick = { actions.onSelectTab(MetaTab.Plans) },
                text = { Text(tabLabel(plansLabel, planCount), maxLines = 1) },
                modifier = Modifier.testTag("S10.b.plans"),
            )
            Tab(
                selected = state.selectedTab == MetaTab.Questions,
                onClick = { actions.onSelectTab(MetaTab.Questions) },
                text = { Text(tabLabel(questionsLabel, questionCount), maxLines = 1) },
                modifier = Modifier.testTag("S10.b.questions"),
            )
        }
        Box(Modifier.weight(1f).fillMaxWidth()) {
            when (state.selectedTab) {
                MetaTab.Agents -> TabBody(
                    data = state.agents,
                    emptyTitle = R.string.meta_agents_empty_title,
                    emptyBody = R.string.meta_agents_empty_body,
                    onRetry = actions.onRetry,
                ) { agents -> AgentsList(agents, state, actions) }
                MetaTab.Plans -> TabBody(
                    data = state.plans,
                    emptyTitle = R.string.meta_plans_empty_title,
                    emptyBody = R.string.meta_plans_empty_body,
                    onRetry = actions.onRetry,
                ) { plans -> PlansList(plans, actions) }
                MetaTab.Questions -> TabBody(
                    data = state.questions,
                    emptyTitle = R.string.meta_questions_empty_title,
                    emptyBody = R.string.meta_questions_empty_body,
                    onRetry = actions.onRetry,
                ) { questions -> QuestionsList(questions, state, actions) }
            }
        }
    }
    state.planSheet?.let { PlanSheet(it, state.commentDrafts[CommentTarget.Plan(it.planId)].orEmpty(), state.commentsEnabled, state.planBuildShown(), actions) }
}

@Composable
private fun tabLabel(label: String, count: Int?): String =
    if (count == null) label else stringResource(R.string.meta_panel_tab_count, label, count)

/** S10.e: loading, error and empty per tab; [content] gets the data when there is some. */
@Composable
private fun <T> TabBody(
    data: Loadable<List<T>>,
    emptyTitle: Int,
    emptyBody: Int,
    onRetry: () -> Unit,
    content: @Composable (List<T>) -> Unit,
) {
    when (data) {
        Loadable.Loading -> Box(Modifier.fillMaxSize().testTag("S10.e")) { CenteredLoading() }
        Loadable.Failed -> Box(Modifier.fillMaxSize().testTag("S10.e")) { ErrorRow(stringResource(R.string.common_server_error), onRetry) }
        is Loadable.Ready ->
            if (data.value.isEmpty()) Box(Modifier.fillMaxSize().testTag("S10.e")) { EmptyState(stringResource(emptyTitle), stringResource(emptyBody)) }
            else content(data.value)
    }
}

// ---- S10.c agents ----

@Composable
private fun AgentsList(agents: List<AgentNodeDto>, state: MetaPanelUiState, actions: MetaPanelActions) {
    LazyColumn(Modifier.fillMaxSize().testTag("S10.c")) {
        items(agents, key = { it.id }) { agent ->
            AgentCard(agent, agent.id in state.expandedCards, agent.id in state.expandedNested, actions)
        }
    }
}

/** Cue colour (desktop AgentStatusBadge tones): accent, success, danger, warning; the rest dim. */
@Composable
private fun cueTone(cue: AgentCue): Color = when (cue) {
    AgentCue.Running -> MaterialTheme.colorScheme.primary
    AgentCue.Completed -> LocalDysonColors.current.success
    AgentCue.Failed -> MaterialTheme.colorScheme.error
    AgentCue.Blocked -> LocalDysonColors.current.warning
    else -> MaterialTheme.colorScheme.outline
}

/** Status word ink: accent text while running, the cue mixed 78% toward the text for done/failed/blocked, else muted. */
@Composable
private fun cueInk(cue: AgentCue): Color = when (cue) {
    AgentCue.Running -> LocalDysonColors.current.accentText
    AgentCue.Completed, AgentCue.Failed, AgentCue.Blocked -> lerp(MaterialTheme.colorScheme.onSurface, cueTone(cue), 0.78f)
    else -> MaterialTheme.colorScheme.onSurfaceVariant
}

/** "{Mode} · {Status}" with the status word inked per cue, plus an optional trailing " · {extra}". */
@Composable
private fun metaLineText(agent: AgentNodeDto, extra: String? = null): AnnotatedString {
    val res = LocalResources.current
    val cue = agent.cue
    val ink = cueInk(cue)
    return buildAnnotatedString {
        append(agentModeLabel(res, agent.agentMode))
        append(" · ")
        withStyle(SpanStyle(color = ink, fontWeight = FontWeight.Medium)) { append(agentStatusLabel(res, cue, agent.status)) }
        if (extra != null) {
            append(" · ")
            append(extra)
        }
    }
}

internal fun kindIcon(kind: AgentKind): ImageVector = when (kind) {
    AgentKind.Drone -> Icons.Rounded.Build
    AgentKind.Explore -> Icons.Rounded.Search
    AgentKind.Review -> Icons.Rounded.CheckCircle
    AgentKind.Other -> Icons.Rounded.Settings
}

/**
 * Tinted mode tile with the status badge at its bottom-end (desktop MetaAgentCard tile). Decorative: the status word in the
 * meta line and the owner's content description carry the meaning, so colour is never the only signal.
 */
@Composable
private fun ModeTile(agent: AgentNodeDto, tile: Dp, halo: Color) {
    val kind = agentKind(agent.agentMode)
    val tint = when (kind) {
        AgentKind.Explore -> LocalDysonColors.current.warning
        AgentKind.Drone -> MaterialTheme.colorScheme.primary
        AgentKind.Review -> MaterialTheme.colorScheme.error
        AgentKind.Other -> MaterialTheme.colorScheme.onSurfaceVariant
    }
    Box(
        Modifier.size(tile).background(tint.copy(alpha = 0.16f), MaterialTheme.shapes.small),
        contentAlignment = Alignment.Center,
    ) {
        Icon(kindIcon(kind), contentDescription = null, modifier = Modifier.size(tile * 0.62f), tint = MaterialTheme.colorScheme.onSurfaceVariant)
        AgentStatusBadge(agent.cue, halo, Modifier.align(Alignment.BottomEnd).offset(7.dp, 7.dp))
    }
}

/**
 * 14 dp status glyph in a 2 dp [halo] of the surface it sits on (desktop AgentStatusBadge): running = spinning ring (accent;
 * static when animations are off), done = check, failed = cross, blocked = pause (those three: filled cue disc, surface-coloured
 * glyph), stopped = square, interrupted = broken ring, unknown = small dot (dim). Shape, not colour, tells the states apart.
 */
@Composable
internal fun AgentStatusBadge(cue: AgentCue, halo: Color, modifier: Modifier = Modifier) {
    val tone = cueTone(cue)
    val filled = cue == AgentCue.Completed || cue == AgentCue.Failed || cue == AgentCue.Blocked
    val reduceMotion = rememberReduceMotion()
    val spin = if (cue == AgentCue.Running && !reduceMotion) {
        rememberInfiniteTransition(label = "agent-badge").animateFloat(0f, 360f, infiniteRepeatable(tween(900, easing = LinearEasing)), label = "turn")
    } else null
    Canvas(
        modifier.size(18.dp).testTag("S10.c.badge.${cue.name.lowercase()}")
            .background(halo, CircleShape)
            .padding(2.dp)
            .background(if (filled) tone else Color.Transparent, CircleShape)
            .graphicsLayer { rotationZ = spin?.value ?: 0f },
    ) {
        val u = size.minDimension / 16f // desktop viewBox is 16x16
        val ink = if (filled) halo else tone
        val stroke = Stroke(width = 2 * u, cap = StrokeCap.Round, join = StrokeJoin.Round)
        fun path(vararg pts: Float) = Path().apply {
            moveTo(pts[0] * u, pts[1] * u)
            for (i in 2 until pts.size step 2) lineTo(pts[i] * u, pts[i + 1] * u)
        }
        when (cue) {
            AgentCue.Running -> {
                drawCircle(ink.copy(alpha = 0.3f), radius = 5.25f * u, style = Stroke(2 * u))
                drawArc(ink, -90f, 90f, useCenter = false, topLeft = Offset(2.75f * u, 2.75f * u), size = Size(10.5f * u, 10.5f * u), style = stroke)
            }
            AgentCue.Completed -> drawPath(path(4.6f, 8.3f, 6.8f, 10.5f, 11.4f, 5.7f), ink, style = stroke)
            AgentCue.Failed -> {
                drawPath(path(5.4f, 5.4f, 10.6f, 10.6f), ink, style = stroke)
                drawPath(path(10.6f, 5.4f, 5.4f, 10.6f), ink, style = stroke)
            }
            AgentCue.Blocked -> {
                drawPath(path(6.3f, 5.2f, 6.3f, 10.8f), ink, style = stroke)
                drawPath(path(9.7f, 5.2f, 9.7f, 10.8f), ink, style = stroke)
            }
            AgentCue.Stopped -> drawRoundRect(ink, Offset(4.75f * u, 4.75f * u), Size(6.5f * u, 6.5f * u), CornerRadius(u, u))
            AgentCue.Interrupted -> drawCircle(
                ink, radius = 5.25f * u,
                style = Stroke(2 * u, pathEffect = PathEffect.dashPathEffect(floatArrayOf(4.1f * u, 2.6f * u))),
            )
            AgentCue.Unknown -> drawCircle(ink, radius = 2.5f * u)
        }
    }
}

@Composable
private fun Spinner() {
    CircularProgressIndicator(Modifier.size(16.dp).clearAndSetSemantics {}, strokeWidth = 2.dp)
}

@Composable
private fun MonoChip(text: String, modifier: Modifier = Modifier) {
    Text(
        text,
        style = MaterialTheme.typography.labelSmall.merge(DysonMono),
        color = MaterialTheme.colorScheme.onSurfaceVariant,
        maxLines = 1,
        modifier = modifier
            .background(MaterialTheme.colorScheme.surfaceContainerHigh, MaterialTheme.shapes.small)
            .padding(horizontal = 6.dp, vertical = 2.dp),
    )
}

/**
 * S10.c1 (+ S10.c2 nested rows below it). Tapping the card opens the agent's session log (read-only S6); the chevron (S10.c1.expand)
 * expands its activity from 1 to 3 lines.
 */
@Composable
private fun AgentCard(agent: AgentNodeDto, activityExpanded: Boolean, nestedExpanded: Boolean, actions: MetaPanelActions) {
    Column(Modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 6.dp)) {
        val hasActivity = !agent.activity.isNullOrBlank()
        val expandedState = stringResource(if (activityExpanded) R.string.meta_panel_state_open else R.string.meta_panel_state_closed)
        val res = LocalResources.current
        val name = agentAccessibleName(res, agent)
        Surface(
            onClick = { actions.onOpenAgent(agent) },
            shape = MaterialTheme.shapes.medium,
            color = MaterialTheme.colorScheme.surfaceContainer,
            // TalkBack reads the desktop accessible name ("Fix it #3, Drone, Running, 2 of 5 tasks complete, ...").
            modifier = Modifier.fillMaxWidth().semantics { contentDescription = name }.testTag("S10.c1"),
        ) {
            Row(Modifier.padding(12.dp), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                ModeTile(agent, 28.dp, MaterialTheme.colorScheme.surfaceContainer)
                Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(
                            agentDisplayTitle(res, agent.title, agent.agentMode),
                            style = MaterialTheme.typography.titleSmall,
                            fontWeight = FontWeight.Bold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f),
                        )
                        if (agent.subagentId > 0) MonoChip("#${agent.subagentId}")
                        if (hasActivity) {
                            IconButton(
                                onClick = { actions.onToggleActivity(agent.id) },
                                modifier = Modifier.testTag("S10.c1.expand").semantics { stateDescription = expandedState },
                            ) {
                                Icon(
                                    if (activityExpanded) Icons.Rounded.KeyboardArrowUp else Icons.Rounded.KeyboardArrowDown,
                                    contentDescription = stringResource(R.string.meta_agent_toggle_activity),
                                )
                            }
                        }
                    }
                    // S10.c1.meta: "{Mode} · {Status}" and the todos chip; the status word is the non-colour status signal.
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(
                            metaLineText(agent),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f, fill = false).testTag("S10.c1.meta"),
                        )
                        agentTodoDone(agent.todoDone, agent.todoTotal)?.let { MonoChip(stringResource(R.string.meta_agents_todos, it, agent.todoTotal ?: 0)) }
                    }
                    agent.activity?.takeIf { it.isNotBlank() }?.let {
                        Text(
                            it,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = if (activityExpanded) 3 else 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    agent.modelLabel?.takeIf { it.isNotBlank() }?.let {
                        Text(
                            it,
                            style = MaterialTheme.typography.labelSmall.merge(DysonMono),
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                }
            }
        }
        if (agent.children.isNotEmpty()) NestedRows(agent, nestedExpanded, actions)
    }
}

/** S10.c2: one indented level, 3 rows then Show all / Show less. Deeper levels are in the payload but not drawn. */
@Composable
private fun NestedRows(parent: AgentNodeDto, expanded: Boolean, actions: MetaPanelActions) {
    val children = parent.children
    val shown = if (expanded) children else children.take(NESTED_CAP)
    Column(Modifier.fillMaxWidth().padding(start = 24.dp, top = 4.dp)) {
        shown.forEach { child -> key(child.id) { NestedRow(child, parent, actions.onOpenAgent) } }
        if (children.size > NESTED_CAP) {
            TextButton(onClick = { actions.onToggleNested(parent.id) }, modifier = Modifier.testTag("S10.c2.more")) {
                Text(if (expanded) stringResource(R.string.meta_agents_show_less) else stringResource(R.string.meta_agents_show_all, children.size))
            }
        }
    }
}

@Composable
private fun NestedRow(child: AgentNodeDto, parent: AgentNodeDto, onOpen: (AgentNodeDto) -> Unit) {
    val res = LocalResources.current
    val name = agentAccessibleName(res, child, parent.modelLabel)
    Row(
        Modifier.fillMaxWidth().heightIn(min = 48.dp)
            .clickable(role = Role.Button) { onOpen(child) }
            .padding(horizontal = 8.dp, vertical = 6.dp)
            .semantics(mergeDescendants = true) { contentDescription = name }
            .testTag("S10.c2"),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        ModeTile(child, 22.dp, MaterialTheme.colorScheme.surfaceContainerLow)
        Column(Modifier.weight(1f)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    agentDisplayTitle(res, child.title, child.agentMode),
                    style = MaterialTheme.typography.bodyMedium,
                    fontWeight = FontWeight.Medium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f, fill = false),
                )
                if (child.subagentId > 0) MonoChip("#${child.subagentId}")
            }
            Text(
                metaLineText(child, child.activity?.takeIf { it.isNotBlank() }?.trim()),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            if (showNestedModelLabel(child.modelLabel, parent.modelLabel)) {
                Text(
                    child.modelLabel.orEmpty(),
                    style = MaterialTheme.typography.labelSmall.merge(DysonMono),
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
    }
}

// ---- S10.d plans ----

@Composable
private fun planStatusText(status: String): String = when (status) {
    "Draft" -> stringResource(R.string.meta_plan_status_draft)
    "Building" -> stringResource(R.string.meta_plan_status_building)
    "Completed" -> stringResource(R.string.meta_plan_status_completed)
    "Stale" -> stringResource(R.string.meta_plan_status_stale)
    else -> status // unknown values render raw
}

@Composable
private fun PlansList(plans: List<PlanDto>, actions: MetaPanelActions) {
    val (active, archived) = remember(plans) { splitPlans(plans) }
    var showArchived by rememberSaveable { mutableStateOf(false) }
    val archivedState = stringResource(if (showArchived) R.string.meta_panel_state_open else R.string.meta_panel_state_closed)
    LazyColumn(Modifier.fillMaxSize().testTag("S10.d")) {
        items(active, key = { it.id }) { PlanRow(it, actions.onOpenPlan) }
        if (archived.isNotEmpty()) {
            item(key = "archived-header") {
                Row(
                    Modifier.fillMaxWidth().heightIn(min = 48.dp)
                        .semantics { stateDescription = archivedState }
                        .clickable(role = Role.Button) { showArchived = !showArchived }
                        .padding(horizontal = 16.dp)
                        .testTag("S10.d.archived"),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Icon(if (showArchived) Icons.Rounded.KeyboardArrowDown else Icons.Rounded.KeyboardArrowRight, contentDescription = null)
                    Text(stringResource(R.string.meta_plans_archived, archived.size), style = MaterialTheme.typography.titleSmall)
                }
            }
            if (showArchived) items(archived, key = { it.id }) { PlanRow(it, actions.onOpenPlan) }
        }
    }
}

// ---- S10.g questions ----

/** The collapsed preview renders at most this much of the (full, uncapped) message. */
private const val PREVIEW_CHARS = 400

@Composable
private fun QuestionsList(questions: List<PendingQuestionDto>, state: MetaPanelUiState, actions: MetaPanelActions) {
    LazyColumn(Modifier.fillMaxSize().testTag("S10.g")) {
        items(questions, key = { it.question.id }) { row ->
            val id = row.question.id
            QuestionRow(row, id == state.expandedQuestion, id in state.questionSubmitting, id in state.questionErrors, actions)
        }
    }
}

/** Title, preview and age; a tap swaps the row for the S7 [QuestionCard] (the same answer UI as in the chat) plus Show in chat. */
@Composable
private fun QuestionRow(row: PendingQuestionDto, expanded: Boolean, submitting: Boolean, hasError: Boolean, actions: MetaPanelActions) {
    val id = row.question.id
    val expandedState = stringResource(if (expanded) R.string.meta_panel_state_open else R.string.meta_panel_state_closed)
    Column(Modifier.fillMaxWidth().testTag("S10.g.row")) {
        Column(
            Modifier.fillMaxWidth().heightIn(min = 56.dp)
                .semantics { stateDescription = expandedState }
                .clickable(role = Role.Button) { actions.onToggleQuestion(id) }
                .padding(horizontal = 16.dp, vertical = 8.dp),
        ) {
            Text(row.question.question, style = MaterialTheme.typography.bodyLarge, maxLines = 2, overflow = TextOverflow.Ellipsis)
            // Collapsed: a 2-line preview; expanded: the full message as markdown below.
            if (!expanded && row.message.isNotBlank() && row.message != row.question.question) {
                Text(row.message.take(PREVIEW_CHARS), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 2, overflow = TextOverflow.Ellipsis)
            }
            relativeTimeText(row.postedUtc)?.let {
                Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1)
            }
        }
        if (expanded) {
            if (row.message.isNotBlank() && row.message != row.question.question) {
                SelectionContainer {
                    LocalMarkdownRenderer.current(row.message, Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp).testTag("S10.g.message"))
                }
            }
            QuestionCard(row.question, submitting, hasError, primary = true, onSubmit = { selected, custom -> actions.onAnswerQuestion(id, selected, custom) })
            TextButton(onClick = { actions.onShowQuestionInChat(row.turnId) }, modifier = Modifier.padding(horizontal = 8.dp).testTag("S10.g.chat")) {
                Text(stringResource(R.string.meta_question_show_in_chat))
            }
        }
    }
}

@Composable
private fun PlanRow(plan: PlanDto, onOpen: (PlanDto) -> Unit) {
    val status = planStatusText(plan.status)
    val support = listOfNotNull(status, relativeTimeText(plan.updatedUtc)).joinToString(" · ")
    Row(
        Modifier.fillMaxWidth().heightIn(min = 56.dp)
            .clickable(role = Role.Button) { onOpen(plan) }
            .padding(horizontal = 16.dp, vertical = 8.dp)
            .testTag("S10.d.row"),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Box(Modifier.size(24.dp), contentAlignment = Alignment.Center) {
            when (plan.status) {
                "Building" -> Spinner()
                "Completed" -> Icon(Icons.Rounded.Check, contentDescription = null, tint = LocalDysonColors.current.success)
                "Stale" -> Icon(Icons.Rounded.Warning, contentDescription = null, tint = LocalDysonColors.current.warning)
                else -> Box(Modifier.size(8.dp).background(MaterialTheme.colorScheme.outline, CircleShape))
            }
        }
        Column(Modifier.weight(1f)) {
            Text(
                plan.title.ifBlank { stringResource(R.string.meta_plans_untitled) },
                style = MaterialTheme.typography.bodyLarge,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis,
            )
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                PlanIdChip(plan.id)
                Text(support, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }
    }
}

/** The `#id` pill of a plan (S10.d row, S10.f header); read as "Plan {id}". */
@Composable
private fun PlanIdChip(id: Long) {
    val description = stringResource(R.string.meta_plan_id, id)
    MonoChip("#$id", Modifier.semantics { contentDescription = description }.testTag("S10.plan.id"))
}

// ---- S10.f plan body ----

private const val PlanCommentMenuKey = "dyson.plan.comment"

/**
 * S10.f: the plan body (selectable, S10.f1) plus the comment batch: header buttons, pending list (S10.f3), the editor dialog (S10.f2)
 * and the Send bar. [items] are this plan's pending comments; [commentsEnabled] is false when nothing can be sent.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun PlanSheet(sheet: PlanSheetState, items: List<PlanCommentItem>, commentsEnabled: Boolean, buildShown: Boolean, actions: MetaPanelActions) {
    val ui = sheet.comments
    val target = CommentTarget.Plan(sheet.planId)
    val selection = rememberSelectionState()
    val snackbar = remember { SnackbarHostState() }
    val sentMessage = stringResource(R.string.plan_comment_sent)
    val buildSentMessage = stringResource(R.string.plan_build_sent)
    var shownBuildNotice by rememberSaveable(sheet.planId) { mutableIntStateOf(sheet.buildNotice) }
    LaunchedEffect(sheet.buildNotice) {
        if (sheet.buildNotice > shownBuildNotice) {
            shownBuildNotice = sheet.buildNotice
            snackbar.showSnackbar(buildSentMessage)
        }
    }
    // The body scrolls under the floating Build button; its measured height (grows with font scale) is the body's bottom padding.
    var buildHeight by remember { mutableIntStateOf(0) }
    val bodyBottom = if (buildShown) with(LocalDensity.current) { buildHeight.toDp() } + 16.dp else 16.dp
    // A successful send clears the selection and confirms once: the last shown notice is saved, so rotation or coming back to the
    // route does not replay it.
    var shownNotice by rememberSaveable(sheet.planId) { mutableIntStateOf(ui.sentNotice) }
    LaunchedEffect(ui.sentNotice) {
        if (ui.sentNotice > shownNotice) {
            shownNotice = ui.sentNotice
            selection.clear()
            snackbar.showSnackbar(sentMessage)
        }
    }
    ModalBottomSheet(
        onDismissRequest = actions.onDismissPlan,
        sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
    ) {
        Column(Modifier.fillMaxWidth().testTag("S10.f")) {
            Row(Modifier.fillMaxWidth().padding(start = 16.dp, end = 4.dp), verticalAlignment = Alignment.CenterVertically) {
                PlanIdChip(sheet.planId)
                Spacer(Modifier.width(8.dp))
                Text(
                    sheet.title.ifBlank { stringResource(R.string.meta_plans_untitled) },
                    style = MaterialTheme.typography.titleMedium,
                    modifier = Modifier.weight(1f).semantics { heading() },
                )
                if (commentsEnabled) {
                    IconButton(onClick = actions.onCommentHeader, enabled = !ui.sending, modifier = Modifier.testTag("S10.f.comment")) {
                        Icon(Icons.Rounded.Create, contentDescription = stringResource(R.string.plan_comment_title))
                    }
                    if (items.isNotEmpty()) {
                        val pendingState = stringResource(if (ui.showPending) R.string.meta_panel_state_open else R.string.meta_panel_state_closed)
                        IconButton(
                            onClick = { actions.onPendingToggle(target) },
                            enabled = !ui.sending,
                            modifier = Modifier.testTag("S10.f.pending").semantics { stateDescription = pendingState },
                        ) {
                            BadgedBox(badge = { Badge(Modifier.clearAndSetSemantics {}) { Text(items.size.toString()) } }) {
                                Icon(Icons.Rounded.List, contentDescription = stringResource(R.string.plan_comment_pending, items.size))
                            }
                        }
                    }
                }
            }
            if (commentsEnabled && ui.showPending && items.isNotEmpty()) PendingComments(target, items, ui.sending, actions)
            when (val body = sheet.body) {
                Loadable.Loading -> Box(Modifier.fillMaxWidth().height(160.dp)) { CenteredLoading() }
                Loadable.Failed -> ErrorRow(stringResource(R.string.meta_plan_load_error), actions.onRetryPlan)
                is Loadable.Ready -> {
                    val commentLabel = stringResource(R.string.plan_comment_action)
                    val canComment = commentsEnabled && !ui.sending
                    Box(Modifier.fillMaxWidth().weight(1f, fill = false)) {
                    Box(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(start = 16.dp, top = 16.dp, end = 16.dp, bottom = bodyBottom).testTag("S10.f.body")) {
                        // Copy and Select all stay; Comment is appended after them (blank selection or no send path: no item).
                        SelectionContainer(
                            state = selection,
                            modifier = Modifier.appendTextContextMenuComponents {
                                if (canComment && selection.selectedTexts.any { it.text.isNotBlank() }) {
                                    separator()
                                    item(key = PlanCommentMenuKey, label = commentLabel) {
                                        actions.onCommentStart(target, selection.selectedTexts.joinToString("\n") { it.text }, null, false)
                                        close()
                                    }
                                }
                            },
                        ) { LocalMarkdownRenderer.current(body.value, Modifier) }
                    }
                    if (buildShown) {
                        PlanBuildButton(sheet.build, actions.onBuildPlan, Modifier.align(Alignment.BottomCenter).onSizeChanged { buildHeight = it.height })
                    }
                    }
                }
            }
            if (commentsEnabled && items.isNotEmpty()) {
                if (ui.sendError) {
                    Text(
                        stringResource(R.string.plan_comment_error),
                        style = MaterialTheme.typography.bodyMedium,
                        color = MaterialTheme.colorScheme.error,
                        modifier = Modifier.padding(horizontal = 16.dp).semantics { liveRegion = LiveRegionMode.Polite }.testTag("S10.f.error"),
                    )
                }
                Button(
                    onClick = { actions.onCommentsSend(target) },
                    enabled = !ui.sending,
                    modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp).padding(horizontal = 16.dp, vertical = 8.dp).testTag("S10.f.send"),
                ) {
                    if (ui.sending) {
                        Spinner()
                        Spacer(Modifier.width(8.dp))
                    }
                    Text(stringResource(R.string.plan_comment_send, items.size))
                }
            }
            SnackbarHost(snackbar, Modifier.padding(horizontal = 8.dp))
        }
    }
    ui.editor?.let { editor ->
        PlanCommentDialog(
            editor = editor,
            title = stringResource(R.string.plan_comment_title),
            tooLong = planCommentTooLong(sheet.planId, sheet.title, items, editor),
            onChange = { actions.onEditorChange(target, it) },
            onCancel = { actions.onEditorCancel(target) },
            onAdd = { actions.onEditorAdd(target) },
        )
    }
    if (ui.confirmDiscard) DiscardCommentsDialog(target, items.size, actions)
}

/**
 * F55 / S10.f4: the floating Build pill over the bottom of the plan body (the sheet's content insets already keep it above the navigation
 * bar and the keyboard). Sending: spinner, disabled. Requested: check, disabled until the plan turns Building and the rule hides it.
 * Failed: `plan_build_error` above the pill, which retries.
 */
@Composable
private fun PlanBuildButton(build: PlanBuild, onBuild: () -> Unit, modifier: Modifier = Modifier) {
    Column(modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 12.dp), horizontalAlignment = Alignment.CenterHorizontally) {
        if (build == PlanBuild.Failed) {
            Surface(
                color = MaterialTheme.colorScheme.errorContainer,
                shape = RoundedCornerShape(12.dp),
                modifier = Modifier.padding(bottom = 8.dp).semantics { liveRegion = LiveRegionMode.Polite }.testTag("S10.f4.error"),
            ) {
                Text(
                    stringResource(R.string.plan_build_error),
                    style = MaterialTheme.typography.bodyMedium,
                    color = MaterialTheme.colorScheme.onErrorContainer,
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                )
            }
        }
        val busy = build == PlanBuild.Sending || build == PlanBuild.Requested
        val label = stringResource(if (build == PlanBuild.Requested) R.string.plan_build_requested else R.string.plan_build)
        val sendingState = stringResource(R.string.conv_sending)
        Button(
            onClick = onBuild,
            enabled = !busy,
            shape = CircleShape,
            // Opaque while disabled too: the pill floats over the body, and the default disabled container is translucent.
            colors = ButtonDefaults.buttonColors(
                disabledContainerColor = MaterialTheme.colorScheme.surfaceContainerHighest,
                disabledContentColor = MaterialTheme.colorScheme.onSurfaceVariant,
            ),
            elevation = ButtonDefaults.elevatedButtonElevation(defaultElevation = 6.dp, disabledElevation = 6.dp),
            contentPadding = PaddingValues(horizontal = 24.dp, vertical = 12.dp),
            modifier = Modifier.widthIn(max = 480.dp).fillMaxWidth().heightIn(min = 56.dp)
                .semantics { if (build == PlanBuild.Sending) stateDescription = sendingState }
                .testTag("S10.f4.build"),
        ) {
            when (build) {
                PlanBuild.Sending -> CircularProgressIndicator(Modifier.size(20.dp).clearAndSetSemantics {}, strokeWidth = 2.dp, color = LocalContentColor.current)
                PlanBuild.Requested -> Icon(Icons.Rounded.Check, contentDescription = null)
                else -> Icon(Icons.Rounded.Build, contentDescription = null)
            }
            Spacer(Modifier.width(8.dp))
            Text(label, style = MaterialTheme.typography.labelLarge)
        }
    }
}

/** S10.f3 discard confirmation, shared by the plan sheet and the chat batch. */
@Composable
private fun DiscardCommentsDialog(target: CommentTarget, count: Int, actions: MetaPanelActions) {
    AlertDialog(
        onDismissRequest = { actions.onDiscardCancel(target) },
        title = { Text(stringResource(R.string.plan_comment_discard_title, count)) },
        confirmButton = {
            TextButton(onClick = { actions.onDiscardConfirm(target) }, modifier = Modifier.testTag("S10.f3.discard.confirm")) {
                Text(stringResource(R.string.plan_comment_discard_confirm))
            }
        },
        dismissButton = {
            TextButton(onClick = { actions.onDiscardCancel(target) }, modifier = Modifier.testTag("S10.f3.discard.cancel")) {
                Text(stringResource(R.string.common_cancel))
            }
        },
        modifier = Modifier.testTag("S10.f3.discard.dialog"),
    )
}

/**
 * S10.f3 / S6.j: one row per pending comment (excerpt, text, Edit, Remove) and Discard all. Capped in height so the body stays reachable.
 * A chat comment (it has a turn id) also shows who wrote the quoted bubble.
 */
@Composable
internal fun PendingComments(target: CommentTarget, items: List<PlanCommentItem>, sending: Boolean, actions: MetaPanelActions) {
    Column(Modifier.fillMaxWidth().testTag("S10.f3")) {
        Column(Modifier.heightIn(max = 240.dp).verticalScroll(rememberScrollState())) {
            items.forEach { item ->
                key(item.id) {
                    Row(
                        Modifier.fillMaxWidth().heightIn(min = 56.dp).padding(start = 16.dp, end = 4.dp, top = 4.dp, bottom = 4.dp).testTag("S10.f3.row"),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Column(Modifier.weight(1f)) {
                            if (item.turnId != null) {
                                Text(
                                    stringResource(if (item.fromAgent) R.string.chat_comment_from_agent else R.string.chat_comment_from_user),
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.primary,
                                    modifier = Modifier.testTag("S10.f3.from"),
                                )
                            }
                            Text(
                                item.excerpt,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 2,
                                overflow = TextOverflow.Ellipsis,
                            )
                            Text(item.text, style = MaterialTheme.typography.bodyMedium, maxLines = 3, overflow = TextOverflow.Ellipsis)
                        }
                        IconButton(onClick = { actions.onCommentEdit(target, item.id) }, enabled = !sending, modifier = Modifier.testTag("S10.f3.edit")) {
                            Icon(Icons.Rounded.Edit, contentDescription = stringResource(R.string.plan_comment_edit))
                        }
                        IconButton(onClick = { actions.onCommentRemove(target, item.id) }, enabled = !sending, modifier = Modifier.testTag("S10.f3.remove")) {
                            Icon(Icons.Rounded.Delete, contentDescription = stringResource(R.string.plan_comment_remove))
                        }
                    }
                }
            }
        }
        TextButton(
            onClick = { actions.onDiscardRequest(target) },
            enabled = !sending,
            modifier = Modifier.padding(horizontal = 8.dp).heightIn(min = 48.dp).testTag("S10.f3.discard"),
        ) { Text(stringResource(R.string.plan_comment_discard)) }
    }
}

// ---- S6 Meta chat comments (plan 459): floating bubble S6.i / S6.j, editor (S10.f2 reused), discard dialog ----

/** The session id is a 36-char D GUID; the editor only needs the message length, the ViewModel re-checks with the real id on Add. */
private const val SESSION_ID_PLACEHOLDER = "00000000-0000-0000-0000-000000000000"

/**
 * S6.i / S6.j: the floating comments bubble at the bottom-left of the feed (call it inside the feed's Box, which ends above the composer
 * and so follows the keyboard). Absent at 0 comments or without a send path. Collapsed: a pill with the count and a Send icon (S6.i).
 * Expanded (`showPending`): the pill grows upward into the pending list card with Discard and Send (S6.j); the toggle, a tap outside
 * the card or Back collapses it. The end padding keeps it clear of the jump-to-latest button (S6.e) at the bottom-right.
 */
@Composable
internal fun ChatCommentsBubble(meta: MetaPanelUi, modifier: Modifier = Modifier) {
    val target = CommentTarget.Session
    val items = meta.state.commentDrafts[target].orEmpty()
    val ui = meta.state.chatComments
    val actions = meta.actions
    val reduceMotion = rememberReduceMotion()
    // The exit animation keeps showing the last batch, so the fading bubble never reads "0".
    val kept = remember { arrayOf(items) }
    if (items.isNotEmpty()) kept[0] = items
    val shown = meta.state.commentsEnabled && items.isNotEmpty()
    val expanded = shown && ui.showPending
    BackHandler(enabled = expanded) { actions.onPendingToggle(target) }
    BoxWithConstraints(modifier.fillMaxSize()) {
        if (expanded) {
            // Tap outside collapses; hidden from TalkBack (the toggle and Back cover it) and it does not block the feed when collapsed.
            Box(
                Modifier.fillMaxSize().clickable(interactionSource = null, indication = null) { actions.onPendingToggle(target) }.clearAndSetSemantics {},
            )
        }
        AnimatedVisibility(
            visible = shown,
            modifier = Modifier.align(Alignment.BottomStart).padding(start = 12.dp, end = 72.dp, bottom = 12.dp),
            enter = if (reduceMotion) EnterTransition.None else fadeIn() + scaleIn(transformOrigin = TransformOrigin(0f, 1f), initialScale = 0.8f),
            exit = if (reduceMotion) ExitTransition.None else fadeOut() + scaleOut(transformOrigin = TransformOrigin(0f, 1f), targetScale = 0.8f),
        ) {
            ChatCommentsCard(kept[0], ui, expanded, maxCardHeight = maxHeight / 2, reduceMotion = reduceMotion, actions = actions)
        }
    }
}

@Composable
private fun ChatCommentsCard(items: List<PlanCommentItem>, ui: CommentUi, expanded: Boolean, maxCardHeight: Dp, reduceMotion: Boolean, actions: MetaPanelActions) {
    val target = CommentTarget.Session
    val count = items.size
    val toggleLabel = stringResource(if (expanded) R.string.chat_comment_bubble_collapse else R.string.chat_comment_bubble_expand, count)
    val toggleState = stringResource(if (expanded) R.string.meta_panel_state_open else R.string.meta_panel_state_closed)
    Surface(
        shape = RoundedCornerShape(24.dp),
        color = MaterialTheme.colorScheme.secondaryContainer,
        contentColor = MaterialTheme.colorScheme.onSecondaryContainer,
        tonalElevation = 3.dp,
        shadowElevation = 6.dp,
        modifier = if (expanded) Modifier.fillMaxWidth().testTag("S6.j") else Modifier,
    ) {
        Column(if (reduceMotion) Modifier else Modifier.animateContentSize()) {
            if (expanded) {
                Column(Modifier.fillMaxWidth().heightIn(max = maxCardHeight - 56.dp).verticalScroll(rememberScrollState())) {
                    PendingComments(target, items, ui.sending, actions)
                }
            }
            if (ui.sendError) {
                Text(
                    stringResource(R.string.plan_comment_error),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.error,
                    modifier = Modifier.widthIn(max = 280.dp).padding(horizontal = 16.dp, vertical = 4.dp).semantics { liveRegion = LiveRegionMode.Polite }.testTag("S6.j.error"),
                )
            }
            Row(verticalAlignment = Alignment.CenterVertically) {
                Row(
                    Modifier
                        .then(if (expanded) Modifier.weight(1f) else Modifier)
                        .heightIn(min = 48.dp)
                        .clickable(role = Role.Button) { actions.onPendingToggle(target) }
                        .padding(start = 16.dp, end = 8.dp)
                        .semantics { contentDescription = toggleLabel; stateDescription = toggleState }
                        .testTag("S6.i"),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Icon(Icons.Rounded.Create, contentDescription = null, modifier = Modifier.size(20.dp))
                    Spacer(Modifier.width(8.dp))
                    Text(count.toString(), style = MaterialTheme.typography.labelLarge, modifier = Modifier.clearAndSetSemantics {})
                    if (expanded) {
                        Spacer(Modifier.weight(1f))
                        Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = null)
                    }
                }
                if (expanded) {
                    Button(
                        onClick = { actions.onCommentsSend(target) },
                        enabled = !ui.sending,
                        modifier = Modifier.heightIn(min = 48.dp).padding(end = 4.dp).testTag("S6.j.send"),
                    ) {
                        if (ui.sending) {
                            Spinner()
                            Spacer(Modifier.width(8.dp))
                        }
                        Text(stringResource(R.string.plan_comment_send, count))
                    }
                } else {
                    IconButton(onClick = { actions.onCommentsSend(target) }, enabled = !ui.sending, modifier = Modifier.testTag("S6.i.send")) {
                        if (ui.sending) Spinner()
                        else Icon(Icons.AutoMirrored.Rounded.Send, contentDescription = stringResource(R.string.plan_comment_send, count))
                    }
                }
            }
        }
    }
}

/**
 * The windows of the chat batch: the editor and the discard confirmation (the list is the S6.j bubble). [snackbar] is the host the Feed shows
 * (TopCenter), so the success confirmation never covers the composer or the jump button; it is shown once per send.
 */
@Composable
internal fun ChatComments(meta: MetaPanelUi, snackbar: SnackbarHostState) {
    if (!meta.state.commentsEnabled) return
    val ui = meta.state.chatComments
    val actions = meta.actions
    val target = CommentTarget.Session
    val items = meta.state.commentDrafts[target].orEmpty()
    val sentMessage = stringResource(R.string.plan_comment_sent)
    // Saved so rotation or coming back to the route does not replay the notice.
    var shownNotice by rememberSaveable { mutableIntStateOf(ui.sentNotice) }
    LaunchedEffect(ui.sentNotice) {
        if (ui.sentNotice > shownNotice) {
            shownNotice = ui.sentNotice
            snackbar.showSnackbar(sentMessage)
        }
    }
    ui.editor?.let { editor ->
        PlanCommentDialog(
            editor = editor,
            title = stringResource(R.string.chat_comment_title),
            tooLong = sessionCommentTooLong(SESSION_ID_PLACEHOLDER, items, editor),
            onChange = { actions.onEditorChange(target, it) },
            onCancel = { actions.onEditorCancel(target) },
            onAdd = { actions.onEditorAdd(target) },
        )
    }
    if (ui.confirmDiscard) DiscardCommentsDialog(target, items.size, actions)
}

/** S10.f2: the quote it is about, a focused multi-line field, Cancel and Add comment / Save. Adding does not send. [title] is the add title; editing shows the edit title. */
@Composable
internal fun PlanCommentDialog(editor: PlanCommentEditor, title: String, tooLong: Boolean, onChange: (String) -> Unit, onCancel: () -> Unit, onAdd: () -> Unit) {
    val focus = remember { FocusRequester() }
    LaunchedEffect(Unit) { runCatching { focus.requestFocus() } }
    val editing = editor.editingId != null
    AlertDialog(
        onDismissRequest = onCancel,
        title = { Text(if (editing) stringResource(R.string.plan_comment_edit_title) else title) },
        text = {
            Column(Modifier.testTag("S10.f2"), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    Text(stringResource(R.string.plan_comment_quote_label), style = MaterialTheme.typography.labelMedium)
                    Surface(color = MaterialTheme.colorScheme.surfaceContainerHigh, shape = MaterialTheme.shapes.small, modifier = Modifier.fillMaxWidth()) {
                        Text(
                            editor.quote,
                            style = MaterialTheme.typography.bodyMedium,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = 6,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.padding(12.dp).testTag("S10.f2.quote"),
                        )
                    }
                }
                OutlinedTextField(
                    value = editor.text,
                    onValueChange = onChange,
                    label = { Text(stringResource(R.string.plan_comment_field_label)) },
                    minLines = 3,
                    maxLines = 8,
                    isError = tooLong,
                    supportingText = if (tooLong) ({ Text(stringResource(R.string.plan_comment_too_long), Modifier.semantics { liveRegion = LiveRegionMode.Polite }) }) else null,
                    modifier = Modifier.fillMaxWidth().focusRequester(focus).testTag("S10.f2.field"),
                )
            }
        },
        confirmButton = {
            Button(onClick = onAdd, enabled = editor.text.isNotBlank() && !tooLong, modifier = Modifier.testTag("S10.f2.add")) {
                Text(stringResource(if (editing) R.string.plan_comment_save else R.string.plan_comment_add))
            }
        },
        dismissButton = {
            TextButton(onClick = onCancel, modifier = Modifier.testTag("S10.f2.cancel")) { Text(stringResource(R.string.common_cancel)) }
        },
    )
}
