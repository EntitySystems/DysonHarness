package com.entitysystems.dyson.remote.conversation

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubEvent
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.protocol.ConversationDto
import com.entitysystems.dyson.remote.protocol.QuestionAnswerDto
import com.entitysystems.dyson.remote.protocol.SendPromptResult
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.entitysystems.dyson.remote.protocol.parseUtc
import java.time.Instant
import java.util.UUID
import kotlinx.coroutines.CoroutineScope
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

const val MAX_MESSAGE_CHARS = 20_000
private const val PAGE_SIZE = 50

/** The hub calls S6 needs. [RemoteHub] is final, so tests implement this; [asConversationHub] adapts the real one. */
interface ConversationHub {
    suspend fun subscribe(sessionId: String): HubResult<Unit>
    suspend fun unsubscribe(sessionId: String): HubResult<Unit>
    suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?): HubResult<ConversationDto>
    suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?): HubResult<SendPromptResult>
    suspend fun cancelPrompt(sessionId: String): HubResult<Unit>
    suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit>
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
        override suspend fun cancelPrompt(sessionId: String) = hub.cancelPrompt(sessionId)
        override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?) =
            hub.answerQuestion(sessionId, questionId, selected, customText)
    }
}

/** S6.d5 / S6.d6: a prompt shown before the server echoes its turn. */
data class PendingSend(
    val clientMessageId: String,
    val text: String,
    val queued: Boolean = false,
    val turnId: String? = null,
    val failed: Boolean = false,
)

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
) : ViewModel() {
    private val _state = MutableStateFlow(ConversationUiState())
    val state: StateFlow<ConversationUiState> = _state.asStateFlow()

    init {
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
    }

    fun onDraftChange(text: String) = _state.update { it.copy(draft = text.take(MAX_MESSAGE_CHARS)) }

    fun onSend() {
        val text = _state.value.draft
        if (text.isBlank()) return
        _state.update { it.copy(draft = "", sendError = false) }
        send(text)
    }

    /** Re-sends a failed bubble's text under a fresh clientMessageId and drops the failed bubble. */
    fun onRetrySend(clientMessageId: String) {
        val p = _state.value.pending.firstOrNull { it.clientMessageId == clientMessageId } ?: return
        _state.update { s ->
            s.copy(pending = s.pending - p, sendError = false, draft = if (s.draft == p.text) "" else s.draft)
        }
        send(p.text)
    }

    private fun send(text: String) {
        val id = newId()
        _state.update { it.copy(pending = it.pending + PendingSend(id, text)) }
        viewModelScope.launch {
            when (val r = hub.sendPrompt(sessionId, text, id)) {
                is HubResult.Ok -> _state.update { s ->
                    val echoed = s.turns.any { it.id == r.value.turnId || it.clientMessageId == id }
                    s.copy(
                        pending = if (echoed) s.pending.filterNot { it.clientMessageId == id }
                        else s.pending.map { if (it.clientMessageId == id) it.copy(turnId = r.value.turnId, queued = r.value.queued) else it },
                    )
                }
                else -> _state.update { s ->
                    s.copy(
                        pending = s.pending.map { if (it.clientMessageId == id) it.copy(failed = true) else it },
                        draft = if (s.draft.isBlank()) text else s.draft, // the text is kept
                        sendError = true,
                    )
                }
            }
        }
    }

    fun onStop() {
        viewModelScope.launch { hub.cancelPrompt(sessionId) }
    }

    fun onAnswer(questionId: String, selected: List<String>, customText: String?) {
        if (questionId in _state.value.submitting) return
        val custom = customText?.takeIf { it.isNotBlank() }
        _state.update { it.copy(submitting = it.submitting + questionId, questionErrors = it.questionErrors - questionId) }
        viewModelScope.launch {
            when (hub.answerQuestion(sessionId, questionId, selected, custom)) {
                is HubResult.Ok -> _state.update { s ->
                    // Shown as answered at once; the next TurnUpserted carries the server's copy.
                    val answer = QuestionAnswerDto(selected, custom, now().toString())
                    s.copy(
                        turns = s.turns.map { t -> if (t.question?.id == questionId) t.copy(question = t.question.copy(answer = answer)) else t },
                        submitting = s.submitting - questionId,
                    )
                }
                else -> _state.update { it.copy(submitting = it.submitting - questionId, questionErrors = it.questionErrors + questionId) }
            }
        }
    }
}
