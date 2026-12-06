package com.entitysystems.dyson.remote.conversation

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBars
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Build
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material.icons.rounded.CheckCircle
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.KeyboardArrowRight
import androidx.compose.material.icons.rounded.KeyboardArrowUp
import androidx.compose.material.icons.rounded.Search
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material.icons.rounded.Warning
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DrawerValue
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.ModalDrawerSheet
import androidx.compose.material3.ModalNavigationDrawer
import androidx.compose.material3.PrimaryTabRow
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
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalLayoutDirection
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.LayoutDirection
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.shape.RoundedCornerShape
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.PlanDto
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.EmptyState
import com.entitysystems.dyson.remote.ui.common.ErrorRow
import com.entitysystems.dyson.remote.ui.theme.DysonMono
import com.entitysystems.dyson.remote.ui.theme.LocalDysonColors
import com.entitysystems.dyson.remote.workdirs.relativeTimeText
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

/** Port of the desktop NestedStatusText: the latest step while running, otherwise the status name. */
internal fun nestedStatusText(step: String?, status: String, running: Boolean): String =
    if (running && !step.isNullOrBlank()) step else status

/** The nested model label is shown only when it differs from the parent's (desktop ShowNestedModelLabel). */
internal fun showNestedModelLabel(child: AgentNodeDto, parent: AgentNodeDto): Boolean =
    !child.modelLabel.isNullOrBlank() && child.modelLabel != parent.modelLabel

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
            }
        }
    }
    state.planSheet?.let { PlanSheet(it, actions) }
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

@Composable
private fun statusColor(status: String): Color = when (status) {
    "Active" -> LocalDysonColors.current.success
    "Blocked" -> LocalDysonColors.current.warning
    "Failed" -> MaterialTheme.colorScheme.error
    else -> MaterialTheme.colorScheme.outline
}

internal fun kindIcon(kind: AgentKind): ImageVector = when (kind) {
    AgentKind.Drone -> Icons.Rounded.Build
    AgentKind.Explore -> Icons.Rounded.Search
    AgentKind.Review -> Icons.Rounded.CheckCircle
    AgentKind.Other -> Icons.Rounded.Settings
}

/** Mode icon with a status dot; the dot carries the status as its state description (color is never the only signal: the status is also text elsewhere). */
@Composable
private fun ModeIcon(agent: AgentNodeDto, size: androidx.compose.ui.unit.Dp) {
    Box(Modifier.size(size + 6.dp)) {
        Icon(kindIcon(agentKind(agent.agentMode)), contentDescription = null, modifier = Modifier.align(Alignment.Center).size(size), tint = MaterialTheme.colorScheme.onSurfaceVariant)
        Box(
            Modifier.size(10.dp).align(Alignment.BottomEnd)
                .semantics { stateDescription = agent.status }
                .background(statusColor(agent.status), CircleShape)
                .border(1.dp, MaterialTheme.colorScheme.surfaceContainer, CircleShape),
        )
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
        Surface(
            onClick = { actions.onOpenAgent(agent) },
            shape = MaterialTheme.shapes.medium,
            color = MaterialTheme.colorScheme.surfaceContainer,
            modifier = Modifier.fillMaxWidth().testTag("S10.c1"),
        ) {
            Row(Modifier.height(IntrinsicSize.Min)) {
                if (agent.isRunning) Box(Modifier.width(3.dp).fillMaxHeight().background(MaterialTheme.colorScheme.primary))
                Column(Modifier.weight(1f).padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        ModeIcon(agent, 22.dp)
                        Text(
                            agent.title?.takeIf { it.isNotBlank() } ?: agent.agentMode,
                            style = MaterialTheme.typography.titleSmall,
                            fontWeight = FontWeight.Bold,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f),
                        )
                        MonoChip("#${agent.subagentId}")
                        if (agent.isRunning) Spinner()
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
                    agent.activity?.takeIf { it.isNotBlank() }?.let {
                        Text(
                            it,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            maxLines = if (activityExpanded) 3 else 1,
                            overflow = TextOverflow.Ellipsis,
                        )
                    }
                    val total = agent.todoTotal?.takeIf { it > 0 }
                    if (!agent.modelLabel.isNullOrBlank() || total != null) {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            agent.modelLabel?.takeIf { it.isNotBlank() }?.let {
                                Text(
                                    it,
                                    style = MaterialTheme.typography.labelSmall.merge(DysonMono),
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis,
                                    modifier = Modifier.weight(1f, fill = false),
                                )
                            }
                            if (total != null) MonoChip(stringResource(R.string.meta_agents_todos, agent.todoDone ?: 0, total))
                        }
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
    Row(
        Modifier.fillMaxWidth().heightIn(min = 48.dp)
            .clickable(role = Role.Button) { onOpen(child) }
            .padding(horizontal = 8.dp, vertical = 6.dp)
            .semantics(mergeDescendants = true) {}
            .testTag("S10.c2"),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        ModeIcon(child, 18.dp)
        Column(Modifier.weight(1f)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    child.title?.takeIf { it.isNotBlank() } ?: child.agentMode,
                    style = MaterialTheme.typography.bodyMedium,
                    fontWeight = FontWeight.Medium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f, fill = false),
                )
                MonoChip("#${child.subagentId}")
            }
            Text(
                child.agentMode + " · " + nestedStatusText(child.activity, child.status, child.isRunning),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
            )
            if (showNestedModelLabel(child, parent)) {
                Text(
                    child.modelLabel.orEmpty(),
                    style = MaterialTheme.typography.labelSmall.merge(DysonMono),
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        }
        if (child.isRunning) Spinner()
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

@Composable
private fun PlanRow(plan: PlanDto, onOpen: (PlanDto) -> Unit) {
    val status = planStatusText(plan.status)
    val support = listOfNotNull("#${plan.id}", status, relativeTimeText(plan.updatedUtc)).joinToString(" · ")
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
            Text(support, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
    }
}

// ---- S10.f plan body ----

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun PlanSheet(sheet: PlanSheetState, actions: MetaPanelActions) {
    ModalBottomSheet(
        onDismissRequest = actions.onDismissPlan,
        sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
    ) {
        Column(Modifier.fillMaxWidth().testTag("S10.f")) {
            Text(
                sheet.title.ifBlank { stringResource(R.string.meta_plans_untitled) },
                style = MaterialTheme.typography.titleMedium,
                modifier = Modifier.padding(horizontal = 16.dp).semantics { heading() },
            )
            when (val body = sheet.body) {
                Loadable.Loading -> Box(Modifier.fillMaxWidth().height(160.dp)) { CenteredLoading() }
                Loadable.Failed -> ErrorRow(stringResource(R.string.meta_plan_load_error), actions.onRetryPlan)
                is Loadable.Ready -> Box(Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(16.dp)) {
                    LocalMarkdownRenderer.current(body.value, Modifier)
                }
            }
        }
    }
}
