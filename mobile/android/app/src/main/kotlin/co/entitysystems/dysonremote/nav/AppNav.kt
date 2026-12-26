package co.entitysystems.dysonremote.nav

import android.content.ActivityNotFoundException
import android.content.Intent
import android.os.SystemClock
import androidx.activity.compose.BackHandler
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.remember
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.core.net.toUri
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.createSavedStateHandle
import androidx.lifecycle.viewmodel.compose.viewModel
import androidx.lifecycle.viewmodel.initializer
import androidx.lifecycle.viewmodel.navigation3.rememberViewModelStoreNavEntryDecorator
import androidx.lifecycle.viewmodel.viewModelFactory
import androidx.navigation3.runtime.NavBackStack
import androidx.navigation3.runtime.NavKey
import androidx.navigation3.runtime.entryProvider
import androidx.navigation3.runtime.rememberNavBackStack
import androidx.navigation3.runtime.rememberSaveableStateHolderNavEntryDecorator
import androidx.navigation3.ui.NavDisplay
import co.entitysystems.dysonremote.AppContainer
import co.entitysystems.dysonremote.BuildConfig
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.a2ui.A2uiAppMediaHooks
import co.entitysystems.dysonremote.a2ui.A2uiContext
import co.entitysystems.dysonremote.conversation.A2UI_NOT_CONNECTED
import co.entitysystems.dysonremote.conversation.A2UI_UNAVAILABLE
import co.entitysystems.dysonremote.conversation.Loadable
import co.entitysystems.dysonremote.conversation.a2uiBinding
import co.entitysystems.dysonremote.conversation.a2uiFuncHandler
import co.entitysystems.dysonremote.conversation.ConversationScreen
import co.entitysystems.dysonremote.conversation.ConversationViewModel
import co.entitysystems.dysonremote.conversation.MetaHudDrawer
import co.entitysystems.dysonremote.conversation.MetaPanelUi
import co.entitysystems.dysonremote.conversation.MetaPanelViewModel
import co.entitysystems.dysonremote.conversation.actions
import co.entitysystems.dysonremote.conversation.agentLogTitle
import co.entitysystems.dysonremote.conversation.asMetaPanelHub
import co.entitysystems.dysonremote.conversation.conversationTitleText
import co.entitysystems.dysonremote.conversation.asConversationHub
import co.entitysystems.dysonremote.discovery.AboutSheet
import co.entitysystems.dysonremote.discovery.BlockedScreen
import co.entitysystems.dysonremote.discovery.HostsScreen
import co.entitysystems.dysonremote.discovery.HostsViewModel
import co.entitysystems.dysonremote.discovery.ManualHostSheet
import co.entitysystems.dysonremote.discovery.ManualHostViewModel
import co.entitysystems.dysonremote.events.ConnectionEvent
import co.entitysystems.dysonremote.files.FilesHost
import co.entitysystems.dysonremote.files.FilesViewModel
import co.entitysystems.dysonremote.files.FuncRoute
import co.entitysystems.dysonremote.files.MediaPlayerView
import co.entitysystems.dysonremote.files.WorkImageCache
import co.entitysystems.dysonremote.files.asFilesHub
import co.entitysystems.dysonremote.events.DisconnectReason
import co.entitysystems.dysonremote.events.MetaAgentsEvent
import co.entitysystems.dysonremote.events.NotificationEvent
import co.entitysystems.dysonremote.background.SessionRef
import co.entitysystems.dysonremote.workdirs.rememberNotifPrompt
import co.entitysystems.dysonremote.events.Topics
import co.entitysystems.dysonremote.hub.ConnState
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.hub.blockReason
import co.entitysystems.dysonremote.hub.toBanner
import co.entitysystems.dysonremote.pairing.PairingScreen
import co.entitysystems.dysonremote.pairing.PairingUiState
import co.entitysystems.dysonremote.pairing.PairingViewModel
import co.entitysystems.dysonremote.pairing.defaultDeviceName
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import co.entitysystems.dysonremote.protocol.SessionDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryDto
import co.entitysystems.dysonremote.sessions.SessionsScreen
import co.entitysystems.dysonremote.settings.SettingsRoute
import co.entitysystems.dysonremote.settings.SettingsViewModel
import co.entitysystems.dysonremote.sessions.SessionsViewModel
import co.entitysystems.dysonremote.storage.PairedHost
import co.entitysystems.dysonremote.ui.common.CenteredLoading
import co.entitysystems.dysonremote.workdirs.WorkDirsScreen
import co.entitysystems.dysonremote.workdirs.WorkDirsViewModel
import co.entitysystems.dysonremote.workdirs.sortWorkDirs
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull

/** Why S8 (Host blocked) is shown: S8.a revoked, S8.b identity changed, S8.c app or desktop too old. */
@Serializable
enum class BlockReason { Revoked, IdentityChanged, UpdateApp, UpdateDesktop }

/** Navigation 3 back stack keys (mobile/LAYOUT.md navigation graph). S2 Manual entry, S9 About and S12 Settings are sheets, not routes. */
@Serializable
sealed interface Route : NavKey {
    @Serializable data object Hosts : Route                                                 // S1
    @Serializable data class Pairing(val hostId: String) : Route                            // S3
    @Serializable data class WorkDirs(val hostId: String) : Route                           // S4
    @Serializable data class Sessions(val hostId: String, val workDirId: String) : Route    // S5
    /** [isMeta] is a hint set when the Meta root is opened from S4 / S11, so the S6.a menu button shows before the session row loads. */
    @Serializable data class Conversation(val hostId: String, val workDirId: String, val sessionId: String, val isMeta: Boolean = false) : Route // S6
    /** S6 read-only: an agent's session log opened from S10 ([title] is carried because a child is not in ListSessions). */
    @Serializable data class AgentLog(val hostId: String, val workDirId: String, val sessionId: String, val title: String) : Route // S6 read-only
    @Serializable data class Blocked(val hostId: String, val reason: BlockReason) : Route   // S8
}

/** Replaces the whole stack with [routes] (revoked / identity changed / api mismatch replace everything above S1). */
internal fun NavBackStack<NavKey>.resetTo(vararg routes: Route) {
    clear()
    addAll(routes)
}

/** Accepted pairing: S3 is replaced by S4. */
internal fun NavBackStack<NavKey>.replaceTop(route: Route) {
    if (isNotEmpty()) removeAt(lastIndex)
    add(route)
}

private const val RELEASES_URL = "https://github.com/EntitySystems/DysonHarness/releases"

@Composable
fun AppNav(container: AppContainer, modifier: Modifier = Modifier) {
    // Start route: [Hosts, WorkDirs(host)] when a paired host with a token exists (the most recently paired), else [Hosts].
    val start by produceState<Route?>(null, container) {
        val last = container.hostStore.hosts.first().filter { it.hasToken }.maxByOrNull { it.pairedUtc ?: "" }
        value = last?.let { Route.WorkDirs(it.id) } ?: Route.Hosts
    }
    val first = start ?: return CenteredLoading(modifier)
    val backStack = if (first is Route.WorkDirs) rememberNavBackStack(Route.Hosts, first) else rememberNavBackStack(Route.Hosts)
    // A tapped attention notification (Topics.Notifications). Meta-first deviation from plan 443: the stack resets to just that
    // conversation (back leaves the app, like opening a Meta root). Without a session id the host's S4 is the landing page. A
    // host other than the connected one needs no special case: its route points the hub at it (rememberHostConn).
    LaunchedEffect(container) {
        container.bus.subscribe(Topics.Notifications).collect { e ->
            when (e) {
                is NotificationEvent.Opened ->
                    if (e.sessionId != null && e.workDirId != null) backStack.resetTo(Route.Conversation(e.hostId, e.workDirId, e.sessionId))
                    else backStack.resetTo(Route.Hosts, Route.WorkDirs(e.hostId))
            }
        }
    }
    // The connection notification's Disconnect (D5): a still-composed S4-S6 would sit on an idle hub; S1 is the disconnected state.
    LaunchedEffect(container) {
        container.bus.subscribe(Topics.Connection).collect { e ->
            if (e is ConnectionEvent.UserDisconnect && e.reason == DisconnectReason.Notification) backStack.resetTo(Route.Hosts)
        }
    }
    NavDisplay(
        backStack = backStack,
        modifier = modifier,
        onBack = { backStack.removeLastOrNull() },
        entryDecorators = listOf(
            rememberSaveableStateHolderNavEntryDecorator(),
            rememberViewModelStoreNavEntryDecorator(),
        ),
        entryProvider = entryProvider {
            entry<Route.Hosts> { HostsRoute(container, backStack) }
            entry<Route.Pairing> { key -> PairingRoute(container, backStack, key.hostId) }
            entry<Route.WorkDirs> { key -> WorkDirsRoute(container, backStack, key.hostId) }
            entry<Route.Sessions> { key -> SessionsRoute(container, backStack, key) }
            entry<Route.Conversation> { key -> ConversationRoute(container, backStack, key.hostId, key.workDirId, key.sessionId, key.isMeta, readOnly = false, logTitle = null) }
            entry<Route.AgentLog> { key -> ConversationRoute(container, backStack, key.hostId, key.workDirId, key.sessionId, false, readOnly = true, logTitle = key.title) }
            entry<Route.Blocked> { key -> BlockedRoute(container, backStack, key) }
        },
    )
}

/** Connection of the active host on S4-S6: its name for the banner, its live state; points the hub at it, routes S8 blocks. */
private class HostConn(val hostName: String, val state: ConnState)

/**
 * One active host (Q15): sets the hub endpoint while an S4-S6 screen for [hostId] is shown. A forgotten host returns to S1;
 * a blocking state (revoked, identity changed, api mismatch) replaces everything above S1 with S8.
 */
@Composable
private fun rememberHostConn(container: AppContainer, backStack: NavBackStack<NavKey>, hostId: String): HostConn {
    val hosts by produceState<List<PairedHost>?>(null, container) { container.hostStore.hosts.collect { value = it } }
    val host = hosts?.firstOrNull { it.id == hostId }
    val endpoint = host?.endpoint
    val loaded = hosts != null
    LaunchedEffect(loaded, endpoint) {
        if (!loaded) return@LaunchedEffect
        if (endpoint == null) {
            container.hubManager.setEndpoint(null)
            backStack.resetTo(Route.Hosts)
            return@LaunchedEffect
        }
        container.hubManager.setEndpoint(endpoint)
        container.hubManager.state.collect { s ->
            s.blockReason()?.let { backStack.resetTo(Route.Hosts, Route.Blocked(hostId, it)) }
        }
    }
    val state by container.hubManager.state.collectAsStateWithLifecycle()
    return HostConn(host?.name.orEmpty(), state)
}

/** S4. A row opens the work directory's Meta root (C25) and resets the stack to it. */
@Composable
private fun WorkDirsRoute(container: AppContainer, backStack: NavBackStack<NavKey>, hostId: String) {
    val conn = rememberHostConn(container, backStack, hostId)
    val scope = rememberCoroutineScope()
    val opener = remember(container, hostId) {
        MetaOpener(scope, container.hub::openMetaSession, onUnsupported = { dir -> backStack.add(Route.Sessions(hostId, dir.id)) }) { dir, meta ->
            backStack.resetToMetaRoot(hostId, dir.id, meta.id)
        }
    }
    val vm: WorkDirsViewModel = viewModel(
        key = "wd-$hostId",
        factory = viewModelFactory {
            initializer { WorkDirsViewModel({ container.hub.listWorkDirectories() }, container.hubManager.state, container.hubManager.connectedEpoch) }
        },
    )
    val state by vm.state.collectAsStateWithLifecycle()
    WorkDirsScreen(
        hostName = conn.hostName,
        state = state,
        banner = conn.state.toBanner(conn.hostName),
        onRetryNow = container.hubManager::retryNow,
        onRefresh = vm::onRefresh,
        onOpen = opener::open,
        onSwitchHost = { backStack.resetTo(Route.Hosts) },
        openingId = opener.openingId,
        openFailed = opener.failed,
        notifPrompt = rememberNotifPrompt(container.settingsStore, connected = conn.state is ConnState.Connected),
    )
}

/** S5. The work directory name comes from a ListWorkDirectories lookup (the route only carries the id). */
@Composable
private fun SessionsRoute(container: AppContainer, backStack: NavBackStack<NavKey>, key: Route.Sessions) {
    val conn = rememberHostConn(container, backStack, key.hostId)
    val epoch by container.hubManager.connectedEpoch.collectAsStateWithLifecycle()
    val connected = conn.state is ConnState.Connected
    val dirName by produceState("", connected, epoch) {
        if (connected) (container.hub.listWorkDirectories() as? HubResult.Ok)?.value?.firstOrNull { it.id == key.workDirId }?.let { value = it.name }
    }
    val vm: SessionsViewModel = viewModel(
        key = "s-${key.workDirId}",
        factory = viewModelFactory {
            initializer { SessionsViewModel({ container.hub.listSessions(key.workDirId) }, container.hubManager.state, container.hubManager.connectedEpoch) }
        },
    )
    val state by vm.state.collectAsStateWithLifecycle()
    SessionsScreen(
        workDirName = dirName,
        state = state,
        banner = conn.state.toBanner(conn.hostName),
        onRetryNow = container.hubManager::retryNow,
        onRefresh = vm::onRefresh,
        // A Meta row is the work directory's root again: reset the stack to it (S6 shows the menu there).
        onOpen = { if (it.isMetaAgent) backStack.resetToMetaRoot(key.hostId, key.workDirId, it.id) else backStack.add(Route.Conversation(key.hostId, key.workDirId, it.id)) },
        onBack = { backStack.removeLastOrNull() },
    )
}

/**
 * S6 / S7 / S11. The session title comes from a ListSessions lookup (the route only carries the id). A Meta root shows the menu button
 * and the S11 work directory drawer; [readOnly] is an agent's session log opened from S10 (no composer, [logTitle] as the title).
 */
@Composable
private fun ConversationRoute(
    container: AppContainer,
    backStack: NavBackStack<NavKey>,
    hostId: String,
    workDirId: String,
    sessionId: String,
    metaHint: Boolean,
    readOnly: Boolean,
    logTitle: String?,
) {
    val conn = rememberHostConn(container, backStack, hostId)
    val connected = conn.state is ConnState.Connected
    val epoch by container.hubManager.connectedEpoch.collectAsStateWithLifecycle()
    val session by produceState<SessionDto?>(null, connected, epoch) {
        if (connected && !readOnly) (container.hub.listSessions(workDirId) as? HubResult.Ok)?.value?.firstOrNull { it.id == sessionId }?.let { value = it }
    }
    val isMeta = !readOnly && (metaHint || session?.isMetaAgent == true)
    // The Meta title carries the work directory name and S11 lists the directories; only Meta roots pay for the lookup.
    val dirs by produceState<List<WorkDirectoryDto>>(emptyList(), connected, epoch, isMeta) {
        if (connected && isMeta) (container.hub.listWorkDirectories() as? HubResult.Ok)?.value?.let { value = sortWorkDirs(it) }
    }
    val dirName = dirs.firstOrNull { it.id == workDirId }?.name.orEmpty()
    val title = logTitle ?: conversationTitleText(if (metaHint) (session ?: SessionDto(sessionId, null, "Meta Agent", "Idle", isMetaAgent = true)) else session, dirName)
    // The attention notifier only gets session ids from the hub; it learns the work directory and title here (tap target, text).
    LaunchedEffect(sessionId, workDirId, title) { if (!readOnly) container.sessionRefs[sessionId] = SessionRef(workDirId, title) }
    var menuOpen by rememberSaveable { mutableStateOf(false) }
    var showSettings by rememberSaveable { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    val opener = remember(container, hostId) {
        MetaOpener(scope, container.hub::openMetaSession, onUnsupported = { dir -> menuOpen = false; backStack.open(Route.Sessions(hostId, dir.id)) }) { dir, meta ->
            menuOpen = false
            backStack.resetToMetaRoot(hostId, dir.id, meta.id)
        }
    }
    val vm: ConversationViewModel = viewModel(
        key = "c-$sessionId",
        factory = viewModelFactory {
            initializer {
                ConversationViewModel(
                    sessionId = sessionId,
                    hub = container.hub.asConversationHub(),
                    events = container.bus.subscribe(Topics.session(sessionId)),
                    connState = container.hubManager.state,
                    connectedEpoch = container.hubManager.connectedEpoch,
                    appScope = container.appScope,
                    // Only a Meta root's panel publishes Started on this topic; every other session simply never receives one.
                    agentStarts = if (!readOnly) container.bus.on<MetaAgentsEvent.Started>(Topics.metaAgents(sessionId)) else emptyFlow(),
                    // ponytail: every writable session asks GetMetaHud (the server answers null off a Meta root), because isMeta may only
                    // turn true after the ListSessions lookup and the VM is built once; one extra call per (re)connect.
                    metaHud = if (!readOnly) container.bus.subscribe(Topics.metaHud(sessionId)) else null,
                )
            }
        },
    )
    val state by vm.state.collectAsStateWithLifecycle()
    // The panel exists only for Meta roots; the key is stable per session, and the flag turns on once the row is known.
    var panelVm: MetaPanelViewModel? = null
    val meta = if (isMeta) {
        val metaVm: MetaPanelViewModel = viewModel(
            key = "meta-$sessionId",
            factory = viewModelFactory {
                initializer {
                    MetaPanelViewModel(
                        sessionId = sessionId,
                        workDirId = workDirId,
                        hub = container.hub.asMetaPanelHub(),
                        agentEvents = container.bus.subscribe(Topics.metaAgents(sessionId)),
                        planEvents = container.bus.subscribe(Topics.plans(workDirId)),
                        sessionEvents = container.bus.subscribe(Topics.session(sessionId)),
                        connState = container.hubManager.state,
                        connectedEpoch = container.hubManager.connectedEpoch,
                        appScope = container.appScope,
                        publishStarted = { container.bus.publish(Topics.metaAgents(sessionId), it) },
                        // Plan comments go out as one ordinary chat message on this root (no write call of their own).
                        sendMessage = if (!readOnly) vm::sendMessage else null,
                    )
                }
            },
        )
        panelVm = metaVm
        val metaState by metaVm.state.collectAsStateWithLifecycle()
        // S10 card / nested row tap: the agent's session log (read-only S6); back returns to the Meta root.
        MetaPanelUi(metaState, metaVm.actions { agent -> backStack.add(Route.AgentLog(hostId, workDirId, agent.id, agentLogTitle(agent))) })
    } else null
    // F44/F45: phone built-in actions on Meta turns. Plans open in the panel's sheet, URLs in the browser, the rest in the file viewer.
    val context = LocalContext.current
    val files: FilesViewModel? = if (isMeta) viewModel(
        key = "files-$workDirId",
        factory = viewModelFactory {
            initializer {
                FilesViewModel(
                    container.hub.asFilesHub(), workDirId, hostId,
                    WorkImageCache.create(container.appContext, hostId, container.httpClients, container.hostStore),
                )
            }
        },
    ) else null
    val onAction: ((FuncRoute) -> Unit)? = files?.let { f ->
        { route ->
            when (route) {
                is FuncRoute.OpenPlan -> panelVm?.openPlanById(route.id)
                is FuncRoute.OpenUrl -> try {
                    context.startActivity(Intent(Intent.ACTION_VIEW, route.url.toUri()))
                } catch (_: ActivityNotFoundException) {
                }
                else -> f.open(route)
            }
        }
    }
    // A2UI surfaces (Meta root only; they need the files VM for media and func routes).
    val a2uiMedia = files?.let { f ->
        remember(f, workDirId) {
            A2uiAppMediaHooks(workDirId, WorkImageCache.create(container.appContext, hostId, container.httpClients, container.hostStore), f)
        }
    }
    val unavailableText = stringResource(R.string.a2ui_feature_unavailable)
    val offlineText = stringResource(R.string.share_error_offline)
    val agentTree = ((meta?.state?.agents) as? Loadable.Ready)?.value.orEmpty()
    // (turnId, surface) -> context. The HUD has no questionId, so it is never question-bound itself; its QuestionSlot cards still
    // answer through onCardAction (C35 under the card's surface id), with busy/error keyed by the HUD turn id like any chat surface.
    val a2uiCtx: ((String, JsonObject?) -> A2uiContext)? = if (a2uiMedia == null) null else { turnId, surface ->
        val binding = surface?.let { a2uiBinding(it, state.turns) }
        val surfaceId = (surface?.get("surfaceId") as? JsonPrimitive)?.contentOrNull.orEmpty()
        A2uiContext(
            questionBound = binding?.questionBound == true,
            answered = binding?.answered == true,
            busy = turnId in state.a2uiBusy,
            error = state.a2uiErrors[turnId]?.let { when (it) { A2UI_UNAVAILABLE -> unavailableText; A2UI_NOT_CONNECTED -> offlineText; else -> it } },
            onAction = { sourceId, localModel -> vm.onA2uiAction(turnId, surfaceId, sourceId, localModel) },
            onFunc = a2uiFuncHandler(onAction),
            onCardAction = { cardId, sourceId, localModel -> vm.onA2uiAction(turnId, cardId, sourceId, localModel) },
            media = a2uiMedia,
            listDirectory = { path -> container.hub.listWorkDirectoryEntries(workDirId, path) },
            pipelineCard = { componentId -> vm.pipelineCard(turnId, componentId) },
            agents = agentTree,
            onOpenAgent = { id -> findAgent(agentTree, id)?.let { backStack.add(Route.AgentLog(hostId, workDirId, it.id, agentLogTitle(it))) } },
            workDirectoryId = workDirId,
        )
    }
    val a2uiContext: ((TurnDto) -> A2uiContext)? = a2uiCtx?.let { c -> { turn -> c(turn.id, turn.a2ui) } }
    // S6.l: composed on every Meta root, even while there is no HUD, so a clear then re-create still auto-opens.
    val hud by vm.hud.collectAsStateWithLifecycle()
    val hudLoaded by vm.hudLoaded.collectAsStateWithLifecycle()
    // Per-device Auto/Manual open mode (UI-only preference, persisted in settings.json).
    // Null until settings.json is read: the drawer defers auto-open until then. Mapped so other settings don't recompose the route.
    val hudManual by remember { container.settingsStore.data.map { it.hudManual }.distinctUntilChanged() }
        .collectAsStateWithLifecycle(initialValue = null)
    val hudDrawer: (@Composable () -> Unit)? = a2uiCtx?.let { c ->
        {
            MetaHudDrawer(
                hud, hudLoaded, hud?.let { c(it.turnId, it.surface) } ?: A2uiContext.Inert, sessionId,
                manual = hudManual,
                onManualChange = { m -> scope.launch { container.settingsStore.update { it.copy(hudManual = m) } } },
            )
        }
    }
    val screen: @Composable () -> Unit = {
        ConversationScreen(
            title = title,
            meta = meta,
            state = state,
            banner = conn.state.toBanner(conn.hostName),
            connected = connected,
            onRetryNow = container.hubManager::retryNow,
            onRetryLoad = vm::onRetry,
            onBack = { backStack.removeLastOrNull() },
            onDraftChange = vm::onDraftChange,
            onSend = vm::onSend,
            onStop = vm::onStop,
            onRetrySend = vm::onRetrySend,
            onLoadOlder = vm::onLoadOlder,
            actions = vm.actions(),
            onMenu = if (isMeta) ({ menuOpen = true }) else null,
            readOnly = readOnly,
            onAgentChip = if (isMeta) ({ id -> panelVm?.openAgent(id) }) else null,
            onAction = onAction,
            a2uiContext = a2uiContext,
            hud = hudDrawer,
        )
        files?.let { f -> FilesHost(f, media = { file -> MediaPlayerView(file, f) }) }
    }
    if (!isMeta) {
        screen()
        return
    }
    WorkDirDrawerHost(
        open = menuOpen,
        onClose = { menuOpen = false },
        // Not while the Meta panel is open: the edge would open the drawer under it, and back would close the panel first.
        onOpen = if (meta?.state?.panelOpen == true) null else ({ menuOpen = true }),
        drawerContent = {
            WorkDirDrawerSheet(
                hostName = conn.hostName,
                dirs = dirs,
                currentWorkDirId = workDirId,
                openingId = opener.openingId,
                openFailed = opener.failed,
                onPick = { dir -> if (dir.id == workDirId) menuOpen = false else opener.open(dir) },
                // Non-Meta sessions stay reachable: S5 on top of the Meta root; back returns here.
                onAllSessions = { menuOpen = false; backStack.open(Route.Sessions(hostId, workDirId)) },
                onHosts = { menuOpen = false; backStack.resetTo(Route.Hosts) },
                // S12 slides up over the Meta root; the drawer closes underneath it.
                onSettings = { menuOpen = false; showSettings = true },
            )
        },
        content = screen,
    )
    if (showSettings) SettingsSheet(container, onClose = { showSettings = false })
}

/** The agent with [id] anywhere in the C21 tree, or null. */
private fun findAgent(nodes: List<AgentNodeDto>, id: String): AgentNodeDto? =
    nodes.firstNotNullOfOrNull { n -> if (n.id == id) n else findAgent(n.children, id) }

/** S1 with the S2 Manual entry and S9 About sheets. No host is active on S1: the hub is pointed at none. */
@Composable
private fun HostsRoute(container: AppContainer, backStack: NavBackStack<NavKey>) {
    // D5: S1 is the user disconnect (back, switch host, drawer "Switch desktop"; Forget happens here too).
    LaunchedEffect(Unit) {
        container.bus.publish(Topics.Connection, ConnectionEvent.UserDisconnect(hostId = null, reason = DisconnectReason.Hosts))
        container.hubManager.setEndpoint(null)
    }
    val vm: HostsViewModel = viewModel(
        factory = viewModelFactory { initializer { HostsViewModel(container.hostStore, container.discovery, BuildConfig.API_MAJOR) } },
    )
    val state by vm.state.collectAsStateWithLifecycle()
    val pendingNav by vm.pendingNav.collectAsStateWithLifecycle()
    LaunchedEffect(pendingNav) { pendingNav?.let { backStack.add(it); vm.onNavHandled() } }
    var showManual by rememberSaveable { mutableStateOf(false) }
    var showAbout by rememberSaveable { mutableStateOf(false) }
    var showSettings by rememberSaveable { mutableStateOf(false) }
    HostsScreen(
        state = state,
        onPairedClick = vm::onPairedClick,
        onDiscoveredClick = vm::onDiscoveredClick,
        onForget = vm::onForget,
        onEnterAddress = { showManual = true },
        onAbout = { showAbout = true },
        onRetryDiscovery = vm::onRetryDiscovery,
        onSettings = { showSettings = true },
    )
    if (showManual) {
        val mvm: ManualHostViewModel = viewModel(
            key = "manual",
            factory = viewModelFactory {
                initializer { ManualHostViewModel(container.pairingApi, container.hostStore, BuildConfig.API_MAJOR, BuildConfig.DEFAULT_PORT) }
            },
        )
        LaunchedEffect(Unit) { mvm.onReset() }
        val manual by mvm.state.collectAsStateWithLifecycle()
        ManualHostSheet(
            state = manual,
            onHostChange = mvm::onHostChange,
            onPortChange = mvm::onPortChange,
            onConnect = mvm::onConnect,
            onFingerprintMatches = mvm::onFingerprintMatches,
            onDismiss = { showManual = false },
            onNavigate = { route ->
                showManual = false
                if (route is Route.Blocked) backStack.resetTo(Route.Hosts, route) else backStack.add(route)
            },
            onNavHandled = mvm::onNavHandled,
        )
    }
    if (showAbout) AboutSheet(BuildConfig.VERSION_NAME, BuildConfig.API_MAJOR, onClose = { showAbout = false })
    if (showSettings) SettingsSheet(container, onClose = { showSettings = false })
}

/** S12, the one way Settings is shown: a slide-up sheet from the S1 overflow or the S11 cog. Dismissing it returns to that screen. */
@Composable
private fun SettingsSheet(container: AppContainer, onClose: () -> Unit) {
    val vm: SettingsViewModel = viewModel(key = "settings", factory = viewModelFactory { initializer { SettingsViewModel(container.settingsStore) } })
    SettingsRoute(vm, onClose = onClose)
}

/** S3. Accepted replaces S3 with S4; a gate or pin failure replaces everything above S1 with S8. */
@Composable
private fun PairingRoute(container: AppContainer, backStack: NavBackStack<NavKey>, hostId: String) {
    val context = LocalContext.current
    val vm: PairingViewModel = viewModel(
        key = "pair-$hostId",
        factory = viewModelFactory {
            initializer {
                PairingViewModel(
                    hostId = hostId,
                    savedState = createSavedStateHandle(),
                    hostStore = container.hostStore,
                    api = container.pairingApi,
                    appScope = container.appScope,
                    defaultDeviceName = defaultDeviceName(context),
                    appVersion = BuildConfig.VERSION_NAME,
                    apiMajor = BuildConfig.API_MAJOR,
                    now = SystemClock::elapsedRealtime,
                )
            }
        },
    )
    val state by vm.state.collectAsStateWithLifecycle()
    LaunchedEffect(state.pendingNav) {
        when (val nav = state.pendingNav) {
            null -> Unit
            is Route.Blocked -> backStack.resetTo(Route.Hosts, nav)
            else -> backStack.replaceTop(nav)
        }
        if (state.pendingNav != null) vm.onNavHandled()
    }
    // System back while pending sends the DELETE; the ViewModel's onCleared covers any other way of leaving.
    BackHandler(enabled = state.ui is PairingUiState.Waiting) {
        vm.onCancel()
        backStack.removeLastOrNull()
    }
    PairingScreen(
        state = state,
        onNameChange = vm::onDeviceNameChange,
        onRequest = vm::onRequest,
        onRetry = vm::onRetry,
        onCancel = vm::onCancel,
        onBack = { backStack.removeLastOrNull() },
    )
}

/** S8.*. Identity changed: forget the old pin, pick up the new one from discovery, then go to S3. */
@Composable
private fun BlockedRoute(container: AppContainer, backStack: NavBackStack<NavKey>, key: Route.Blocked) {
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    BlockedScreen(
        reason = key.reason,
        onBackToHosts = { backStack.resetTo(Route.Hosts) },
        onPrimary = {
            when (key.reason) {
                BlockReason.Revoked -> scope.launch {
                    container.hostStore.clearToken(key.hostId) // the pin stays
                    backStack.resetTo(Route.Hosts, Route.Pairing(key.hostId))
                }
                BlockReason.IdentityChanged -> scope.launch {
                    container.hostStore.forget(key.hostId)
                    // The new pin can only come from the desktop itself: wait briefly for its advertisement.
                    val found = withTimeoutOrNull(5_000) {
                        container.discovery.discover().first { d -> d.hosts.any { it.id == key.hostId && it.compatible } }
                    }?.hosts?.first { it.id == key.hostId }
                    val address = found?.bestAddress
                    val fp = found?.fp
                    val api = found?.api
                    if (found != null && address != null && fp != null && api != null) {
                        container.hostStore.savePendingPin(found.id, found.name, address, found.port, fp, api)
                        backStack.resetTo(Route.Hosts, Route.Pairing(found.id))
                    } else {
                        backStack.resetTo(Route.Hosts) // not seen on the network: pick it again (or enter its address) on S1
                    }
                }
                BlockReason.UpdateApp -> context.startActivity(Intent(Intent.ACTION_VIEW, RELEASES_URL.toUri()))
                BlockReason.UpdateDesktop -> Unit
            }
        },
    )
}
