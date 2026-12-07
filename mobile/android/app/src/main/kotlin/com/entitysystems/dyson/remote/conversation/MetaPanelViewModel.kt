package com.entitysystems.dyson.remote.conversation

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.events.MetaAgentsEvent
import com.entitysystems.dyson.remote.events.PlansEvent
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDetailDto
import com.entitysystems.dyson.remote.protocol.PlanDto
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.util.UUID

/** The read-only hub calls the Meta panel (S10) needs. [RemoteHub] is final, so tests implement this; [asMetaPanelHub] adapts the real one. */
interface MetaPanelHub {
    suspend fun listMetaAgents(sessionId: String): HubResult<MetaAgentsDto>
    suspend fun listPlans(workDirectoryId: String): HubResult<List<PlanDto>>
    suspend fun getPlan(workDirectoryId: String, planId: Long): HubResult<PlanDetailDto>
    suspend fun subscribe(sessionId: String, owner: Any): HubResult<Unit>
    suspend fun unsubscribe(sessionId: String, owner: Any): HubResult<Unit>
}

fun RemoteHub.asMetaPanelHub(): MetaPanelHub {
    val hub = this
    return object : MetaPanelHub {
        override suspend fun listMetaAgents(sessionId: String) = hub.listMetaAgents(sessionId)
        override suspend fun listPlans(workDirectoryId: String) = hub.listPlans(workDirectoryId)
        override suspend fun getPlan(workDirectoryId: String, planId: Long) = hub.getPlan(workDirectoryId, planId)
        override suspend fun subscribe(sessionId: String, owner: Any) = hub.subscribe(sessionId, owner)
        override suspend fun unsubscribe(sessionId: String, owner: Any) = hub.unsubscribe(sessionId, owner)
    }
}

/** Loading, failed (no data to show yet) or ready. A refresh that fails keeps the last [Ready] snapshot. */
sealed interface Loadable<out T> {
    data object Loading : Loadable<Nothing>
    data object Failed : Loadable<Nothing>
    data class Ready<T>(val value: T) : Loadable<T>
}

enum class MetaTab { Agents, Plans }

/**
 * S10.f: the plan whose body is open. The comment fields (S10.f2 editor, S10.f3 pending list) belong to the open sheet; the pending
 * items themselves live in [MetaPanelUiState.commentDrafts] so they outlive the sheet.
 */
data class PlanSheetState(
    val planId: Long,
    val title: String,
    val body: Loadable<String> = Loadable.Loading,
    val editor: PlanCommentEditor? = null,
    val showPending: Boolean = false,
    val sending: Boolean = false,
    val sendError: Boolean = false,
    val confirmDiscard: Boolean = false,
    /** Counts successful sends; the sheet shows its confirmation Snackbar and clears the text selection when it changes. */
    val sentNotice: Int = 0,
)

data class MetaPanelUiState(
    val agents: Loadable<List<AgentNodeDto>> = Loadable.Loading,
    val plans: Loadable<List<PlanDto>> = Loadable.Loading,
    val panelOpen: Boolean = false,
    val selectedTab: MetaTab = MetaTab.Agents,
    /** Agent ids whose activity shows 3 lines instead of 1. */
    val expandedCards: Set<String> = emptySet(),
    /** Agent ids whose nested rows show all children instead of 3. */
    val expandedNested: Set<String> = emptySet(),
    val planSheet: PlanSheetState? = null,
    /**
     * Pending plan comments per plan id, kept until sent or discarded. Absent key = no items.
     * ponytail: in-memory draft (R7); lost when the ViewModel is cleared or the process dies. Upgrade path: SavedStateHandle or DataStore.
     */
    val commentDrafts: Map<Long, List<PlanCommentItem>> = emptyMap(),
    /** False when no send path is wired (previews, tests): the plan sheet then shows no comment affordance. */
    val commentsEnabled: Boolean = false,
)

/**
 * S10 Meta panel. Created only for Meta roots. Nothing here edits an agent or a plan; the only write is a plan-comment batch, sent as
 * one ordinary chat message through [sendMessage] (no new hub method). After every (re)connect: Subscribe, then list agents and plans in
 * parallel; pushes replace the held snapshot wholesale (foreign ids ignored). The event flows are collected before the first
 * hub call, so no push is missed. [appScope] outlives the ViewModel so the Unsubscribe still goes out.
 */
class MetaPanelViewModel(
    private val sessionId: String,
    private val workDirId: String,
    private val hub: MetaPanelHub,
    agentEvents: Flow<MetaAgentsEvent>,
    planEvents: Flow<PlansEvent>,
    connState: StateFlow<ConnState>,
    connectedEpoch: StateFlow<Int>,
    private val appScope: CoroutineScope,
    /** S6.d7: called for each drone the client saw start (AppNav publishes it on the meta agents topic). */
    private val publishStarted: (MetaAgentsEvent.Started) -> Unit = {},
    /** Sends one chat message on this Meta root (ConversationViewModel.sendMessage); null disables plan comments. */
    private val sendMessage: (suspend (String) -> Boolean)? = null,
) : ViewModel() {
    private val _state = MutableStateFlow(MetaPanelUiState(commentsEnabled = sendMessage != null))
    val state: StateFlow<MetaPanelUiState> = _state.asStateFlow()

    /** Plans whose comment batch is in flight; survives closing the sheet so a reopened sheet cannot double-send. */
    private val sendingPlans = mutableSetOf<Long>()

    /** One per ViewModel: see RemoteHub.subscribe (the conversation holds its own subscription of the same session). */
    private val owner = Any()
    private var sheetJob: Job? = null

    /** Push snapshots seen per tab: a list result that started before one of them is older than it and must not overwrite it. */
    private var agentPushes = 0
    private var planPushes = 0

    /** S6.d7: the first applied snapshot of each connection is history (silent); [known] only grows. */
    private var silentNext = true
    private var known: Set<String>? = null

    init {
        viewModelScope.launch {
            agentEvents.collect { e ->
                when (e) {
                    is MetaAgentsEvent.Snapshot -> if (e.sessionId == sessionId) {
                        agentPushes++
                        announceStarts(e.agents.agents)
                        _state.update { it.copy(agents = Loadable.Ready(e.agents.agents)) }
                    }
                    is MetaAgentsEvent.Started -> Unit // our own output on this topic
                }
            }
        }
        viewModelScope.launch {
            planEvents.collect { e ->
                when (e) {
                    is PlansEvent.Snapshot -> if (e.workDirectoryId == workDirId) { planPushes++; _state.update { it.copy(plans = Loadable.Ready(e.plans)) } }
                }
            }
        }
        // Only a transition into Connected (a new epoch) re-lists: Connection events repeat during backoff countdowns.
        viewModelScope.launch {
            combine(connState, connectedEpoch) { s, e -> if (s is ConnState.Connected) e else null }
                .distinctUntilChanged()
                .filterNotNull()
                .collectLatest { silentNext = true; resync() }
        }
    }

    override fun onCleared() {
        appScope.launch { hub.unsubscribe(sessionId, owner) }
    }

    private fun announceStarts(agents: List<AgentNodeDto>) {
        val (next, started) = AgentStartRules.detect(known, agents, silentNext)
        known = next
        silentNext = false
        started.forEach { publishStarted(MetaAgentsEvent.Started(sessionId, it)) }
    }

    private suspend fun resync() {
        // ponytail: a failed Subscribe is not surfaced; the lists still load, only live pushes would be missing until the next reconnect.
        hub.subscribe(sessionId, owner)
        refresh()
    }

    private suspend fun refresh() = coroutineScope {
        // Invocation results are not ordered with pushes: a push that lands during the call is newer than the list result.
        val agentPushesAtStart = agentPushes
        val planPushesAtStart = planPushes
        val agents = async { hub.listMetaAgents(sessionId) }
        val plans = async { hub.listPlans(workDirId) }
        val a = agents.await()
        val p = plans.await()
        if (agentPushes == agentPushesAtStart && a is HubResult.Ok) announceStarts(a.value.agents)
        _state.update { s ->
            s.copy(
                agents = when {
                    agentPushes != agentPushesAtStart -> s.agents
                    a is HubResult.Ok -> Loadable.Ready(a.value.agents)
                    else -> s.agents.keepOrFail()
                },
                plans = when {
                    planPushes != planPushesAtStart -> s.plans
                    p is HubResult.Ok -> Loadable.Ready(p.value)
                    else -> s.plans.keepOrFail()
                },
            )
        }
    }

    private fun <T> Loadable<T>.keepOrFail(): Loadable<T> = if (this is Loadable.Ready) this else Loadable.Failed

    /** S0.b Retry on either tab: both lists are fetched again. */
    fun onRetry() {
        _state.update { s ->
            s.copy(
                agents = if (s.agents is Loadable.Failed) Loadable.Loading else s.agents,
                plans = if (s.plans is Loadable.Failed) Loadable.Loading else s.plans,
            )
        }
        viewModelScope.launch { refresh() }
    }

    fun onTogglePanel() = if (_state.value.panelOpen) onClosePanel() else _state.update { it.copy(panelOpen = true) }

    /** Closing the panel (button, back, scrim, S6.g) also drops the plan sheet and its in-flight load. */
    fun onClosePanel() {
        sheetJob?.cancel()
        _state.update { it.copy(panelOpen = false, planSheet = null) }
    }
    /** S6.d7 tap: open the panel on Agents with that card expanded. */
    fun openAgent(id: String) = _state.update { it.copy(panelOpen = true, selectedTab = MetaTab.Agents, expandedCards = it.expandedCards + id) }

    fun onSelectTab(tab: MetaTab) = _state.update { it.copy(selectedTab = tab) }
    fun onToggleActivity(agentId: String) = _state.update { it.copy(expandedCards = it.expandedCards.toggle(agentId)) }
    fun onToggleNested(agentId: String) = _state.update { it.copy(expandedNested = it.expandedNested.toggle(agentId)) }

    private fun Set<String>.toggle(id: String) = if (id in this) this - id else this + id

    fun onOpenPlan(plan: PlanDto) {
        _state.update { it.copy(planSheet = PlanSheetState(plan.id, plan.title, sending = plan.id in sendingPlans)) }
        loadPlan(plan.id)
    }

    fun onRetryPlan() {
        val sheet = _state.value.planSheet ?: return
        _state.update { it.copy(planSheet = sheet.copy(body = Loadable.Loading)) }
        loadPlan(sheet.planId)
    }

    fun onDismissPlan() {
        sheetJob?.cancel()
        _state.update { it.copy(planSheet = null) }
    }

    private fun loadPlan(planId: Long) {
        sheetJob?.cancel()
        sheetJob = viewModelScope.launch {
            val r = hub.getPlan(workDirId, planId)
            _state.update { s ->
                val sheet = s.planSheet
                if (sheet == null || sheet.planId != planId) s
                else s.copy(planSheet = sheet.copy(body = if (r is HubResult.Ok) Loadable.Ready(r.value.markdown) else Loadable.Failed))
            }
        }
    }

    // ---- S10.f1-f3 plan comments: a batch per plan, sent as one message ----

    private fun idle(): PlanSheetState? = _state.value.planSheet?.takeIf { !it.sending && sendMessage != null }

    private fun updateSheet(change: (PlanSheetState) -> PlanSheetState) =
        _state.update { s -> s.planSheet?.let { s.copy(planSheet = change(it)) } ?: s }

    private fun draftOf(planId: Long) = _state.value.commentDrafts[planId].orEmpty()

    /** Native toolbar Comment: [selected] is the joined selected text; blank selections do nothing. */
    fun onCommentStart(selected: String) {
        if (idle() == null || selected.isBlank()) return
        updateSheet { it.copy(editor = PlanCommentEditor(planCommentExcerpt(selected))) }
    }

    /** Header button (no gesture needed): comments on the plan as a whole, quoting its title. */
    fun onCommentHeader() {
        val sheet = idle() ?: return
        updateSheet { it.copy(editor = PlanCommentEditor(planCommentExcerpt(sheet.title.ifBlank { "Plan ${sheet.planId}" }))) }
    }

    fun onCommentEdit(id: String) {
        val sheet = idle() ?: return
        val item = draftOf(sheet.planId).firstOrNull { it.id == id } ?: return
        updateSheet { it.copy(editor = PlanCommentEditor(item.excerpt, item.text, item.id)) }
    }

    fun onEditorChange(text: String) {
        if (idle() == null) return
        updateSheet { s -> s.copy(editor = s.editor?.copy(text = text)) }
    }

    fun onEditorCancel() {
        if (idle() == null) return
        updateSheet { it.copy(editor = null) }
    }

    /** Adds (or, when editing, replaces in place) the item. Refused when blank or when the batched message would pass the send limit. */
    fun onEditorAdd() {
        val sheet = idle() ?: return
        val editor = sheet.editor ?: return
        if (editor.text.isBlank() || planCommentTooLong(sheet.planId, sheet.title, draftOf(sheet.planId), editor)) return
        _state.update { s ->
            s.copy(
                commentDrafts = s.commentDrafts + (sheet.planId to planCommentWith(s.commentDrafts[sheet.planId].orEmpty(), editor, UUID.randomUUID().toString())),
                planSheet = s.planSheet?.copy(editor = null, sendError = false),
            )
        }
    }

    fun onCommentRemove(id: String) {
        val sheet = idle() ?: return
        _state.update { s ->
            val left = s.commentDrafts[sheet.planId].orEmpty().filterNot { it.id == id }
            s.copy(
                commentDrafts = if (left.isEmpty()) s.commentDrafts - sheet.planId else s.commentDrafts + (sheet.planId to left),
                planSheet = s.planSheet?.let { if (left.isEmpty()) it.copy(showPending = false, sendError = false) else it },
            )
        }
    }

    fun onPendingToggle() {
        if (idle() == null) return
        updateSheet { it.copy(showPending = !it.showPending) }
    }

    /** One SendPrompt for the whole batch. Failure keeps every item and sets [PlanSheetState.sendError]; Send again retries. */
    fun onCommentsSend() {
        val sheet = idle() ?: return
        val send = sendMessage ?: return
        val items = draftOf(sheet.planId)
        if (items.isEmpty() || !sendingPlans.add(sheet.planId)) return
        val planId = sheet.planId
        updateSheet { it.copy(sending = true, sendError = false) }
        val message = planCommentMessage(planId, sheet.title, items)
        viewModelScope.launch {
            val ok = try { send(message) } finally { sendingPlans.remove(planId) }
            _state.update { s ->
                // The sheet may have closed or moved to another plan meanwhile: only the sent plan's draft is touched then.
                val current = s.planSheet?.takeIf { it.planId == planId }
                s.copy(
                    commentDrafts = if (ok) s.commentDrafts - planId else s.commentDrafts,
                    planSheet = when {
                        current == null -> s.planSheet
                        ok -> current.copy(sending = false, showPending = false, confirmDiscard = false, sentNotice = current.sentNotice + 1)
                        else -> current.copy(sending = false, sendError = true)
                    },
                )
            }
        }
    }

    fun onDiscardRequest() {
        val sheet = idle() ?: return
        if (draftOf(sheet.planId).isEmpty()) return
        updateSheet { it.copy(confirmDiscard = true) }
    }

    fun onDiscardCancel() = updateSheet { it.copy(confirmDiscard = false) }

    fun onDiscardConfirm() {
        val sheet = idle() ?: return
        _state.update { s ->
            s.copy(
                commentDrafts = s.commentDrafts - sheet.planId,
                planSheet = s.planSheet?.copy(showPending = false, confirmDiscard = false, sendError = false),
            )
        }
    }
}

/** Everything the stateless S10 composables call. */
class MetaPanelActions(
    val onToggle: () -> Unit,
    val onClose: () -> Unit,
    val onSelectTab: (MetaTab) -> Unit,
    val onToggleActivity: (String) -> Unit,
    val onToggleNested: (String) -> Unit,
    val onRetry: () -> Unit,
    val onOpenPlan: (PlanDto) -> Unit,
    val onRetryPlan: () -> Unit,
    val onDismissPlan: () -> Unit,
    /** Card or nested row tap: open that agent's session log (read-only S6). Navigation, so the route supplies it. */
    val onOpenAgent: (AgentNodeDto) -> Unit = {},
    // S10.f1-f3 plan comments (defaults keep previews and tests simple)
    val onCommentStart: (String) -> Unit = {},
    val onCommentHeader: () -> Unit = {},
    val onCommentEdit: (String) -> Unit = {},
    val onEditorChange: (String) -> Unit = {},
    val onEditorCancel: () -> Unit = {},
    val onEditorAdd: () -> Unit = {},
    val onCommentRemove: (String) -> Unit = {},
    val onPendingToggle: () -> Unit = {},
    val onCommentsSend: () -> Unit = {},
    val onDiscardRequest: () -> Unit = {},
    val onDiscardCancel: () -> Unit = {},
    val onDiscardConfirm: () -> Unit = {},
)

fun MetaPanelViewModel.actions(onOpenAgent: (AgentNodeDto) -> Unit = {}) = MetaPanelActions(
    onToggle = ::onTogglePanel,
    onClose = ::onClosePanel,
    onSelectTab = ::onSelectTab,
    onToggleActivity = ::onToggleActivity,
    onToggleNested = ::onToggleNested,
    onRetry = ::onRetry,
    onOpenPlan = ::onOpenPlan,
    onRetryPlan = ::onRetryPlan,
    onDismissPlan = ::onDismissPlan,
    onOpenAgent = onOpenAgent,
    onCommentStart = ::onCommentStart,
    onCommentHeader = ::onCommentHeader,
    onCommentEdit = ::onCommentEdit,
    onEditorChange = ::onEditorChange,
    onEditorCancel = ::onEditorCancel,
    onEditorAdd = ::onEditorAdd,
    onCommentRemove = ::onCommentRemove,
    onPendingToggle = ::onPendingToggle,
    onCommentsSend = ::onCommentsSend,
    onDiscardRequest = ::onDiscardRequest,
    onDiscardCancel = ::onDiscardCancel,
    onDiscardConfirm = ::onDiscardConfirm,
)
