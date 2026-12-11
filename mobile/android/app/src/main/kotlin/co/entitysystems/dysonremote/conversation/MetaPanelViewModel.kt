package co.entitysystems.dysonremote.conversation

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import co.entitysystems.dysonremote.events.MetaAgentsEvent
import co.entitysystems.dysonremote.events.PlansEvent
import co.entitysystems.dysonremote.hub.ConnState
import co.entitysystems.dysonremote.hub.HubEvent
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.hub.RemoteHub
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import co.entitysystems.dysonremote.protocol.MetaAgentsDto
import co.entitysystems.dysonremote.protocol.PendingQuestionDto
import co.entitysystems.dysonremote.protocol.PlanDetailDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.protocol.TurnDto
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.filterNotNull
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.util.UUID

private const val RELIST_TRIES = 3

/** The read-only hub calls the Meta panel (S10) needs. [RemoteHub] is final, so tests implement this; [asMetaPanelHub] adapts the real one. */
interface MetaPanelHub {
    suspend fun listMetaAgents(sessionId: String): HubResult<MetaAgentsDto>
    suspend fun listPlans(workDirectoryId: String): HubResult<List<PlanDto>>
    suspend fun getPlan(workDirectoryId: String, planId: Long): HubResult<PlanDetailDto>
    suspend fun listPendingQuestions(sessionId: String): HubResult<List<PendingQuestionDto>>
    /** The one write the panel has besides comments: answers an open question card (S10.g, same call as S7). */
    suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit>
    suspend fun subscribe(sessionId: String, owner: Any): HubResult<Unit>
    suspend fun unsubscribe(sessionId: String, owner: Any): HubResult<Unit>
}

fun RemoteHub.asMetaPanelHub(): MetaPanelHub {
    val hub = this
    return object : MetaPanelHub {
        override suspend fun listMetaAgents(sessionId: String) = hub.listMetaAgents(sessionId)
        override suspend fun listPlans(workDirectoryId: String) = hub.listPlans(workDirectoryId)
        override suspend fun getPlan(workDirectoryId: String, planId: Long) = hub.getPlan(workDirectoryId, planId)
        override suspend fun listPendingQuestions(sessionId: String) = hub.listPendingQuestions(sessionId)
        override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?) =
            hub.answerQuestion(sessionId, questionId, selected, customText)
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

enum class MetaTab { Agents, Plans, Questions }

/**
 * The UI half of one comment batch (editor, pending list toggle, send state). One per [CommentTarget]: the open plan sheet's
 * [PlanSheetState.comments] and [MetaPanelUiState.chatComments]. The pending items live in [MetaPanelUiState.commentDrafts] so they outlive it.
 */
data class CommentUi(
    val editor: PlanCommentEditor? = null,
    val showPending: Boolean = false,
    val sending: Boolean = false,
    val sendError: Boolean = false,
    val confirmDiscard: Boolean = false,
    /** Counts successful sends; the UI shows its confirmation Snackbar and clears the text selection when it changes. */
    val sentNotice: Int = 0,
)

/** S10.f: the plan whose body is open. Its comment fields (S10.f2 editor, S10.f3 pending list) are [comments]. */
data class PlanSheetState(
    val planId: Long,
    val title: String,
    val body: Loadable<String> = Loadable.Loading,
    val comments: CommentUi = CommentUi(),
    /** Status from GetPlan; [planSheetStatus] prefers the live list. */
    val status: String? = null,
    /** F55 floating Build button. */
    val build: PlanBuild = PlanBuild.Idle,
    /** Counts successful build requests; the UI shows its Snackbar once per change. */
    val buildNotice: Int = 0,
)

data class MetaPanelUiState(
    val agents: Loadable<List<AgentNodeDto>> = Loadable.Loading,
    val plans: Loadable<List<PlanDto>> = Loadable.Loading,
    /** S10.g: the open question cards (C38), oldest first. */
    val questions: Loadable<List<PendingQuestionDto>> = Loadable.Loading,
    /** The question row showing its answer card (one at a time), or null. */
    val expandedQuestion: String? = null,
    /** Question ids with an AnswerQuestion in flight / whose last answer failed. */
    val questionSubmitting: Set<String> = emptySet(),
    val questionErrors: Set<String> = emptySet(),
    /** S10.g Show in chat: the turn S6 should scroll to; S6 calls [MetaPanelViewModel.onScrolledToTurn] once it did. */
    val scrollToTurn: String? = null,
    val panelOpen: Boolean = false,
    val selectedTab: MetaTab = MetaTab.Agents,
    /** Agent ids whose activity shows 3 lines instead of 1. */
    val expandedCards: Set<String> = emptySet(),
    /** Agent ids whose nested rows show all children instead of 3. */
    val expandedNested: Set<String> = emptySet(),
    val planSheet: PlanSheetState? = null,
    /** S6 Meta chat comments (editor, pending sheet, send state); the items are [commentDrafts] under [CommentTarget.Session]. */
    val chatComments: CommentUi = CommentUi(),
    /**
     * Pending comments per target (a plan, or the Meta chat), kept until sent or discarded. Absent key = no items.
     * ponytail: in-memory draft (R7); lost when the ViewModel is cleared or the process dies. Upgrade path: SavedStateHandle or DataStore.
     */
    val commentDrafts: Map<CommentTarget, List<PlanCommentItem>> = emptyMap(),
    /** False when no send path is wired (previews, tests): neither the plan sheet nor the chat then shows a comment affordance. */
    val commentsEnabled: Boolean = false,
    /** The hub is Connected (the desktop's IsConnected / runtime-ready half of CanBuild). */
    val connected: Boolean = false,
)

/**
 * S10 Meta panel. Created only for Meta roots. Nothing here edits an agent or a plan; the only write is a comment batch (one per plan
 * and one for the chat), sent as one ordinary chat message through [sendMessage] (no new hub method). After every (re)connect: Subscribe, then list agents and plans in
 * parallel; pushes replace the held snapshot wholesale (foreign ids ignored). The event flows are collected before the first
 * hub call, so no push is missed. [appScope] outlives the ViewModel so the Unsubscribe still goes out.
 * Questions (S10.g, C38) are listed the same way and kept live from the session's own `TurnUpserted` pushes ([sessionEvents]).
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
    /** Sends one chat message on this Meta root (ConversationViewModel.sendMessage); null disables comments. */
    private val sendMessage: (suspend (String) -> Boolean)? = null,
    /** The Meta root's `session/<id>` topic: a turn carrying a question adds, answers or withdrawals remove a Questions row. */
    sessionEvents: Flow<HubEvent> = emptyFlow(),
) : ViewModel() {
    private val _state = MutableStateFlow(MetaPanelUiState(commentsEnabled = sendMessage != null))
    val state: StateFlow<MetaPanelUiState> = _state.asStateFlow()

    /** Targets whose comment batch is in flight; survives closing the sheet so a reopened sheet cannot double-send. */
    private val sendingTargets = mutableSetOf<CommentTarget>()

    /**
     * Build requests per plan, in flight or sent and not yet Building; survives closing the sheet so a reopened sheet cannot double-send.
     * Dropped on failure, when the plan shows Building, or after [BuildRequestTimeoutMs] (the Meta Agent never started it).
     */
    private class BuildRequest(var sent: Boolean = false)
    private val buildRequests = mutableMapOf<Long, BuildRequest>()

    /** One per ViewModel: see RemoteHub.subscribe (the conversation holds its own subscription of the same session). */
    private val owner = Any()
    private var sheetJob: Job? = null

    /** The one relist loop for `questionEmbedded` pushes; a push while it runs only asks for one more pass (no coroutine per push). */
    private var relistJob: Job? = null
    private var relistAgain = false

    /** Push snapshots seen per tab: a list result that started before one of them is older than it and must not overwrite it. */
    private var agentPushes = 0
    private var planPushes = 0
    private var questionPushes = 0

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
                    is PlansEvent.Snapshot -> if (e.workDirectoryId == workDirId) { planPushes++; _state.update { it.copy(plans = Loadable.Ready(e.plans)).settled() } }
                }
            }
        }
        viewModelScope.launch {
            sessionEvents.collect { e -> if (e is HubEvent.TurnUpserted && e.sessionId == sessionId) applyTurn(e.turn) }
        }
        viewModelScope.launch { connState.collect { c -> _state.update { it.copy(connected = c is ConnState.Connected) } } }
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
        val questionPushesAtStart = questionPushes
        val agents = async { hub.listMetaAgents(sessionId) }
        val plans = async { hub.listPlans(workDirId) }
        val questions = async { hub.listPendingQuestions(sessionId) }
        val a = agents.await()
        val p = plans.await()
        val q = questions.await()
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
                questions = when {
                    // Pushes are deltas: a list that raced one is stale, so the held list stays and the relist below replaces it.
                    questionPushes != questionPushesAtStart && s.questions is Loadable.Ready -> s.questions
                    q is HubResult.Ok -> Loadable.Ready(q.value)
                    // An old server has no C38: the tab simply stays empty.
                    q is HubResult.Failed && q.message.contains("method does not exist", ignoreCase = true) -> Loadable.Ready(emptyList())
                    else -> s.questions.keepOrFail()
                },
            ).settled()
        }
        if (questionPushes != questionPushesAtStart && q is HubResult.Ok) relistQuestions()
    }

    private fun <T> Loadable<T>.keepOrFail(): Loadable<T> = if (this is Loadable.Ready) this else Loadable.Failed

    /** S0.b Retry on either tab: both lists are fetched again. */
    fun onRetry() {
        _state.update { s ->
            s.copy(
                agents = if (s.agents is Loadable.Failed) Loadable.Loading else s.agents,
                plans = if (s.plans is Loadable.Failed) Loadable.Loading else s.plans,
                questions = if (s.questions is Loadable.Failed) Loadable.Loading else s.questions,
            )
        }
        viewModelScope.launch { refresh() }
    }

    // ---- S10.g questions ----

    /**
     * One pushed turn. An open question is added (or replaced by id); an answered one is dropped. A turn that lost its question
     * (withdrawn) is dropped by turn id. A turn whose card is drawn inside an A2UI surface (`questionEmbedded`) carries no question on
     * the wire, so the list is fetched again instead.
     */
    private fun applyTurn(turn: TurnDto) {
        val q = turn.question
        if (q == null && turn.questionEmbedded) {
            scheduleRelist()
            return
        }
        // Most pushed turns have nothing to do with questions: leave those alone (and do not invalidate an in-flight list).
        if (q == null && (_state.value.questions as? Loadable.Ready)?.value?.none { it.turnId == turn.id } != false) return
        questionPushes++
        _state.update { s ->
            val list = (s.questions as? Loadable.Ready)?.value ?: return@update s
            val kept = list.filterNot { it.question.id == q?.id || (q == null && it.turnId == turn.id) }
            if (q == null || q.answer != null) return@update s.copy(questions = Loadable.Ready(kept))
            val row = PendingQuestionDto(turn.id, turn.assistantText.orEmpty().trim(), turn.startedUtc, q)
            val at = list.indexOfFirst { it.question.id == q.id }
            s.copy(questions = Loadable.Ready(if (at >= 0) list.toMutableList().also { it[at] = row } else kept + row))
        }
    }

    /**
     * Coalesces relists (iOS parity): a burst of embedded-question pushes (a streaming A2UI turn) used to launch one coroutine,
     * each with up to [RELIST_TRIES] hub calls, per push; they also queued ahead of AnswerQuestion on the connection.
     */
    private fun scheduleRelist() {
        if (relistJob?.isActive == true) { relistAgain = true; return }
        relistJob = viewModelScope.launch {
            do {
                relistAgain = false
                relistQuestions()
            } while (relistAgain)
        }
    }

    /** A fresh list replaces the held one; a push during the call makes it stale, so it is fetched again. */
    private suspend fun relistQuestions() {
        repeat(RELIST_TRIES) { // ponytail: under a steady push storm the push-merged list is kept after 3 tries
            val pushesAtStart = questionPushes
            val r = hub.listPendingQuestions(sessionId) as? HubResult.Ok ?: return
            if (questionPushes == pushesAtStart) {
                _state.update { it.copy(questions = Loadable.Ready(r.value)) }
                return
            }
        }
    }

    private fun dropQuestion(questionId: String) {
        questionPushes++
        _state.update { s ->
            s.copy(
                questions = (s.questions as? Loadable.Ready)?.let { Loadable.Ready(it.value.filterNot { r -> r.question.id == questionId }) } ?: s.questions,
                questionSubmitting = s.questionSubmitting - questionId,
                questionErrors = s.questionErrors - questionId,
                expandedQuestion = s.expandedQuestion?.takeIf { it != questionId },
            )
        }
    }

    fun onToggleQuestion(questionId: String) = _state.update { it.copy(expandedQuestion = if (it.expandedQuestion == questionId) null else questionId) }

    /** Same call and rules as S7: the row disappears on success, or when it was answered elsewhere first. */
    fun onAnswerQuestion(questionId: String, selected: List<String>, customText: String?) {
        if (questionId in _state.value.questionSubmitting) return
        val custom = customText?.takeIf { it.isNotBlank() }
        _state.update { it.copy(questionSubmitting = it.questionSubmitting + questionId, questionErrors = it.questionErrors - questionId) }
        viewModelScope.launch {
            val r = hub.answerQuestion(sessionId, questionId, selected, custom)
            if (r is HubResult.Ok || (r is HubResult.Failed && r.message.contains("already answered", ignoreCase = true))) dropQuestion(questionId)
            else _state.update { it.copy(questionSubmitting = it.questionSubmitting - questionId, questionErrors = it.questionErrors + questionId) }
        }
    }

    /** Closes the panel and asks S6 to scroll to that turn. */
    fun onShowQuestionInChat(turnId: String) = _state.update { it.copy(panelOpen = false, planSheet = null, scrollToTurn = turnId) }

    fun onScrolledToTurn() = _state.update { it.copy(scrollToTurn = null) }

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
        _state.update {
            it.copy(
                planSheet = PlanSheetState(
                    plan.id, plan.title, comments = CommentUi(sending = CommentTarget.Plan(plan.id) in sendingTargets),
                    build = when (buildRequests[plan.id]?.sent) { null -> PlanBuild.Idle; false -> PlanBuild.Sending; true -> PlanBuild.Requested },
                ),
            )
        }
        loadPlan(plan.id)
    }

    /** F44 `open_plan:<id>` action: open the panel on Plans with that plan's sheet; the title comes from the list or, failing that, GetPlan. */
    fun openPlanById(id: Long) {
        val title = (_state.value.plans as? Loadable.Ready)?.value?.firstOrNull { it.id == id }?.title.orEmpty()
        _state.update { it.copy(panelOpen = true, selectedTab = MetaTab.Plans) }
        onOpenPlan(PlanDto(id, title, status = "", updatedUtc = ""))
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
                else s.copy(
                    planSheet = sheet.copy(
                        title = sheet.title.ifBlank { (r as? HubResult.Ok)?.value?.title.orEmpty() },
                        body = if (r is HubResult.Ok) Loadable.Ready(r.value.markdown) else Loadable.Failed,
                        status = (r as? HubResult.Ok)?.value?.status ?: sheet.status,
                    ),
                ).settled()
            }
        }
    }

    // ---- F55 Build: the desktop's Build button path (a chat message asking the Meta Agent to call BeginBuildPlan) ----

    /**
     * Sends [planBuildMessage] through [sendMessage], like the desktop (PromptMetaPlanBuildAsync / the remote page's SendPrompt). The
     * plan turns Building when the Meta Agent's BeginBuildPlan lands, through the existing PlansChanged push (Topics.plans).
     */
    fun onBuildPlan() {
        val s = _state.value
        val sheet = s.planSheet ?: return
        val send = sendMessage ?: return
        if (sheet.build == PlanBuild.Sending || sheet.build == PlanBuild.Requested || !s.planBuildShown()) return
        val id = sheet.planId
        if (id in buildRequests) return
        val request = BuildRequest().also { buildRequests[id] = it }
        _state.update { st -> st.withSheet(id) { it.copy(build = PlanBuild.Sending) } }
        val message = planBuildMessage(id, sheet.title)
        viewModelScope.launch {
            var ok = false
            try { ok = send(message) } finally { if (ok) request.sent = true else buildRequests.remove(id, request) }
            _state.update { st ->
                st.withSheet(id) { if (ok) it.copy(build = PlanBuild.Requested, buildNotice = it.buildNotice + 1) else it.copy(build = PlanBuild.Failed) }.settled()
            }
            if (!ok) return@launch
            // Not a dead end: if the plan never turns Building (the turn was stopped, the agent declined), Build comes back.
            delay(BuildRequestTimeoutMs)
            if (buildRequests.remove(id, request)) {
                _state.update { st -> st.withSheet(id) { if (it.build == PlanBuild.Requested) it.copy(build = PlanBuild.Idle) else it } }
            }
        }
    }

    /** [settleBuild], and forgets the sent requests of plans the list now shows Building. */
    private fun MetaPanelUiState.settled(): MetaPanelUiState {
        (plans as? Loadable.Ready)?.value?.forEach { p -> if (isBuildingStatus(p.status) && buildRequests[p.id]?.sent == true) buildRequests.remove(p.id) }
        return settleBuild()
    }

    /** Applies [change] to the open sheet when it still shows [planId]. */
    private fun MetaPanelUiState.withSheet(planId: Long, change: (PlanSheetState) -> PlanSheetState): MetaPanelUiState =
        planSheet?.takeIf { it.planId == planId }?.let { copy(planSheet = change(it)) } ?: this

    // ---- comment batches: one per plan (S10.f1-f3) and one for the Meta chat (S6), each sent as one message ----

    /** The target's UI state, or null when it is not live (a plan target only while that plan's sheet is open). */
    private fun uiOf(target: CommentTarget): CommentUi? = when (target) {
        is CommentTarget.Plan -> _state.value.planSheet?.takeIf { it.planId == target.planId }?.comments
        CommentTarget.Session -> _state.value.chatComments
    }

    /** Applies [change] to the target's [CommentUi]; a plan target whose sheet is not open (or moved on) leaves the state as is. */
    private fun MetaPanelUiState.withUi(target: CommentTarget, change: (CommentUi) -> CommentUi): MetaPanelUiState = when (target) {
        is CommentTarget.Plan -> planSheet?.takeIf { it.planId == target.planId }?.let { copy(planSheet = it.copy(comments = change(it.comments))) } ?: this
        CommentTarget.Session -> copy(chatComments = change(chatComments))
    }

    private fun idle(target: CommentTarget): CommentUi? = uiOf(target)?.takeIf { !it.sending && sendMessage != null }

    private fun updateUi(target: CommentTarget, change: (CommentUi) -> CommentUi) = _state.update { it.withUi(target, change) }

    private fun draftOf(target: CommentTarget) = _state.value.commentDrafts[target].orEmpty()

    private fun message(target: CommentTarget, items: List<PlanCommentItem>): String = when (target) {
        is CommentTarget.Plan -> planCommentMessage(target.planId, _state.value.planSheet?.title, items)
        CommentTarget.Session -> sessionCommentMessage(sessionId, items)
    }

    private fun tooLong(target: CommentTarget, editor: PlanCommentEditor): Boolean = when (target) {
        is CommentTarget.Plan -> planCommentTooLong(target.planId, _state.value.planSheet?.title, draftOf(target), editor)
        CommentTarget.Session -> sessionCommentTooLong(sessionId, draftOf(target), editor)
    }

    /**
     * Native toolbar / a11y Comment: [selected] is the joined selected text; blank selections do nothing. A chat comment needs the
     * bubble's [turnId] ([fromAgent] marks a Meta Agent bubble); a plan comment passes neither.
     */
    fun onCommentStart(target: CommentTarget, selected: String, turnId: String? = null, fromAgent: Boolean = false) {
        if (idle(target) == null || selected.isBlank()) return
        if (target == CommentTarget.Session && turnId == null) return
        updateUi(target) { it.copy(editor = PlanCommentEditor(planCommentExcerpt(selected), turnId = turnId, fromAgent = fromAgent)) }
    }

    /** Plan sheet header button (no gesture needed): comments on the plan as a whole, quoting its title. Plan-only. */
    fun onCommentHeader() {
        val sheet = _state.value.planSheet ?: return
        val target = CommentTarget.Plan(sheet.planId)
        if (idle(target) == null) return
        updateUi(target) { it.copy(editor = PlanCommentEditor(planCommentExcerpt(sheet.title.ifBlank { "Plan ${sheet.planId}" }))) }
    }

    fun onCommentEdit(target: CommentTarget, id: String) {
        if (idle(target) == null) return
        val item = draftOf(target).firstOrNull { it.id == id } ?: return
        updateUi(target) { it.copy(editor = PlanCommentEditor(item.excerpt, item.text, item.id, item.turnId, item.fromAgent)) }
    }

    fun onEditorChange(target: CommentTarget, text: String) {
        if (idle(target) == null) return
        updateUi(target) { ui -> ui.copy(editor = ui.editor?.copy(text = text)) }
    }

    fun onEditorCancel(target: CommentTarget) {
        if (idle(target) == null) return
        updateUi(target) { it.copy(editor = null) }
    }

    /** Adds (or, when editing, replaces in place) the item. Refused when blank or when the batched message would pass the send limit. */
    fun onEditorAdd(target: CommentTarget) {
        val editor = idle(target)?.editor ?: return
        if (editor.text.isBlank() || tooLong(target, editor)) return
        _state.update { s ->
            s.copy(commentDrafts = s.commentDrafts + (target to planCommentWith(s.commentDrafts[target].orEmpty(), editor, UUID.randomUUID().toString())))
                .withUi(target) { it.copy(editor = null, sendError = false) }
        }
    }

    fun onCommentRemove(target: CommentTarget, id: String) {
        if (idle(target) == null) return
        _state.update { s ->
            val left = s.commentDrafts[target].orEmpty().filterNot { it.id == id }
            s.copy(commentDrafts = if (left.isEmpty()) s.commentDrafts - target else s.commentDrafts + (target to left))
                .withUi(target) { if (left.isEmpty()) it.copy(showPending = false, sendError = false) else it }
        }
    }

    /** Opening needs an idle target; closing always works, so a stalled send never traps the pending sheet open. */
    fun onPendingToggle(target: CommentTarget) {
        val ui = uiOf(target) ?: return
        if (!ui.showPending && idle(target) == null) return
        updateUi(target) { it.copy(showPending = !it.showPending) }
    }

    /** One SendPrompt for the whole batch. Failure keeps every item and sets [CommentUi.sendError]; Send again retries. */
    fun onCommentsSend(target: CommentTarget) {
        if (idle(target) == null) return
        val send = sendMessage ?: return
        val items = draftOf(target)
        if (items.isEmpty() || !sendingTargets.add(target)) return
        updateUi(target) { it.copy(sending = true, sendError = false) }
        val message = message(target, items)
        viewModelScope.launch {
            val ok = try { send(message) } finally { sendingTargets.remove(target) }
            _state.update { s ->
                // A plan sheet may have closed or moved to another plan meanwhile: only the sent target's draft is touched then.
                s.copy(commentDrafts = if (ok) s.commentDrafts - target else s.commentDrafts).withUi(target) {
                    if (ok) it.copy(sending = false, showPending = false, confirmDiscard = false, sentNotice = it.sentNotice + 1)
                    else it.copy(sending = false, sendError = true)
                }
            }
        }
    }

    fun onDiscardRequest(target: CommentTarget) {
        if (idle(target) == null || draftOf(target).isEmpty()) return
        updateUi(target) { it.copy(confirmDiscard = true) }
    }

    fun onDiscardCancel(target: CommentTarget) = updateUi(target) { it.copy(confirmDiscard = false) }

    fun onDiscardConfirm(target: CommentTarget) {
        if (idle(target) == null) return
        _state.update { s ->
            s.copy(commentDrafts = s.commentDrafts - target).withUi(target) { it.copy(showPending = false, confirmDiscard = false, sendError = false) }
        }
    }
}

/** Everything the stateless S10 / S6 composables call. */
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
    /** F55 floating Build button on the plan sheet. */
    val onBuildPlan: () -> Unit = {},
    // S10.g questions; defaults keep previews and tests simple
    val onToggleQuestion: (String) -> Unit = {},
    val onAnswerQuestion: (String, List<String>, String?) -> Unit = { _, _, _ -> },
    val onShowQuestionInChat: (String) -> Unit = {},
    val onScrolledToTurn: () -> Unit = {},
    /** Card or nested row tap: open that agent's session log (read-only S6). Navigation, so the route supplies it. */
    val onOpenAgent: (AgentNodeDto) -> Unit = {},
    // Comment batches (S10.f1-f3 plan, S6 chat); defaults keep previews and tests simple
    /** (target, selected text, turnId, fromAgent): turnId/fromAgent only for [CommentTarget.Session]. */
    val onCommentStart: (CommentTarget, String, String?, Boolean) -> Unit = { _, _, _, _ -> },
    /** Plan sheet header button; plan-only, so it takes no target. */
    val onCommentHeader: () -> Unit = {},
    val onCommentEdit: (CommentTarget, String) -> Unit = { _, _ -> },
    val onEditorChange: (CommentTarget, String) -> Unit = { _, _ -> },
    val onEditorCancel: (CommentTarget) -> Unit = {},
    val onEditorAdd: (CommentTarget) -> Unit = {},
    val onCommentRemove: (CommentTarget, String) -> Unit = { _, _ -> },
    val onPendingToggle: (CommentTarget) -> Unit = {},
    val onCommentsSend: (CommentTarget) -> Unit = {},
    val onDiscardRequest: (CommentTarget) -> Unit = {},
    val onDiscardCancel: (CommentTarget) -> Unit = {},
    val onDiscardConfirm: (CommentTarget) -> Unit = {},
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
    onBuildPlan = ::onBuildPlan,
    onToggleQuestion = ::onToggleQuestion,
    onAnswerQuestion = ::onAnswerQuestion,
    onShowQuestionInChat = ::onShowQuestionInChat,
    onScrolledToTurn = ::onScrolledToTurn,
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
