package com.entitysystems.dyson.remote.conversation

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.events.MetaAgentsEvent
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubEvent
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.protocol.A2uiActionResult
import com.entitysystems.dyson.remote.protocol.ConversationDto
import com.entitysystems.dyson.remote.protocol.PipelineCardDto
import com.entitysystems.dyson.remote.protocol.CurrentModelDto
import com.entitysystems.dyson.remote.protocol.ImageUploadDto
import com.entitysystems.dyson.remote.protocol.ModelOptionDto
import com.entitysystems.dyson.remote.protocol.QuestionAnswerDto
import com.entitysystems.dyson.remote.protocol.SendPromptResult
import com.entitysystems.dyson.remote.protocol.SessionModelDto
import com.entitysystems.dyson.remote.protocol.ToolCallDetailDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.entitysystems.dyson.remote.protocol.parseUtc
import java.time.Instant
import java.util.UUID
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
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
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject

/** [ConversationUiState.a2uiErrors] value when the server has no SubmitA2uiAction (the screen shows `a2ui_feature_unavailable`). */
const val A2UI_UNAVAILABLE = "a2ui_feature_unavailable"
const val A2UI_NOT_CONNECTED = "a2ui_not_connected"

const val MAX_MESSAGE_CHARS = 20_000
// ponytail: at most 20 agent chips are kept, the oldest drop; upgrade path: a "Show earlier" row if users ask.
private const val MAX_AGENT_CHIPS = 20
private const val PAGE_SIZE = 50

/** The hub calls S6 needs. [RemoteHub] is final, so tests implement this; [asConversationHub] adapts the real one. */
interface ConversationHub {
    suspend fun subscribe(sessionId: String): HubResult<Unit>
    suspend fun unsubscribe(sessionId: String): HubResult<Unit>
    suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?): HubResult<ConversationDto>
    suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?): HubResult<SendPromptResult>
    suspend fun sendPromptWithImages(sessionId: String, text: String?, clientMessageId: String?, images: List<ImageUploadDto>): HubResult<SendPromptResult>
    suspend fun cancelPrompt(sessionId: String): HubResult<Unit>
    suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit>
    suspend fun getSessionModel(sessionId: String): HubResult<SessionModelDto>
    suspend fun setSessionModel(sessionId: String, slug: String, effort: String?): HubResult<SessionModelDto>
    /** C27: full args and result of one tool call of a classic session. */
    suspend fun getToolCall(sessionId: String, turnId: String, callId: String): HubResult<ToolCallDetailDto>
    /** C35: a surface action; the defaults keep older fakes compiling. */
    suspend fun submitA2uiAction(sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject): HubResult<A2uiActionResult> =
        HubResult.NotConnected
    /** C36: one PipelineRun snapshot. */
    suspend fun getPipelineCard(sessionId: String, turnId: String, componentId: String): HubResult<PipelineCardDto> = HubResult.NotConnected
}

fun RemoteHub.asConversationHub(): ConversationHub {
    val hub = this
    val owner = Any() // one per ViewModel: see RemoteHub.subscribe
    return object : ConversationHub {
        override suspend fun subscribe(sessionId: String) = hub.subscribe(sessionId, owner)
        override suspend fun unsubscribe(sessionId: String) = hub.unsubscribe(sessionId, owner)
        override suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?) =
            hub.getConversation(sessionId, beforeTurnId, sinceTurnId, limit)
        override suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?) =
            hub.sendPrompt(sessionId, text, clientMessageId)
        override suspend fun sendPromptWithImages(sessionId: String, text: String?, clientMessageId: String?, images: List<ImageUploadDto>) =
            hub.sendPromptWithImages(sessionId, text, clientMessageId, images)
        override suspend fun getSessionModel(sessionId: String) = hub.getSessionModel(sessionId)
        override suspend fun setSessionModel(sessionId: String, slug: String, effort: String?) = hub.setSessionModel(sessionId, slug, effort)
        override suspend fun cancelPrompt(sessionId: String) = hub.cancelPrompt(sessionId)
        override suspend fun getToolCall(sessionId: String, turnId: String, callId: String) = hub.getToolCall(sessionId, turnId, callId)
        override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?) =
            hub.answerQuestion(sessionId, questionId, selected, customText)
        override suspend fun submitA2uiAction(sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject) =
            hub.submitA2uiAction(sessionId, turnId, surfaceId, sourceComponentId, localModel)
        override suspend fun getPipelineCard(sessionId: String, turnId: String, componentId: String) =
            hub.getPipelineCard(sessionId, turnId, componentId)
    }
}

/** S6.d5 / S6.d6: a prompt shown before the server echoes its turn. */
data class PendingSend(
    val clientMessageId: String,
    val text: String,
    val queued: Boolean = false,
    val turnId: String? = null,
    val failed: Boolean = false,
    /** C23: kept so a failed send can be retried and the bubble can show its image chip. */
    val images: List<PreparedImage> = emptyList(),
)

/** S6.f model button and S6.h sheet. [supported] is false until GetSessionModel succeeds, and again after `model_switch_unsupported`. */
data class ModelUiState(
    val supported: Boolean = false,
    val current: CurrentModelDto? = null,
    val models: List<ModelOptionDto> = emptyList(),
    val sheetOpen: Boolean = false,
    val selectedSlug: String? = null,
    val selectedEffort: String? = null,
    val applying: Boolean = false,
    val error: Boolean = false,
)

/** What the S6 screen can ask of the ViewModel besides the basics; [None] keeps previews and tests simple. */
class ConversationActions(
    val onImages: (PreparedBatch) -> Unit,
    val onRemoveImage: (String) -> Unit,
    val onModelOpen: () -> Unit,
    val onModelDismiss: () -> Unit,
    val onModelSelect: (String) -> Unit,
    val onModelEffort: (String) -> Unit,
    val onModelApply: () -> Unit,
    /** C27: (turnId, callId) expands or collapses one tool-call row; the first expand loads its detail. */
    val onToggleCall: (String, String) -> Unit,
    /** C27: turnId; expands or collapses a completed turn's tool log (the header row). */
    val onToggleTurnLog: (String) -> Unit,
) {
    companion object {
        val None = ConversationActions({}, {}, {}, {}, {}, {}, {}, { _, _ -> }, {})
    }
}

fun ConversationViewModel.actions() = ConversationActions(
    onImages = ::onImages, onRemoveImage = ::onRemoveImage, onModelOpen = ::onModelOpen, onModelDismiss = ::onModelDismiss,
    onModelSelect = ::onModelSelect, onModelEffort = ::onModelEffort, onModelApply = ::onModelApply,
    onToggleCall = ::onToggleCall, onToggleTurnLog = ::onToggleTurnLog,
)

/** Key of a tool call in [ConversationUiState.expandedCalls] and [ConversationUiState.toolDetails]. */
fun toolCallKey(turnId: String, callId: String) = "$turnId/$callId"

/** C27: what an expanded tool-call row shows below its preview. */
sealed interface DetailState {
    data object Loading : DetailState

    /** [prettyArgs] is [ToolCallDetailDto.argumentsJson] pretty-printed (raw on a parse failure); [forStatus] is the row status it was fetched for. */
    data class Loaded(val dto: ToolCallDetailDto, val prettyArgs: String, val forStatus: String) : DetailState

    /** The fetch failed, or the server is too old for GetToolCall: keep showing the previews. */
    data object Unavailable : DetailState
}

private val prettyJson = Json { prettyPrint = true }

/** Pretty-printed JSON, or [text] unchanged when it does not parse. */
internal fun prettyPrintJson(text: String): String = try {
    prettyJson.encodeToString(JsonElement.serializer(), prettyJson.parseToJsonElement(text))
} catch (_: SerializationException) {
    text
} catch (_: IllegalArgumentException) {
    text
}

/** S6.d7: a drone the Meta root started, shown after [afterTurnId] (the newest turn when it arrived; null: no turn yet). Live-only. */
data class AgentChip(val id: String, val subagentId: Int, val title: String?, val afterTurnId: String?)

data class ConversationUiState(
    val loading: Boolean = true,
    val error: Boolean = false,
    /** Oldest first. */
    val turns: List<TurnDto> = emptyList(),
    val hasMore: Boolean = false,
    val loadingOlder: Boolean = false,
    val busy: Boolean? = null,
    val queuedCount: Int = 0,
    val pending: List<PendingSend> = emptyList(),
    val draft: String = "",
    val sendError: Boolean = false,
    /** Question ids whose AnswerQuestion is in flight. */
    val submitting: Set<String> = emptySet(),
    /** Question ids whose last AnswerQuestion failed. */
    val questionErrors: Set<String> = emptySet(),
    /** C23: images picked for the next prompt (already downscaled and encoded). */
    val attachments: List<PreparedImage> = emptyList(),
    /** An image could not be read, or more than [MAX_IMAGES] were picked. */
    val attachError: Boolean = false,
    val model: ModelUiState = ModelUiState(),
    val agentChips: List<AgentChip> = emptyList(),
    /** C27: expanded tool-call rows, keyed [toolCallKey]. Kept across resync. */
    val expandedCalls: Set<String> = emptySet(),
    /** C27: turn ids whose tool log is expanded (older completed turns are collapsed by default). */
    val expandedTurnLogs: Set<String> = emptySet(),
    /** C27: detail per [toolCallKey]; present once a row was expanded. */
    val toolDetails: Map<String, DetailState> = emptyMap(),
    /** A2UI: turn ids whose SubmitA2uiAction is in flight. */
    val a2uiBusy: Set<String> = emptySet(),
    /** A2UI: last action error per turn id (server detail, or [A2UI_UNAVAILABLE]). */
    val a2uiErrors: Map<String, String> = emptyMap(),
) {
    /** ponytail: before the first SessionStatus event, a trailing unfinished turn is the only busy signal; ceiling: one status push late. */
    val isBusy: Boolean get() = busy ?: (turns.lastOrNull()?.let { it.completedUtc == null } ?: false)
}

/** Replace by id, else insert by startedUtc (a new newest turn lands at the end). Idempotent. */
internal fun upsertTurn(list: List<TurnDto>, turn: TurnDto): List<TurnDto> {
    val i = list.indexOfFirst { it.id == turn.id }
    if (i >= 0) return list.toMutableList().also { it[i] = turn }
    val at = parseUtc(turn.startedUtc) ?: return list + turn
    val pos = list.indexOfFirst { (parseUtc(it.startedUtc) ?: Instant.MIN) > at }.let { if (it < 0) list.size else it }
    return list.toMutableList().also { it.add(pos, turn) }
}

/**
 * S6 / S7. Subscribe, load the newest page, then follow TurnUpserted by id-replace; after every reconnect Subscribe first,
 * then GetConversation(sinceTurnId) so nothing is lost (docs/remote/README.md catch-up). [appScope] outlives the ViewModel
 * so the Unsubscribe still goes out.
 */
class ConversationViewModel(
    private val sessionId: String,
    private val hub: ConversationHub,
    events: Flow<HubEvent>,
    connState: StateFlow<ConnState>,
    connectedEpoch: StateFlow<Int>,
    private val appScope: CoroutineScope,
    private val newId: () -> String = { UUID.randomUUID().toString() },
    private val now: () -> Instant = Instant::now,
    /** S6.d7: drones started by this Meta root; empty for every other session. */
    agentStarts: Flow<MetaAgentsEvent.Started> = emptyFlow(),
    /** Pretty-printing of tool arguments runs here, off the main thread. */
    private val workDispatcher: CoroutineDispatcher = Dispatchers.Default,
) : ViewModel() {
    private val _state = MutableStateFlow(ConversationUiState())
    val state: StateFlow<ConversationUiState> = _state.asStateFlow()

    /** Tool-call keys with a GetToolCall in flight (main thread only). */
    private val fetching = HashSet<String>()

    init {
        viewModelScope.launch {
            agentStarts.collect { e ->
                if (e.sessionId != sessionId) return@collect
                _state.update { s ->
                    if (s.agentChips.any { it.id == e.node.id }) s
                    else s.copy(agentChips = (s.agentChips + AgentChip(e.node.id, e.node.subagentId, e.node.title, s.turns.lastOrNull()?.id)).takeLast(MAX_AGENT_CHIPS))
                }
            }
        }
        viewModelScope.launch {
            events.collect { e ->
                when (e) {
                    is HubEvent.TurnUpserted -> if (e.sessionId == sessionId) applyTurns(listOf(e.turn))
                    is HubEvent.SessionStatus ->
                        if (e.sessionId == sessionId) _state.update { it.copy(busy = e.status.isBusy, queuedCount = e.status.queuedCount) }
                    HubEvent.Revoked, is HubEvent.MetaAgentsChanged, is HubEvent.PlansChanged -> Unit // the Meta panel reads its own topics
                }
            }
        }
        viewModelScope.launch {
            combine(connState, connectedEpoch) { s, e -> if (s is ConnState.Connected) e else null }
                .distinctUntilChanged()
                .filterNotNull()
                .collectLatest { resync() }
        }
    }

    override fun onCleared() {
        appScope.launch { hub.unsubscribe(sessionId) }
    }

    fun onRetry() {
        viewModelScope.launch { resync() }
    }

    private suspend fun resync() {
        // A status event from before the drop is stale: fall back to the derived busy flag until the next SessionStatus.
        _state.update { it.copy(busy = null, queuedCount = 0) }
        val held = _state.value.turns
        if (hub.subscribe(sessionId) !is HubResult.Ok) {
            _state.update { it.copy(loading = false, error = true) }
            return
        }
        _state.update { it.copy(error = false) }
        viewModelScope.launch { loadModel() }
        if (held.isEmpty()) return loadNewest(replace = false)
        var since = (held.firstOrNull { it.completedUtc == null } ?: held.last()).id
        while (true) {
            when (val r = hub.getConversation(sessionId, null, since, null)) {
                is HubResult.Ok -> {
                    applyTurns(r.value.turns)
                    if (!r.value.hasMore || r.value.turns.isEmpty()) return
                    since = r.value.turns.last().id
                }
                is HubResult.Failed -> {
                    if (r.message.contains("unknown_turn")) loadNewest(replace = true)
                    return
                }
                HubResult.NotConnected -> return
            }
        }
    }

    private suspend fun loadNewest(replace: Boolean) {
        when (val r = hub.getConversation(sessionId, null, null, PAGE_SIZE)) {
            is HubResult.Ok -> {
                if (replace) _state.update { it.copy(turns = emptyList()) }
                applyTurns(r.value.turns)
                _state.update { it.copy(loading = false, error = false, hasMore = r.value.hasMore) }
            }
            else -> _state.update { if (it.turns.isEmpty()) it.copy(loading = false, error = true) else it.copy(loading = false) }
        }
    }

    fun onLoadOlder() {
        val s = _state.value
        val oldest = s.turns.firstOrNull() ?: return
        if (!s.hasMore || s.loadingOlder) return
        _state.update { it.copy(loadingOlder = true) }
        viewModelScope.launch {
            when (val r = hub.getConversation(sessionId, oldest.id, null, PAGE_SIZE)) {
                is HubResult.Ok -> {
                    applyTurns(r.value.turns)
                    _state.update { it.copy(loadingOlder = false, hasMore = r.value.hasMore) }
                }
                else -> _state.update { it.copy(loadingOlder = false) }
            }
        }
    }

    /** Id-replace each turn and drop an optimistic bubble its echo (by clientMessageId) or turnId reconciles. */
    private fun applyTurns(turns: List<TurnDto>) {
        if (turns.isEmpty()) return
        _state.update { s ->
            var list = s.turns
            var pending = s.pending
            for (t in turns) {
                list = upsertTurn(list, t)
                pending = pending.filterNot { p -> p.turnId == t.id || (t.clientMessageId != null && p.clientMessageId == t.clientMessageId) }
            }
            s.copy(turns = list, pending = pending)
        }
        refetchChangedCalls(turns)
    }

    // Tool log (C27)

    private fun callStatus(turnId: String, callId: String): String? =
        _state.value.turns.firstOrNull { it.id == turnId }?.toolCalls?.firstOrNull { it.callId == callId }?.status

    /** A pushed or resynced turn changed the status of an expanded call the detail was loaded for: fetch it again. */
    private fun refetchChangedCalls(turns: List<TurnDto>) {
        val s = _state.value
        if (s.expandedCalls.isEmpty()) return
        for (t in turns) for (c in t.toolCalls) {
            val key = toolCallKey(t.id, c.callId)
            val d = s.toolDetails[key]
            if (key in s.expandedCalls && d is DetailState.Loaded && d.forStatus != c.status) fetchDetail(t.id, c.callId)
        }
    }

    fun onToggleCall(turnId: String, callId: String) {
        val key = toolCallKey(turnId, callId)
        val s = _state.value
        if (key in s.expandedCalls) {
            _state.update { it.copy(expandedCalls = it.expandedCalls - key) }
            return
        }
        _state.update { it.copy(expandedCalls = it.expandedCalls + key) }
        // A redacted call has nothing to fetch: the row shows the tool_redacted note.
        if (s.turns.firstOrNull { it.id == turnId }?.toolCalls?.firstOrNull { it.callId == callId }?.redacted == true) return
        val d = s.toolDetails[key]
        val current = callStatus(turnId, callId)
        if (d == null || d is DetailState.Unavailable || (d is DetailState.Loaded && d.forStatus != current)) fetchDetail(turnId, callId)
    }

    fun onToggleTurnLog(turnId: String) =
        _state.update { it.copy(expandedTurnLogs = if (turnId in it.expandedTurnLogs) it.expandedTurnLogs - turnId else it.expandedTurnLogs + turnId) }

    /**
     * Loads the detail. A status change during the call (a push the in-flight guard skipped) is caught by the re-check, so the
     * detail ends up for the newest status. A failed call (incl. an old server without GetToolCall) is [DetailState.Unavailable].
     */
    private fun fetchDetail(turnId: String, callId: String) {
        val key = toolCallKey(turnId, callId)
        if (!fetching.add(key)) return
        if (_state.value.toolDetails[key] !is DetailState.Loaded) setDetail(key, DetailState.Loading)
        viewModelScope.launch {
            try {
                while (true) {
                    val forStatus = callStatus(turnId, callId)
                    when (val r = hub.getToolCall(sessionId, turnId, callId)) {
                        is HubResult.Ok -> {
                            val pretty = withContext(workDispatcher) { prettyPrintJson(r.value.argumentsJson) }
                            setDetail(key, DetailState.Loaded(r.value, pretty, forStatus.orEmpty()))
                        }
                        else -> { setDetail(key, DetailState.Unavailable); return@launch }
                    }
                    if (key !in _state.value.expandedCalls || callStatus(turnId, callId) == forStatus) return@launch
                }
            } finally {
                fetching.remove(key)
            }
        }
    }

    private fun setDetail(key: String, d: DetailState) = _state.update { it.copy(toolDetails = it.toolDetails + (key to d)) }

    fun onDraftChange(text: String) = _state.update { it.copy(draft = text.take(MAX_MESSAGE_CHARS)) }

    fun onSend() {
        val s = _state.value
        val text = s.draft
        val images = s.attachments
        if (text.isBlank() && images.isEmpty()) return
        _state.update { it.copy(draft = "", attachments = emptyList(), attachError = false, sendError = false) }
        send(text, images)
    }

    /** Adds the prepared pick to the strip, up to [MAX_IMAGES] in all and within the message size budget. */
    fun onImages(batch: PreparedBatch) {
        _state.update { s ->
            val next = fitImages(s.attachments, batch.images)
            s.copy(attachments = next, attachError = batch.failed > 0 || next.size - s.attachments.size < batch.images.size)
        }
    }

    fun onRemoveImage(id: String) = _state.update { s -> s.copy(attachments = s.attachments.filterNot { it.id == id }, attachError = false) }

    /** Re-sends a failed bubble's text under a fresh clientMessageId and drops the failed bubble. */
    fun onRetrySend(clientMessageId: String) {
        val p = _state.value.pending.firstOrNull { it.clientMessageId == clientMessageId } ?: return
        _state.update { s ->
            s.copy(
                pending = s.pending - p, sendError = false, draft = if (s.draft == p.text) "" else s.draft,
                attachments = if (s.attachments == p.images) emptyList() else s.attachments,
            )
        }
        send(p.text, p.images)
    }

    /** The composer path: the bubble shows at once, the hub call runs in the background. */
    private fun send(text: String, images: List<PreparedImage> = emptyList()) {
        val id = newId()
        addPending(id, text, images)
        viewModelScope.launch { deliver(id, text, images, fromComposer = true) }
    }

    /**
     * Sends [text] as a chat message without touching the composer (plan comments, S10.f). True when the hub accepted it; the bubble
     * is then reconciled by echo or turnId like any send. On failure the bubble is removed and the composer is untouched: the caller
     * owns the error and the retry.
     */
    suspend fun sendMessage(text: String): Boolean {
        val id = newId()
        addPending(id, text, emptyList())
        return try {
            deliver(id, text, emptyList(), fromComposer = false)
        } catch (e: CancellationException) {
            // The caller's scope went away mid-call: drop the bubble instead of leaving it pending forever.
            _state.update { s -> s.copy(pending = s.pending.filterNot { it.clientMessageId == id }) }
            throw e
        }
    }

    private fun addPending(id: String, text: String, images: List<PreparedImage>) =
        _state.update { it.copy(pending = it.pending + PendingSend(id, text, images = images)) }

    private suspend fun deliver(id: String, text: String, images: List<PreparedImage>, fromComposer: Boolean): Boolean {
        val result = if (images.isEmpty()) hub.sendPrompt(sessionId, text, id)
        else hub.sendPromptWithImages(sessionId, text.ifBlank { null }, id, images.map { ImageUploadDto(it.fileName, it.dataBase64) })
        when (val r = result) {
            is HubResult.Ok -> _state.update { s ->
                val echoed = s.turns.any { it.id == r.value.turnId || it.clientMessageId == id }
                s.copy(
                    pending = if (echoed) s.pending.filterNot { it.clientMessageId == id }
                    else s.pending.map { if (it.clientMessageId == id) it.copy(turnId = r.value.turnId, queued = r.value.queued) else it },
                )
            }
            else -> _state.update { s ->
                if (!fromComposer) s.copy(pending = s.pending.filterNot { it.clientMessageId == id })
                else s.copy(
                    pending = s.pending.map { if (it.clientMessageId == id) it.copy(failed = true) else it },
                    draft = if (s.draft.isBlank()) text else s.draft, // the text and images are kept
                    attachments = if (s.attachments.isEmpty()) images else s.attachments,
                    sendError = true,
                )
            }
        }
        return result is HubResult.Ok
    }

    fun onStop() {
        viewModelScope.launch { hub.cancelPrompt(sessionId) }
    }

    fun onAnswer(questionId: String, selected: List<String>, customText: String?) {
        if (questionId in _state.value.submitting) return
        val custom = customText?.takeIf { it.isNotBlank() }
        _state.update { it.copy(submitting = it.submitting + questionId, questionErrors = it.questionErrors - questionId) }
        viewModelScope.launch {
            when (val r = hub.answerQuestion(sessionId, questionId, selected, custom)) {
                is HubResult.Ok -> _state.update { s ->
                    // Shown as answered at once; the next TurnUpserted carries the server's copy.
                    val answer = QuestionAnswerDto(selected, custom, now().toString())
                    s.copy(
                        turns = s.turns.map { t -> if (t.question?.id == questionId) t.copy(question = t.question.copy(answer = answer)) else t },
                        submitting = s.submitting - questionId,
                    )
                }
                // Answered elsewhere first (desktop or another phone): show the stored answer instead of an error.
                is HubResult.Failed -> if (r.message.contains("already answered", ignoreCase = true)) refetchAnswered(questionId) else questionFailed(questionId)
                HubResult.NotConnected -> questionFailed(questionId)
            }
        }
    }

    /** A2UI button action. One in flight per turn; the answered state arrives as a TurnUpserted (and a catch-up refetch). */
    fun onA2uiAction(turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject) {
        if (turnId in _state.value.a2uiBusy) return
        _state.update { it.copy(a2uiBusy = it.a2uiBusy + turnId, a2uiErrors = it.a2uiErrors - turnId) }
        viewModelScope.launch {
            when (val r = hub.submitA2uiAction(sessionId, turnId, surfaceId, sourceComponentId, localModel)) {
                is HubResult.Ok -> refetchTurn(turnId)
                is HubResult.Failed -> when {
                    r.message.contains("already answered", ignoreCase = true) -> refetchTurn(turnId)
                    r.message.contains("method does not exist", ignoreCase = true) -> a2uiFailed(turnId, A2UI_UNAVAILABLE)
                    else -> a2uiFailed(turnId, r.message.substringAfterLast("HubException:", r.message).trim().trimEnd('.'))
                }
                HubResult.NotConnected -> a2uiFailed(turnId, A2UI_NOT_CONNECTED)
            }
        }
    }

    private fun a2uiFailed(turnId: String, error: String) =
        _state.update { it.copy(a2uiBusy = it.a2uiBusy - turnId, a2uiErrors = it.a2uiErrors + (turnId to error)) }

    /** Reloads [turnId] so a surface's answered state shows; clears the busy flag and error either way. */
    private suspend fun refetchTurn(turnId: String) {
        val r = hub.getConversation(sessionId, null, turnId, null)
        if (r is HubResult.Ok) applyTurns(r.value.turns)
        _state.update { it.copy(a2uiBusy = it.a2uiBusy - turnId, a2uiErrors = it.a2uiErrors - turnId) }
    }

    suspend fun pipelineCard(turnId: String, componentId: String): HubResult<PipelineCardDto> = hub.getPipelineCard(sessionId, turnId, componentId)

    private fun questionFailed(questionId: String) =
        _state.update { it.copy(submitting = it.submitting - questionId, questionErrors = it.questionErrors + questionId) }

    /** Reloads the turn that holds [questionId] so the card renders the stored answer read-only. */
    private suspend fun refetchAnswered(questionId: String) {
        val turnId = _state.value.turns.firstOrNull { it.question?.id == questionId }?.id
        val r = if (turnId == null) null else hub.getConversation(sessionId, null, turnId, null)
        if (r is HubResult.Ok) {
            applyTurns(r.value.turns)
            _state.update { it.copy(submitting = it.submitting - questionId, questionErrors = it.questionErrors - questionId) }
        } else {
            questionFailed(questionId)
        }
    }

    // Model + effort (C24)

    private fun SessionModelDto.toUi(prev: ModelUiState): ModelUiState {
        val keep = prev.sheetOpen
        return ModelUiState(
            supported = true, current = current, models = models, sheetOpen = keep,
            selectedSlug = if (keep) prev.selectedSlug else current.slug,
            selectedEffort = if (keep) prev.selectedEffort else current.effort,
        )
    }

    private suspend fun loadModel() {
        when (val r = hub.getSessionModel(sessionId)) {
            is HubResult.Ok -> _state.update { it.copy(model = r.value.toUi(it.model)) }
            is HubResult.Failed -> if (r.message.contains("model_switch_unsupported")) _state.update { it.copy(model = ModelUiState()) }
            HubResult.NotConnected -> Unit
        }
    }

    fun onModelOpen() = _state.update { s ->
        val m = s.model
        if (!m.supported || m.current == null) s
        else s.copy(model = m.copy(sheetOpen = true, selectedSlug = m.current.slug, selectedEffort = m.current.effort, error = false))
    }

    fun onModelDismiss() = _state.update { it.copy(model = it.model.copy(sheetOpen = false, error = false)) }

    /** Picking another model resets the effort to that model's default (null when it has none). */
    fun onModelSelect(slug: String) = _state.update { s ->
        val m = s.model
        if (m.selectedSlug == slug) s
        else {
            val opt = m.options().firstOrNull { it.slug == slug }
            s.copy(model = m.copy(selectedSlug = slug, selectedEffort = if (slug == m.current?.slug) m.current.effort else opt?.defaultEffort, error = false))
        }
    }

    fun onModelEffort(effort: String) = _state.update { it.copy(model = it.model.copy(selectedEffort = effort, error = false)) }

    fun onModelApply() {
        val m = _state.value.model
        val slug = m.selectedSlug ?: return
        if (m.applying) return
        _state.update { it.copy(model = it.model.copy(applying = true, error = false)) }
        viewModelScope.launch {
            when (val r = hub.setSessionModel(sessionId, slug, m.selectedEffort)) {
                is HubResult.Ok -> _state.update { it.copy(model = r.value.toUi(it.model.copy(sheetOpen = false))) }
                is HubResult.Failed ->
                    if (r.message.contains("model_switch_unsupported")) _state.update { it.copy(model = ModelUiState()) }
                    else _state.update { it.copy(model = it.model.copy(applying = false, error = true)) }
                HubResult.NotConnected -> _state.update { it.copy(model = it.model.copy(applying = false, error = true)) }
            }
        }
    }
}
