package com.entitysystems.dyson.remote.conversation

import com.entitysystems.dyson.remote.events.MetaAgentsEvent
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubEvent
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.ConversationDto
import com.entitysystems.dyson.remote.protocol.QuestionAnswerDto
import com.entitysystems.dyson.remote.protocol.CurrentModelDto
import com.entitysystems.dyson.remote.protocol.ImageUploadDto
import com.entitysystems.dyson.remote.protocol.ModelOptionDto
import com.entitysystems.dyson.remote.protocol.QuestionDto
import com.entitysystems.dyson.remote.protocol.SessionModelDto
import com.entitysystems.dyson.remote.protocol.SendPromptResult
import com.entitysystems.dyson.remote.protocol.SessionStatusDto
import com.entitysystems.dyson.remote.protocol.ToolCallDetailDto
import com.entitysystems.dyson.remote.protocol.ToolCallDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import java.time.Instant
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

internal fun turn(n: Int, done: Boolean = true, cmid: String? = null, q: QuestionDto? = null) = TurnDto(
    id = "t$n",
    kind = "Normal",
    instruction = "i$n",
    assistantText = "a$n",
    startedUtc = Instant.parse("2026-01-01T00:00:00Z").plusSeconds(n.toLong()).toString(),
    completedUtc = if (done) "2026-01-01T01:00:00Z" else null,
    clientMessageId = cmid,
    question = q,
)

private fun sessionModel(current: String = "m1", effort: String? = "medium") = SessionModelDto(
    current = CurrentModelDto(current, "Alias $current · Prov / $current", listOf("low", "medium", "high"), "high", effort),
    models = listOf(
        ModelOptionDto("m1", "Alias m1 · Prov / m1", listOf("low", "medium", "high"), "high"),
        ModelOptionDto("m2", "Alias m2 · Prov / m2", listOf("fast", "deep"), "deep"),
    ),
)

private class FakeConversationHub : ConversationHub {
    val calls = mutableListOf<String>()
    var newest = ConversationDto(listOf(turn(1), turn(2)), hasMore = true)
    val older = mutableMapOf<String, ConversationDto>()
    val since = mutableMapOf<String, HubResult<ConversationDto>>()
    var sendResult: HubResult<SendPromptResult> = HubResult.Ok(SendPromptResult("t9", queued = false))
    var answerResult: HubResult<Unit> = HubResult.Ok(Unit)
    val sent = mutableListOf<Triple<String, String, String?>>()

    var subscribeResult: HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun subscribe(sessionId: String): HubResult<Unit> { calls += "subscribe"; return subscribeResult }
    override suspend fun unsubscribe(sessionId: String): HubResult<Unit> { calls += "unsubscribe"; return HubResult.Ok(Unit) }
    override suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?): HubResult<ConversationDto> {
        calls += "get(before=$beforeTurnId,since=$sinceTurnId)"
        return when {
            beforeTurnId != null -> HubResult.Ok(older.getValue(beforeTurnId))
            sinceTurnId != null -> since[sinceTurnId] ?: HubResult.Ok(ConversationDto(emptyList()))
            else -> HubResult.Ok(newest)
        }
    }
    override suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?): HubResult<SendPromptResult> {
        sent += Triple(sessionId, text, clientMessageId)
        return sendResult
    }
    val sentImages = mutableListOf<List<ImageUploadDto>>()
    override suspend fun sendPromptWithImages(sessionId: String, text: String?, clientMessageId: String?, images: List<ImageUploadDto>): HubResult<SendPromptResult> {
        sentImages += images
        sent += Triple(sessionId, text.orEmpty(), clientMessageId)
        calls += "sendImages"
        return sendResult
    }
    var modelResult: HubResult<SessionModelDto> = HubResult.Ok(sessionModel())
    var setModelResult: HubResult<SessionModelDto>? = null
    override suspend fun getSessionModel(sessionId: String): HubResult<SessionModelDto> { calls += "getModel"; return modelResult }
    override suspend fun setSessionModel(sessionId: String, slug: String, effort: String?): HubResult<SessionModelDto> {
        calls += "setModel($slug,$effort)"
        return setModelResult ?: HubResult.Ok(sessionModel(slug, effort))
    }
    var toolCallResult: HubResult<ToolCallDetailDto>? = null
    override suspend fun getToolCall(sessionId: String, turnId: String, callId: String): HubResult<ToolCallDetailDto> {
        calls += "getToolCall($turnId,$callId)"
        return toolCallResult ?: HubResult.Ok(ToolCallDetailDto(callId, "ShellExecute", status = "Working", argumentsJson = """{"command":"ls"}"""))
    }
    override suspend fun cancelPrompt(sessionId: String): HubResult<Unit> { calls += "cancel"; return HubResult.Ok(Unit) }
    override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit> {
        calls += "answer($questionId,$selected,$customText)"
        return answerResult
    }
}

@OptIn(ExperimentalCoroutinesApi::class)
class ConversationViewModelTest {
    private val hub = FakeConversationHub()
    private val events = MutableSharedFlow<HubEvent>(extraBufferCapacity = 16)
    private val conn = MutableStateFlow<ConnState>(ConnState.Connected)
    private val epoch = MutableStateFlow(1)
    private val starts = MutableSharedFlow<MetaAgentsEvent.Started>(extraBufferCapacity = 64)
    private var ids = 0

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun TestScope.vm(): ConversationViewModel {
        val v = ConversationViewModel(
            "s1", hub, events, conn, epoch, this, newId = { "c${++ids}" }, agentStarts = starts,
            workDispatcher = StandardTestDispatcher(testScheduler),
        )
        runCurrent()
        return v
    }

    private fun call(id: String, status: String) = ToolCallDto(callId = id, name = "ShellExecute", stage = 1, status = status)
    private fun withCalls(n: Int, vararg calls: ToolCallDto) = turn(n, done = false).copy(toolCalls = calls.toList(), toolCallCount = calls.size)
    private fun detailCalls() = hub.calls.filter { it.startsWith("getToolCall") }

    private fun started(n: Int) = MetaAgentsEvent.Started("s1", AgentNodeDto(id = "d$n", subagentId = n, agentMode = "Drone", title = "job $n", status = "Active"))

    @Test
    fun aStartedDroneAddsOneChipAnchoredToTheNewestTurnAndADuplicateIsIgnored() = runTest {
        val v = vm()
        starts.emit(started(1))
        starts.emit(started(1))
        starts.emit(MetaAgentsEvent.Started("other", started(2).node))
        runCurrent()
        assertEquals(listOf(AgentChip("d1", 1, "job 1", "t2")), v.state.value.agentChips)
        events.emit(HubEvent.TurnUpserted("s1", turn(3)))
        starts.emit(started(2))
        runCurrent()
        assertEquals(listOf("t2", "t3"), v.state.value.agentChips.map { it.afterTurnId })
    }

    @Test
    fun theTwentyFirstChipDropsTheOldest() = runTest {
        val v = vm()
        for (n in 1..21) starts.emit(started(n))
        runCurrent()
        val chips = v.state.value.agentChips
        assertEquals(20, chips.size)
        assertEquals("d2", chips.first().id)
        assertEquals("d21", chips.last().id)
    }

    @Test
    fun withoutAnAgentStartsFlowThereAreNoChips() = runTest {
        val v = ConversationViewModel("s1", hub, events, conn, epoch, this)
        runCurrent()
        assertTrue(v.state.value.agentChips.isEmpty())
    }

    private fun ConversationViewModel.ids() = state.value.turns.map { it.id }

    @Test
    fun initialLoadSubscribesThenLoadsNewestPage() = runTest {
        val v = vm()
        assertEquals(listOf("subscribe", "get(before=null,since=null)", "getModel"), hub.calls)
        assertEquals(listOf("t1", "t2"), v.ids())
        assertFalse(v.state.value.loading)
        assertTrue(v.state.value.hasMore)
    }

    @Test
    fun olderPageUsesOldestIdAsBeforeCursor() = runTest {
        hub.older["t1"] = ConversationDto(listOf(turn(0)), hasMore = false)
        val v = vm()
        v.onLoadOlder()
        runCurrent()
        assertTrue("get(before=t1,since=null)" in hub.calls)
        assertEquals(listOf("t0", "t1", "t2"), v.ids())
        assertFalse(v.state.value.hasMore)
    }

    @Test
    fun sameSnapshotTwiceIsOneTurnAndNewTurnsAppend() = runTest {
        val v = vm()
        events.emit(HubEvent.TurnUpserted("s1", turn(3)))
        events.emit(HubEvent.TurnUpserted("s1", turn(3)))
        events.emit(HubEvent.TurnUpserted("other", turn(4)))
        runCurrent()
        assertEquals(listOf("t1", "t2", "t3"), v.ids())
        events.emit(HubEvent.TurnUpserted("s1", turn(2).copy(assistantText = "changed")))
        runCurrent()
        assertEquals("changed", v.state.value.turns[1].assistantText)
        assertEquals(3, v.state.value.turns.size)
    }

    @Test
    fun sessionStatusDrivesBusyAndQueued() = runTest {
        val v = vm()
        events.emit(HubEvent.SessionStatus("s1", SessionStatusDto("Busy", isBusy = true, queuedCount = 2)))
        runCurrent()
        assertTrue(v.state.value.isBusy)
        assertEquals(2, v.state.value.queuedCount)
    }

    @Test
    fun optimisticBubbleIsReconciledByClientMessageId() = runTest {
        hub.sendResult = HubResult.Ok(SendPromptResult("t3", queued = true))
        val v = vm()
        v.onDraftChange("hello")
        v.onSend()
        assertEquals("", v.state.value.draft)
        assertEquals(1, v.state.value.pending.size) // shown at once
        runCurrent()
        assertEquals("c1", hub.sent.single().third)
        assertTrue(v.state.value.pending.single().queued)
        events.emit(HubEvent.TurnUpserted("s1", turn(3, cmid = "c1")))
        runCurrent()
        assertTrue(v.state.value.pending.isEmpty())
        assertEquals(listOf("t1", "t2", "t3"), v.ids())
    }

    @Test
    fun optimisticBubbleIsReconciledByTurnIdWhenTheEchoIsMissing() = runTest {
        hub.sendResult = HubResult.Ok(SendPromptResult("t3", queued = false))
        val v = vm()
        v.onDraftChange("hello")
        v.onSend()
        runCurrent()
        assertEquals("t3", v.state.value.pending.single().turnId)
        events.emit(HubEvent.TurnUpserted("s1", turn(3, cmid = null)))
        runCurrent()
        assertTrue(v.state.value.pending.isEmpty())
    }

    @Test
    fun failedSendKeepsTextAndRetryResends() = runTest {
        hub.sendResult = HubResult.Failed("boom")
        val v = vm()
        v.onDraftChange("hello")
        v.onSend()
        runCurrent()
        assertTrue(v.state.value.pending.single().failed)
        assertEquals("hello", v.state.value.draft)
        assertTrue(v.state.value.sendError)
        hub.sendResult = HubResult.Ok(SendPromptResult("t3"))
        v.onRetrySend("c1")
        runCurrent()
        assertEquals(listOf("hello", "hello"), hub.sent.map { it.second })
        assertEquals(listOf("c1", "c2"), hub.sent.map { it.third })
        assertEquals(listOf("c2"), v.state.value.pending.map { it.clientMessageId })
        assertFalse(v.state.value.pending.single().failed)
        assertEquals("", v.state.value.draft)
    }

    @Test
    fun sendMessageSuccessReturnsTrueShowsTheBubbleAndReconcilesItWithoutTouchingTheComposer() = runTest {
        hub.sendResult = HubResult.Ok(SendPromptResult("t3", queued = true))
        val v = vm()
        v.onDraftChange("half-typed")
        var result: Boolean? = null
        backgroundScope.launch { result = v.sendMessage("plan comments") }
        runCurrent()
        assertEquals(true, result)
        assertEquals(listOf("plan comments"), hub.sent.map { it.second })
        assertEquals("c1", hub.sent.single().third)
        assertEquals("t3", v.state.value.pending.single().turnId) // bubble shown until the echo arrives
        events.emit(HubEvent.TurnUpserted("s1", turn(3, cmid = "c1")))
        runCurrent()
        assertTrue(v.state.value.pending.isEmpty())
        assertEquals("half-typed", v.state.value.draft)
    }

    @Test
    fun sendMessageFailureReturnsFalseRemovesTheBubbleAndLeavesTheComposerAlone() = runTest {
        hub.sendResult = HubResult.Failed("boom")
        val v = vm()
        v.onDraftChange("half-typed")
        v.onImages(batch(1))
        var result: Boolean? = null
        backgroundScope.launch { result = v.sendMessage("plan comments") }
        runCurrent()
        assertEquals(false, result)
        assertTrue(v.state.value.pending.isEmpty())
        assertEquals("half-typed", v.state.value.draft)
        assertEquals(1, v.state.value.attachments.size)
        assertFalse(v.state.value.sendError)
    }

    @Test
    fun reconnectSubscribesFirstThenCatchesUpFromOldestIncompleteTurn() = runTest {
        hub.newest = ConversationDto(listOf(turn(1), turn(2, done = false), turn(3)), hasMore = false)
        val v = vm()
        hub.calls.clear()
        hub.since["t2"] = HubResult.Ok(ConversationDto(listOf(turn(2), turn(3)), hasMore = true))
        hub.since["t3"] = HubResult.Ok(ConversationDto(listOf(turn(3), turn(4)), hasMore = false))
        epoch.value = 2
        runCurrent()
        assertEquals(listOf("subscribe", "get(before=null,since=t2)", "get(before=null,since=t3)", "getModel"), hub.calls)
        assertEquals(listOf("t1", "t2", "t3", "t4"), v.ids())
        assertNotNull(v.state.value.turns[1].completedUtc)
    }

    @Test
    fun reconnectUsesNewestTurnWhenAllAreComplete() = runTest {
        val v = vm()
        hub.calls.clear()
        epoch.value = 2
        runCurrent()
        assertEquals(listOf("subscribe", "get(before=null,since=t2)", "getModel"), hub.calls)
        assertEquals(2, v.state.value.turns.size)
    }

    @Test
    fun unknownTurnReloadsAndReplacesTheList() = runTest {
        val v = vm()
        hub.since["t2"] = HubResult.Failed("unknown_turn")
        hub.newest = ConversationDto(listOf(turn(7), turn(8)), hasMore = false)
        epoch.value = 2
        runCurrent()
        assertEquals(listOf("t7", "t8"), v.ids())
        assertFalse(v.state.value.hasMore)
    }

    @Test
    fun resyncDropsAStaleBusyAndQueuedStatus() = runTest {
        val v = vm()
        events.emit(HubEvent.SessionStatus("s1", SessionStatusDto("Busy", isBusy = true, queuedCount = 2)))
        runCurrent()
        epoch.value = 2
        runCurrent()
        assertEquals(null, v.state.value.busy)
        assertEquals(0, v.state.value.queuedCount)
        assertFalse(v.state.value.isBusy) // derived from the last completed turn
    }

    @Test
    fun aFailedSubscribeWithHeldTurnsSurfacesTheErrorAndRetryClearsIt() = runTest {
        val v = vm()
        hub.subscribeResult = HubResult.Failed("too_many_subscriptions")
        epoch.value = 2
        runCurrent()
        assertTrue(v.state.value.error)
        hub.subscribeResult = HubResult.Ok(Unit)
        v.onRetry()
        runCurrent()
        assertFalse(v.state.value.error)
    }

    @Test
    fun stopCallsCancelPrompt() = runTest {
        val v = vm()
        v.onStop()
        runCurrent()
        assertTrue("cancel" in hub.calls)
    }

    @Test
    fun questionSubmitLocksThenMarksAnswered() = runTest {
        val q = QuestionDto("q1", "Pick", listOf("a", "b"))
        hub.newest = ConversationDto(listOf(turn(1, q = q)), hasMore = false)
        val v = vm()
        v.onAnswer("q1", listOf("a"), null)
        assertTrue("q1" in v.state.value.submitting)
        runCurrent()
        assertTrue("answer(q1,[a],null)" in hub.calls)
        assertTrue(v.state.value.submitting.isEmpty())
        assertEquals(listOf("a"), v.state.value.turns[0].question!!.answer!!.selected)
    }

    @Test
    fun questionErrorUnlocksAndFlagsTheCard() = runTest {
        val q = QuestionDto("q1", "Pick", listOf("a", "b"))
        hub.newest = ConversationDto(listOf(turn(1, q = q)), hasMore = false)
        hub.answerResult = HubResult.Failed("nope")
        val v = vm()
        v.onAnswer("q1", listOf("a"), null)
        runCurrent()
        assertTrue(v.state.value.submitting.isEmpty())
        assertTrue("q1" in v.state.value.questionErrors)
        assertEquals(null, v.state.value.turns[0].question!!.answer)
    }

    @Test
    fun alreadyAnsweredRefetchesTheTurnInsteadOfShowingAnError() = runTest {
        val q = QuestionDto("q1", "Pick", listOf("a", "b"))
        hub.newest = ConversationDto(listOf(turn(1, q = q)), hasMore = false)
        hub.answerResult = HubResult.Failed("An unexpected error: Question already answered")
        val answered = q.copy(answer = QuestionAnswerDto(listOf("b"), null, "2026-01-01T00:00:00Z"))
        hub.since["t1"] = HubResult.Ok(ConversationDto(listOf(turn(1, q = answered)), hasMore = false))
        val v = vm()
        v.onAnswer("q1", listOf("a"), null)
        runCurrent()
        assertTrue("get(before=null,since=t1)" in hub.calls)
        assertTrue(v.state.value.questionErrors.isEmpty())
        assertTrue(v.state.value.submitting.isEmpty())
        assertEquals(listOf("b"), v.state.value.turns[0].question!!.answer!!.selected)
    }

    @Test
    fun turnUpsertedWithAnAnswerUpdatesTheCardLive() = runTest {
        val q = QuestionDto("q1", "Pick", listOf("a", "b"))
        hub.newest = ConversationDto(listOf(turn(1, q = q)), hasMore = false)
        val v = vm()
        events.emit(HubEvent.TurnUpserted("s1", turn(1, q = q.copy(answer = QuestionAnswerDto(listOf("a"), null, "2026-01-01T00:00:00Z")))))
        runCurrent()
        assertEquals(listOf("a"), v.state.value.turns[0].question!!.answer!!.selected)
    }

    private fun batch(n: Int) = PreparedBatch((1..n).map { PreparedImage("i$it", "p$it.jpg", "QUJD", null) }, failed = 0)

    @Test
    fun imagesGoThroughSendPromptWithImagesAndBlankTextIsAllowed() = runTest {
        val v = vm()
        v.onImages(batch(2))
        assertEquals(2, v.state.value.attachments.size)
        v.onSend() // no text, two images
        assertTrue(v.state.value.attachments.isEmpty())
        assertEquals(2, v.state.value.pending.single().images.size)
        runCurrent()
        assertTrue("sendImages" in hub.calls)
        assertEquals(listOf("p1.jpg", "p2.jpg"), hub.sentImages.single().map { it.fileName })
    }

    @Test
    fun atMostFourImagesAndRemoveWorks() = runTest {
        val v = vm()
        v.onImages(batch(3))
        v.onImages(PreparedBatch((4..6).map { PreparedImage("i$it", "p$it.jpg", "QUJD", null) }, failed = 0))
        assertEquals(4, v.state.value.attachments.size)
        assertTrue(v.state.value.attachError)
        v.onRemoveImage("i1")
        assertEquals(3, v.state.value.attachments.size)
        assertFalse(v.state.value.attachError)
    }

    @Test
    fun imagesStopAtTheMessageSizeBudget() {
        fun img(id: String, chars: Int) = PreparedImage(id, "$id.jpg", "A".repeat(chars), null)
        val fitted = fitImages(listOf(img("a", 40)), listOf(img("b", 40), img("c", 40)), budget = 100)
        assertEquals(listOf("a", "b"), fitted.map { it.id })
    }

    @Test
    fun plainTextStillUsesSendPrompt() = runTest {
        val v = vm()
        v.onDraftChange("hi")
        v.onSend()
        runCurrent()
        assertFalse("sendImages" in hub.calls)
        assertEquals("hi", hub.sent.single().second)
    }

    @Test
    fun failedImageSendKeepsTheImages() = runTest {
        hub.sendResult = HubResult.Failed("boom")
        val v = vm()
        v.onImages(batch(1))
        v.onSend()
        runCurrent()
        assertEquals(1, v.state.value.attachments.size)
        assertTrue(v.state.value.pending.single().failed)
    }

    @Test
    fun modelIsLoadedOnOpenAndSwitchApplies() = runTest {
        val v = vm()
        assertTrue("getModel" in hub.calls)
        assertTrue(v.state.value.model.supported)
        assertEquals("m1", v.state.value.model.current!!.slug)
        v.onModelOpen()
        v.onModelSelect("m2")
        assertEquals("deep", v.state.value.model.selectedEffort) // the new model's default
        v.onModelEffort("fast")
        v.onModelApply()
        runCurrent()
        assertTrue("setModel(m2,fast)" in hub.calls)
        assertEquals("m2", v.state.value.model.current!!.slug)
        assertFalse(v.state.value.model.sheetOpen)
    }

    @Test
    fun modelApplyErrorStaysInTheSheet() = runTest {
        val v = vm()
        hub.setModelResult = HubResult.Failed("unknown_effort")
        v.onModelOpen()
        v.onModelSelect("m2")
        v.onModelApply()
        runCurrent()
        assertTrue(v.state.value.model.error)
        assertTrue(v.state.value.model.sheetOpen)
        assertEquals("m1", v.state.value.model.current!!.slug)
    }

    @Test
    fun modelButtonIsHiddenWhenSwitchingIsUnsupported() = runTest {
        hub.modelResult = HubResult.Failed("model_switch_unsupported")
        val v = vm()
        assertFalse(v.state.value.model.supported)
    }

    @Test
    fun pushedTurnsCarryTheToolCallsAndTheirStatusProgression() = runTest {
        val v = vm()
        for (status in listOf("Queued", "Working", "Completed")) {
            events.emit(HubEvent.TurnUpserted("s1", withCalls(3, call("a", status))))
            runCurrent()
            assertEquals(status, v.state.value.turns.last().toolCalls.single().status)
        }
        events.emit(HubEvent.TurnUpserted("s1", withCalls(3, call("a", "Completed"), call("b", "Queued"))))
        runCurrent()
        assertEquals(listOf("a", "b"), v.state.value.turns.last().toolCalls.map { it.callId })
        assertEquals(listOf("t1", "t2", "t3"), v.ids()) // replaced by id, never duplicated
    }

    @Test
    fun expandingACallFetchesItsDetailOnceAndPrettyPrintsTheArgs() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        val v = vm()
        v.onToggleCall("t1", "a")
        assertTrue("t1/a" in v.state.value.expandedCalls)
        assertEquals(DetailState.Loading, v.state.value.toolDetails["t1/a"])
        runCurrent()
        val loaded = v.state.value.toolDetails["t1/a"] as DetailState.Loaded
        assertEquals("Working", loaded.forStatus)
        assertTrue(loaded.prettyArgs.contains("\n")) // pretty-printed
        assertTrue(loaded.prettyArgs.contains("\"command\": \"ls\""))
        v.onToggleCall("t1", "a") // collapse
        v.onToggleCall("t1", "a") // expand again at the same status: no second fetch
        runCurrent()
        assertTrue("t1/a" in v.state.value.expandedCalls)
        assertEquals(1, detailCalls().size)
    }

    @Test
    fun expandingARedactedCallFetchesNothing() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Completed").copy(redacted = true))), hasMore = false)
        val v = vm()
        v.onToggleCall("t1", "a")
        runCurrent()
        assertTrue("t1/a" in v.state.value.expandedCalls)
        assertTrue(detailCalls().isEmpty())
        assertEquals(null, v.state.value.toolDetails["t1/a"])
    }

    @Test
    fun unparsableArgsStayRaw() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        hub.toolCallResult = HubResult.Ok(ToolCallDetailDto("a", "ShellExecute", status = "Working", argumentsJson = "{not json"))
        val v = vm()
        v.onToggleCall("t1", "a")
        runCurrent()
        assertEquals("{not json", (v.state.value.toolDetails["t1/a"] as DetailState.Loaded).prettyArgs)
    }

    @Test
    fun aStatusChangeOfAnExpandedCallRefetchesOnce() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        val v = vm()
        v.onToggleCall("t1", "a")
        runCurrent()
        events.emit(HubEvent.TurnUpserted("s1", withCalls(1, call("a", "Working")))) // same status: nothing
        runCurrent()
        assertEquals(1, detailCalls().size)
        events.emit(HubEvent.TurnUpserted("s1", withCalls(1, call("a", "Completed"))))
        runCurrent()
        assertEquals(2, detailCalls().size)
        assertEquals("Completed", (v.state.value.toolDetails["t1/a"] as DetailState.Loaded).forStatus)
        events.emit(HubEvent.TurnUpserted("s1", withCalls(1, call("a", "Completed"))))
        runCurrent()
        assertEquals(2, detailCalls().size)
    }

    @Test
    fun aCollapsedCallIsNotRefetchedByAStatusChangeButIsOnTheNextExpand() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        val v = vm()
        v.onToggleCall("t1", "a")
        runCurrent()
        v.onToggleCall("t1", "a") // collapse
        events.emit(HubEvent.TurnUpserted("s1", withCalls(1, call("a", "Completed"))))
        runCurrent()
        assertEquals(1, detailCalls().size)
        v.onToggleCall("t1", "a")
        runCurrent()
        assertEquals(2, detailCalls().size)
    }

    @Test
    fun aHubErrorMakesTheDetailUnavailableAndAnotherExpandRetries() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        hub.toolCallResult = HubResult.Failed("Method does not exist")
        val v = vm()
        v.onToggleCall("t1", "a")
        runCurrent()
        assertEquals(DetailState.Unavailable, v.state.value.toolDetails["t1/a"])
        hub.toolCallResult = null
        v.onToggleCall("t1", "a") // collapse
        v.onToggleCall("t1", "a") // expand: retries
        runCurrent()
        assertTrue(v.state.value.toolDetails["t1/a"] is DetailState.Loaded)
        hub.toolCallResult = HubResult.NotConnected
        events.emit(HubEvent.TurnUpserted("s1", withCalls(1, call("a", "Completed"))))
        runCurrent()
        assertTrue(v.state.value.toolDetails["t1/a"] is DetailState.Unavailable)
    }

    @Test
    fun resyncKeepsTheExpandedCallsAndTurnLogs() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        val v = vm()
        v.onToggleCall("t1", "a")
        v.onToggleTurnLog("t1")
        runCurrent()
        epoch.value = 2
        runCurrent()
        assertEquals(setOf("t1/a"), v.state.value.expandedCalls)
        assertEquals(setOf("t1"), v.state.value.expandedTurnLogs)
        v.onToggleTurnLog("t1")
        assertTrue(v.state.value.expandedTurnLogs.isEmpty())
    }

    @Test
    fun aResyncThatChangesAnExpandedCallsStatusRefetchesIt() = runTest {
        hub.newest = ConversationDto(listOf(withCalls(1, call("a", "Working"))), hasMore = false)
        val v = vm()
        v.onToggleCall("t1", "a")
        runCurrent()
        hub.since["t1"] = HubResult.Ok(ConversationDto(listOf(withCalls(1, call("a", "Failed"))), hasMore = false))
        epoch.value = 2
        runCurrent()
        assertEquals(2, detailCalls().size)
        assertEquals("Failed", (v.state.value.toolDetails["t1/a"] as DetailState.Loaded).forStatus)
    }

    @Test
    fun clearedViewModelUnsubscribesOnTheAppScope() = runTest {
        val v = vm()
        val onCleared = ConversationViewModel::class.java.getDeclaredMethod("onCleared").apply { isAccessible = true }
        onCleared.invoke(v)
        runCurrent()
        assertTrue("unsubscribe" in hub.calls)
    }
}
