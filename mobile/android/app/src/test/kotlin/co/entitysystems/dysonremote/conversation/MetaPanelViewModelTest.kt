package co.entitysystems.dysonremote.conversation

import co.entitysystems.dysonremote.events.AppEventBus
import co.entitysystems.dysonremote.events.MetaAgentsEvent
import co.entitysystems.dysonremote.events.Topics
import co.entitysystems.dysonremote.events.PlansEvent
import co.entitysystems.dysonremote.hub.ConnState
import co.entitysystems.dysonremote.hub.HubEvent
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.protocol.PendingQuestionDto
import co.entitysystems.dysonremote.protocol.QuestionAnswerDto
import co.entitysystems.dysonremote.protocol.QuestionDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import co.entitysystems.dysonremote.protocol.MetaAgentsDto
import co.entitysystems.dysonremote.protocol.PlanDetailDto
import co.entitysystems.dysonremote.protocol.PlanDto
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

private fun node(id: String) = AgentNodeDto(id = id, subagentId = 1, agentMode = "Drone", status = "Active")
private fun plan(id: Long) = PlanDto(id = id, title = "p$id", status = "Draft", updatedUtc = "2026-12-06T08:15:00Z")

private fun pq(id: String, turn: String = "t$id") =
    PendingQuestionDto(turn, "msg $id", "2026-12-06T08:15:00Z", QuestionDto(id, "Question $id?", listOf("A", "B")))
private fun qTurn(id: String, answered: Boolean = false, withdrawn: Boolean = false, embedded: Boolean = false) = TurnDto(
    id = "t$id", kind = "DisplayInfo", assistantText = "msg $id", startedUtc = "2026-12-06T08:15:00Z",
    question = if (withdrawn || embedded) null else QuestionDto(id, "Question $id?", listOf("A"), answer = if (answered) QuestionAnswerDto(listOf("A"), null, "2026-12-06T08:16:00Z") else null),
    questionEmbedded = embedded,
)

private class FakeMetaHub : MetaPanelHub {
    var questions: HubResult<List<PendingQuestionDto>> = HubResult.Ok(listOf(pq("q1"), pq("q2")))
    var answerResult: HubResult<Unit> = HubResult.Ok(Unit)
    /** When set, the next listPendingQuestions suspends until completed (then clears itself): lets a test land a push mid-call. */
    var questionsGate: CompletableDeferred<Unit>? = null
    override suspend fun listPendingQuestions(sessionId: String): HubResult<List<PendingQuestionDto>> {
        calls += "questions($sessionId)"
        val snapshot = questions
        questionsGate?.let { questionsGate = null; it.await() }
        return snapshot
    }
    override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit> {
        calls += "answer($questionId,${selected.joinToString("|")},$customText)"
        return answerResult
    }

    val calls = mutableListOf<String>()
    var agents: HubResult<MetaAgentsDto> = HubResult.Ok(MetaAgentsDto(listOf(node("a1"))))
    var plans: HubResult<List<PlanDto>> = HubResult.Ok(listOf(plan(1), plan(2)))
    var detail: HubResult<PlanDetailDto> = HubResult.Ok(PlanDetailDto(1, "p1", "Draft", "2026-12-06T08:15:00Z", markdown = "# body"))

    /** When set, listMetaAgents suspends until completed: lets a test land a push mid-call. */
    var agentsGate: CompletableDeferred<Unit>? = null

    override suspend fun listMetaAgents(sessionId: String): HubResult<MetaAgentsDto> { calls += "agents($sessionId)"; agentsGate?.await(); return agents }
    override suspend fun listPlans(workDirectoryId: String): HubResult<List<PlanDto>> { calls += "plans($workDirectoryId)"; return plans }
    override suspend fun getPlan(workDirectoryId: String, planId: Long): HubResult<PlanDetailDto> { calls += "plan($planId)"; return detail }
    override suspend fun subscribe(sessionId: String, owner: Any): HubResult<Unit> { calls += "subscribe"; return HubResult.Ok(Unit) }
    override suspend fun unsubscribe(sessionId: String, owner: Any): HubResult<Unit> { calls += "unsubscribe"; return HubResult.Ok(Unit) }
}

@OptIn(ExperimentalCoroutinesApi::class)
class MetaPanelViewModelTest {
    private val hub = FakeMetaHub()
    private val agentEvents = MutableSharedFlow<MetaAgentsEvent>(extraBufferCapacity = 16)
    private val planEvents = MutableSharedFlow<PlansEvent>(extraBufferCapacity = 16)
    private val conn = MutableStateFlow<ConnState>(ConnState.Connected)
    private val epoch = MutableStateFlow(1)
    private val sessionEvents = MutableSharedFlow<HubEvent>(extraBufferCapacity = 16)

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun TestScope.vm(publishStarted: (MetaAgentsEvent.Started) -> Unit = {}): MetaPanelViewModel {
        val v = MetaPanelViewModel("s1", "wd1", hub, agentEvents, planEvents, conn, epoch, this, publishStarted, sessionEvents = sessionEvents)
        runCurrent()
        return v
    }

    private fun MetaPanelViewModel.questionIds() = ((state.value.questions as Loadable.Ready).value).map { it.question.id }

    private fun MetaPanelViewModel.agentIds() = ((state.value.agents as Loadable.Ready).value).map { it.id }
    private fun MetaPanelViewModel.planIds() = ((state.value.plans as Loadable.Ready).value).map { it.id }

    @Test
    fun connectSubscribesThenListsBoth() = runTest {
        val v = vm()
        assertEquals("subscribe", hub.calls.first())
        assertEquals(setOf("agents(s1)", "plans(wd1)", "questions(s1)"), hub.calls.drop(1).toSet())
        assertEquals(listOf("a1"), v.agentIds())
        assertEquals(listOf(1L, 2L), v.planIds())
    }

    @Test
    fun pushesReplaceTheSnapshotAndForeignIdsAreIgnored() = runTest {
        val v = vm()
        agentEvents.tryEmit(MetaAgentsEvent.Snapshot("other", MetaAgentsDto(listOf(node("x")))))
        planEvents.tryEmit(PlansEvent.Snapshot("other", listOf(plan(9))))
        runCurrent()
        assertEquals(listOf("a1"), v.agentIds())
        assertEquals(listOf(1L, 2L), v.planIds())
        agentEvents.tryEmit(MetaAgentsEvent.Snapshot("s1", MetaAgentsDto(listOf(node("b1"), node("b2")))))
        planEvents.tryEmit(PlansEvent.Snapshot("wd1", listOf(plan(3))))
        runCurrent()
        assertEquals(listOf("b1", "b2"), v.agentIds())
        assertEquals(listOf(3L), v.planIds())
    }

    @Test
    fun failedLoadShowsFailedAndRetryRecovers() = runTest {
        hub.agents = HubResult.Failed("boom")
        hub.plans = HubResult.Failed("boom")
        val v = vm()
        assertEquals(Loadable.Failed, v.state.value.agents)
        assertEquals(Loadable.Failed, v.state.value.plans)
        hub.agents = HubResult.Ok(MetaAgentsDto(listOf(node("a2"))))
        hub.plans = HubResult.Ok(listOf(plan(5)))
        v.onRetry()
        assertEquals(Loadable.Loading, v.state.value.agents)
        runCurrent()
        assertEquals(listOf("a2"), v.agentIds())
        assertEquals(listOf(5L), v.planIds())
    }

    @Test
    fun aFailedRefreshKeepsTheLastSnapshot() = runTest {
        val v = vm()
        hub.agents = HubResult.Failed("boom")
        v.onRetry()
        runCurrent()
        assertEquals(listOf("a1"), v.agentIds())
    }

    @Test
    fun reconnectRelistsButRepeatedConnectionEventsDoNot() = runTest {
        vm()
        val before = hub.calls.size
        conn.value = ConnState.Connected // same value, no change
        runCurrent()
        assertEquals(before, hub.calls.size)
        epoch.value = 2
        runCurrent()
        assertEquals(before + 4, hub.calls.size)
        assertEquals("subscribe", hub.calls[before])
    }

    @Test
    fun noListingWhileDisconnected() = runTest {
        conn.value = ConnState.Reconnecting(1, 5)
        vm()
        assertTrue(hub.calls.isEmpty())
    }

    @Test
    fun planSheetLoadsBodyRetriesAndDismisses() = runTest {
        val v = vm()
        hub.detail = HubResult.Failed("boom")
        v.onOpenPlan(plan(1))
        assertEquals(Loadable.Loading, v.state.value.planSheet!!.body)
        runCurrent()
        assertEquals(Loadable.Failed, v.state.value.planSheet!!.body)
        hub.detail = HubResult.Ok(PlanDetailDto(1, "p1", "Draft", "2026-12-06T08:15:00Z", markdown = "# body"))
        v.onRetryPlan()
        runCurrent()
        assertEquals(Loadable.Ready("# body"), v.state.value.planSheet!!.body)
        v.onDismissPlan()
        assertNull(v.state.value.planSheet)
    }

    @Test
    fun panelTabAndExpansionToggles() = runTest {
        val v = vm()
        v.onTogglePanel(); assertTrue(v.state.value.panelOpen)
        v.onClosePanel(); assertTrue(!v.state.value.panelOpen)
        v.onSelectTab(MetaTab.Plans); assertEquals(MetaTab.Plans, v.state.value.selectedTab)
        v.onToggleActivity("a1"); assertEquals(setOf("a1"), v.state.value.expandedCards)
        v.onToggleActivity("a1"); assertTrue(v.state.value.expandedCards.isEmpty())
        v.onToggleNested("a1"); assertEquals(setOf("a1"), v.state.value.expandedNested)
    }

    @Test
    fun aListResultThatLandsAfterANewerPushDoesNotOverwriteIt() = runTest {
        val gate = CompletableDeferred<Unit>()
        hub.agentsGate = gate
        val v = vm() // the agents list call is now suspended
        agentEvents.tryEmit(MetaAgentsEvent.Snapshot("s1", MetaAgentsDto(listOf(node("pushed")))))
        runCurrent()
        gate.complete(Unit) // the older list result (a1) arrives after the push
        runCurrent()
        assertEquals(listOf("pushed"), v.agentIds())
    }

    @Test
    fun closingThePanelAlsoDropsThePlanSheet() = runTest {
        val v = vm()
        v.onTogglePanel()
        v.onOpenPlan(plan(1))
        assertTrue(v.state.value.planSheet != null)
        v.onClosePanel()
        assertTrue(!v.state.value.panelOpen)
        assertNull(v.state.value.planSheet)
        runCurrent() // the cancelled body load must not bring the sheet back
        assertNull(v.state.value.planSheet)
    }

    @Test
    fun aPushedNewDronePublishesOneStartedOnItsOwnTopicOnly() = runTest {
        val bus = AppEventBus()
        val mine = mutableListOf<MetaAgentsEvent.Started>()
        val other = mutableListOf<MetaAgentsEvent.Started>()
        backgroundScope.launch { bus.on<MetaAgentsEvent.Started>(Topics.metaAgents("s1")).collect { mine += it } }
        backgroundScope.launch { bus.on<MetaAgentsEvent.Started>(Topics.metaAgents("s2")).collect { other += it } }
        runCurrent()
        vm { bus.publish(Topics.metaAgents("s1"), it) } // the list result (a1) is history
        assertTrue(mine.isEmpty())
        val explore = AgentNodeDto(id = "e1", subagentId = 3, agentMode = "Explore", status = "Active")
        agentEvents.tryEmit(MetaAgentsEvent.Snapshot("s1", MetaAgentsDto(listOf(node("a1"), node("b1"), explore))))
        runCurrent()
        agentEvents.tryEmit(MetaAgentsEvent.Snapshot("s1", MetaAgentsDto(listOf(node("a1"), node("b1"), explore)))) // same again
        runCurrent()
        assertEquals(listOf("b1"), mine.map { it.node.id })
        assertEquals("s1", mine.single().sessionId)
        assertTrue(other.isEmpty())
    }

    @Test
    fun aNewEpochMakesTheNextListSilent() = runTest {
        val started = mutableListOf<MetaAgentsEvent.Started>()
        val v = vm { started += it }
        hub.agents = HubResult.Ok(MetaAgentsDto(listOf(node("a1"), node("x1"), node("x2"))))
        epoch.value = 2
        runCurrent()
        assertEquals(listOf("a1", "x1", "x2"), v.agentIds())
        assertTrue(started.isEmpty())
        agentEvents.tryEmit(MetaAgentsEvent.Snapshot("s1", MetaAgentsDto(listOf(node("a1"), node("x1"), node("x2"), node("x3")))))
        runCurrent()
        assertEquals(listOf("x3"), started.map { it.node.id })
    }

    // ---- questions (S10.g, C38) ----

    @Test
    fun questionsAreListedAndCounted() = runTest {
        val v = vm()
        assertEquals(listOf("q1", "q2"), v.questionIds())
    }

    @Test
    fun aPushedOpenQuestionIsAddedOrReplacedAndAnAnsweredOrWithdrawnOneRemoved() = runTest {
        val v = vm()
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q3")))
        runCurrent()
        assertEquals(listOf("q1", "q2", "q3"), v.questionIds())
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q3")))
        runCurrent()
        assertEquals(listOf("q1", "q2", "q3"), v.questionIds())
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q1", answered = true)))
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q2", withdrawn = true)))
        runCurrent()
        assertEquals(listOf("q3"), v.questionIds())
    }

    @Test
    fun foreignSessionAndUnrelatedTurnsAreIgnored() = runTest {
        val v = vm()
        sessionEvents.tryEmit(HubEvent.TurnUpserted("other", qTurn("q9")))
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("plain", withdrawn = true).copy(id = "tx")))
        runCurrent()
        assertEquals(listOf("q1", "q2"), v.questionIds())
    }

    @Test
    fun anEmbeddedQuestionTurnRelistsInsteadOfDroppingTheRow() = runTest {
        val v = vm()
        hub.questions = HubResult.Ok(listOf(pq("q1"), pq("q2"), pq("q4")))
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q4", embedded = true)))
        runCurrent()
        assertEquals(listOf("q1", "q2", "q4"), v.questionIds())
    }

    @Test
    fun aRelistThatRacedAPushIsFetchedAgainInsteadOfDropped() = runTest {
        val v = vm()
        val gate = CompletableDeferred<Unit>()
        hub.questionsGate = gate
        hub.questions = HubResult.Ok(listOf(pq("q1"), pq("q2"), pq("q4"))) // the stale snapshot the gated call returns
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q4", embedded = true)))
        runCurrent()
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q1", answered = true))) // lands mid-call
        runCurrent()
        hub.questions = HubResult.Ok(listOf(pq("q2"), pq("q4")))
        gate.complete(Unit)
        runCurrent()
        assertEquals(listOf("q2", "q4"), v.questionIds())
    }

    @Test
    fun aBurstOfEmbeddedQuestionPushesRunsOneRelistLoop() = runTest {
        vm()
        val before = hub.calls.count { it == "questions(s1)" }
        val gate = CompletableDeferred<Unit>()
        hub.questionsGate = gate
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q4", embedded = true)))
        runCurrent() // the first relist is now suspended in the hub
        repeat(10) { sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q$it", embedded = true))); runCurrent() }
        gate.complete(Unit)
        runCurrent()
        // The held call plus one more pass for the pushes that landed during it (was one call per push).
        assertEquals(before + 2, hub.calls.count { it == "questions(s1)" })
    }

    @Test
    fun aPushedQuestionRowKeepsTheFullMessage() = runTest {
        val v = vm()
        val long = "x".repeat(1000)
        sessionEvents.tryEmit(HubEvent.TurnUpserted("s1", qTurn("q3").copy(assistantText = long)))
        runCurrent()
        assertEquals(long, (v.state.value.questions as Loadable.Ready).value.last().message)
    }

    @Test
    fun answeringRemovesTheRowAtOnceAndAnAlreadyAnsweredErrorToo() = runTest {
        val v = vm()
        v.onToggleQuestion("q1")
        assertEquals("q1", v.state.value.expandedQuestion)
        v.onAnswerQuestion("q1", listOf("A"), " ")
        assertTrue("q1" in v.state.value.questionSubmitting)
        runCurrent()
        assertTrue("answer(q1,A,null)" in hub.calls)
        assertEquals(listOf("q2"), v.questionIds())
        assertNull(v.state.value.expandedQuestion)
        assertTrue(v.state.value.questionSubmitting.isEmpty())
        hub.answerResult = HubResult.Failed("HubException: PostUserQuestion: already answered.")
        v.onAnswerQuestion("q2", listOf("B"), null)
        runCurrent()
        assertTrue(v.questionIds().isEmpty())
    }

    @Test
    fun aFailedAnswerKeepsTheRowAndFlagsAnError() = runTest {
        val v = vm()
        hub.answerResult = HubResult.Failed("boom")
        v.onAnswerQuestion("q1", listOf("A"), null)
        runCurrent()
        assertEquals(listOf("q1", "q2"), v.questionIds())
        assertEquals(setOf("q1"), v.state.value.questionErrors)
        assertTrue(v.state.value.questionSubmitting.isEmpty())
    }

    @Test
    fun anOldServerWithoutC38LeavesTheTabEmptyNotFailed() = runTest {
        hub.questions = HubResult.Failed("Method does not exist.")
        val v = vm()
        assertEquals(Loadable.Ready(emptyList<PendingQuestionDto>()), v.state.value.questions)
        hub.questions = HubResult.Failed("boom")
        v.onRetry(); runCurrent()
        assertEquals(Loadable.Ready(emptyList<PendingQuestionDto>()), v.state.value.questions)
    }

    @Test
    fun showInChatClosesThePanelAndAsksForTheScroll() = runTest {
        val v = vm()
        v.onTogglePanel()
        v.onShowQuestionInChat("tq1")
        assertEquals("tq1", v.state.value.scrollToTurn)
        assertTrue(!v.state.value.panelOpen)
        v.onScrolledToTurn()
        assertNull(v.state.value.scrollToTurn)
    }

    @Test
    fun openAgentOpensThePanelOnAgentsWithTheCardExpanded() = runTest {
        val v = vm()
        v.onSelectTab(MetaTab.Plans)
        v.openAgent("a1")
        assertTrue(v.state.value.panelOpen)
        assertEquals(MetaTab.Agents, v.state.value.selectedTab)
        assertEquals(setOf("a1"), v.state.value.expandedCards)
    }

    @Test
    fun clearedViewModelUnsubscribesOnTheAppScope() = runTest {
        val v = vm()
        MetaPanelViewModel::class.java.getDeclaredMethod("onCleared").apply { isAccessible = true }.invoke(v)
        runCurrent()
        assertTrue("unsubscribe" in hub.calls)
    }

    // ---- plan comments (S10.f1-f3) ----

    private val sentMessages = mutableListOf<String>()
    private var sendResult = true
    private var sendGate: CompletableDeferred<Unit>? = null

    private fun TestScope.cvm(): MetaPanelViewModel {
        val v = MetaPanelViewModel("s1", "wd1", hub, agentEvents, planEvents, conn, epoch, this, sendMessage = { text ->
            sentMessages += text
            sendGate?.await()
            sendResult
        })
        runCurrent()
        return v
    }

    private fun MetaPanelViewModel.open(id: Long = 1) = onOpenPlan(plan(id))
    private fun MetaPanelViewModel.drafts(id: Long = 1) = state.value.commentDrafts[CommentTarget.Plan(id)].orEmpty()
    private fun MetaPanelViewModel.comment(selected: String, text: String, id: Long = 1) {
        val t = CommentTarget.Plan(id)
        onCommentStart(t, selected); onEditorChange(t, text); onEditorAdd(t)
    }
    private val plan1 = CommentTarget.Plan(1)
    private val plan2 = CommentTarget.Plan(2)
    private val chat = CommentTarget.Session
    private fun MetaPanelViewModel.chatDrafts() = state.value.commentDrafts[chat].orEmpty()
    private fun MetaPanelViewModel.chatComment(selected: String, text: String, turnId: String = "t1", fromAgent: Boolean = false) {
        onCommentStart(chat, selected, turnId, fromAgent); onEditorChange(chat, text); onEditorAdd(chat)
    }

    @Test
    fun aBlankSelectionDoesNothingAndAddAppendsAnItemAndClosesTheEditor() = runTest {
        val v = cvm()
        v.open()
        v.onCommentStart(plan1, "  \n ")
        assertNull(v.state.value.planSheet!!.comments.editor)
        v.onCommentStart(plan1, "selected\r\ntext")
        assertEquals("selected text", v.state.value.planSheet!!.comments.editor!!.quote)
        v.onEditorChange(plan1, "   ")
        v.onEditorAdd(plan1) // blank: refused
        assertTrue(v.drafts().isEmpty())
        v.onEditorChange(plan1, "  my comment  ")
        v.onEditorAdd(plan1)
        assertNull(v.state.value.planSheet!!.comments.editor)
        assertEquals(listOf(PlanCommentItem(v.drafts().single().id, "selected text", "my comment")), v.drafts())
    }

    @Test
    fun theHeaderButtonQuotesThePlanTitle() = runTest {
        val v = cvm()
        v.open()
        v.onCommentHeader()
        assertEquals("p1", v.state.value.planSheet!!.comments.editor!!.quote)
    }

    @Test
    fun editSavesInPlaceAndRemoveDeletesAndTheLastRemoveDropsTheKey() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        v.comment("b", "two")
        val (first, second) = v.drafts()
        v.onCommentEdit(plan1, first.id)
        assertEquals(first.id, v.state.value.planSheet!!.comments.editor!!.editingId)
        assertEquals("one", v.state.value.planSheet!!.comments.editor!!.text)
        v.onEditorChange(plan1, "one edited")
        v.onEditorAdd(plan1)
        assertEquals(listOf(first.copy(text = "one edited"), second), v.drafts())
        v.onCommentRemove(plan1, first.id)
        assertEquals(listOf(second), v.drafts())
        v.onCommentRemove(plan1, second.id)
        assertTrue(plan1 !in v.state.value.commentDrafts)
    }

    @Test
    fun theDraftSurvivesClosingTheSheetAndAnotherPlanStartsEmpty() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("a", "one")
        v.onDismissPlan()
        assertEquals(1, v.drafts(1).size)
        v.open(2)
        assertTrue(v.drafts(2).isEmpty())
        v.onClosePanel()
        v.open(1)
        assertEquals(1, v.drafts(1).size)
    }

    @Test
    fun discardNeedsConfirmationAndCancelKeepsTheItems() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        v.onDiscardRequest(plan1)
        assertTrue(v.state.value.planSheet!!.comments.confirmDiscard)
        v.onDiscardCancel(plan1)
        assertTrue(!v.state.value.planSheet!!.comments.confirmDiscard)
        assertEquals(1, v.drafts().size)
        v.onDiscardRequest(plan1)
        v.onDiscardConfirm(plan1)
        assertTrue(v.drafts().isEmpty())
        assertTrue(!v.state.value.planSheet!!.comments.confirmDiscard)
    }

    @Test
    fun sendSuccessSendsTheExactBatchOnceClearsTheDraftAndBumpsSentNotice() = runTest {
        val v = cvm()
        v.open()
        v.comment("alpha", "one")
        v.comment("beta", "two")
        val expected = planCommentMessage(1, "p1", v.drafts())
        v.onPendingToggle(plan1)
        v.onCommentsSend(plan1)
        runCurrent()
        assertEquals(listOf(expected), sentMessages)
        assertTrue(v.drafts().isEmpty())
        val sheet = v.state.value.planSheet!!.comments
        assertEquals(1, sheet.sentNotice)
        assertTrue(!sheet.sending && !sheet.showPending && !sheet.sendError)
    }

    @Test
    fun sendFailureKeepsTheItemsFlagsTheErrorAndARetrySucceeds() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        sendResult = false
        v.onCommentsSend(plan1)
        runCurrent()
        assertTrue(v.state.value.planSheet!!.comments.sendError)
        assertTrue(!v.state.value.planSheet!!.comments.sending)
        assertEquals(1, v.drafts().size)
        sendResult = true
        v.onCommentsSend(plan1)
        runCurrent()
        assertEquals(2, sentMessages.size)
        assertEquals(sentMessages[0], sentMessages[1])
        assertTrue(v.drafts().isEmpty())
        assertTrue(!v.state.value.planSheet!!.comments.sendError)
    }

    @Test
    fun everyActionIsIgnoredWhileSendingAndADoubleSendSendsOnce() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend(plan1)
        v.onCommentsSend(plan1)
        runCurrent()
        assertTrue(v.state.value.planSheet!!.comments.sending)
        val id = v.drafts().single().id
        v.onCommentStart(plan1, "x"); v.onCommentHeader(); v.onCommentEdit(plan1, id); v.onCommentRemove(plan1, id)
        v.onPendingToggle(plan1); v.onDiscardRequest(plan1); v.onDiscardConfirm(plan1)
        assertNull(v.state.value.planSheet!!.comments.editor)
        assertEquals(1, v.drafts().size)
        assertTrue(!v.state.value.planSheet!!.comments.showPending && !v.state.value.planSheet!!.comments.confirmDiscard)
        gate.complete(Unit)
        runCurrent()
        assertEquals(1, sentMessages.size)
        assertTrue(v.drafts().isEmpty())
    }

    @Test
    fun thePendingListCanBeClosedWhileSendingButNotOpened() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        v.onPendingToggle(plan1)
        assertTrue(v.state.value.planSheet!!.comments.showPending)
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend(plan1)
        runCurrent()
        v.onPendingToggle(plan1)
        assertTrue(!v.state.value.planSheet!!.comments.showPending)
        v.onPendingToggle(plan1)
        assertTrue(!v.state.value.planSheet!!.comments.showPending)
        gate.complete(Unit)
        runCurrent()
    }

    @Test
    fun aResultAfterTheSheetMovedToAnotherPlanClearsOnlyTheSentDraft() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend(plan1)
        runCurrent()
        v.onDismissPlan()
        v.open(2)
        v.comment("b", "other", 2)
        gate.complete(Unit)
        runCurrent()
        assertTrue(v.drafts(1).isEmpty())
        assertEquals(1, v.drafts(2).size)
        val sheet = v.state.value.planSheet!!
        assertEquals(2L, sheet.planId)
        assertEquals(0, sheet.comments.sentNotice)
        assertTrue(!sheet.comments.sending)
    }

    @Test
    fun reopeningAPlanThatIsStillSendingShowsItAsSendingUntilTheResult() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend(plan1)
        runCurrent()
        v.onDismissPlan()
        v.open(1)
        assertTrue(v.state.value.planSheet!!.comments.sending)
        v.onCommentsSend(plan1) // ignored
        gate.complete(Unit)
        runCurrent()
        assertEquals(1, sentMessages.size)
        assertTrue(!v.state.value.planSheet!!.comments.sending)
        assertEquals(1, v.state.value.planSheet!!.comments.sentNotice)
        assertTrue(v.drafts(1).isEmpty())
    }

    @Test
    fun addIsRefusedWhenTheBatchedMessageWouldPassTheCap() = runTest {
        val v = cvm()
        v.open()
        v.onCommentStart(plan1, "a")
        v.onEditorChange(plan1, "x".repeat(MAX_MESSAGE_CHARS))
        v.onEditorAdd(plan1)
        assertTrue(v.drafts().isEmpty())
        assertTrue(v.state.value.planSheet!!.comments.editor != null)
    }

    @Test
    fun withoutASendPathThereIsNoCommentAffordance() = runTest {
        val v = vm()
        v.onOpenPlan(plan(1))
        assertTrue(!v.state.value.commentsEnabled)
        v.onCommentStart(plan1, "selected")
        v.onCommentHeader()
        assertNull(v.state.value.planSheet!!.comments.editor)
    }

    // ---- Meta chat comments (S6, CommentTarget.Session) ----

    @Test
    fun aChatCommentNeedsATurnIdAndABlankSelectionDoesNothing() = runTest {
        val v = cvm()
        v.onCommentStart(chat, "  \n ", "t1")
        v.onCommentStart(chat, "quoted", null)
        assertNull(v.state.value.chatComments.editor)
        v.onCommentStart(chat, "quoted\r\ntext", "t1", true)
        assertEquals(PlanCommentEditor("quoted text", turnId = "t1", fromAgent = true), v.state.value.chatComments.editor)
        v.onEditorChange(chat, "   ")
        v.onEditorAdd(chat) // blank: refused
        assertTrue(v.chatDrafts().isEmpty())
        v.onEditorChange(chat, "  my comment  ")
        v.onEditorAdd(chat)
        assertNull(v.state.value.chatComments.editor)
        assertEquals(listOf(PlanCommentItem(v.chatDrafts().single().id, "quoted text", "my comment", "t1", true)), v.chatDrafts())
    }

    @Test
    fun chatEditSavesInPlaceKeepingTheTurnAndRemoveDropsTheKeyAtTheEnd() = runTest {
        val v = cvm()
        v.chatComment("a", "one", "t1", false)
        v.chatComment("b", "two", "t2", true)
        val (first, second) = v.chatDrafts()
        v.onCommentEdit(chat, second.id)
        assertEquals(PlanCommentEditor("b", "two", second.id, "t2", true), v.state.value.chatComments.editor)
        v.onEditorChange(chat, "two edited")
        v.onEditorAdd(chat)
        assertEquals(listOf(first, second.copy(text = "two edited")), v.chatDrafts())
        v.onCommentRemove(chat, first.id)
        v.onCommentRemove(chat, second.id)
        assertTrue(chat !in v.state.value.commentDrafts)
        assertTrue(!v.state.value.chatComments.showPending)
    }

    @Test
    fun chatDiscardNeedsConfirmationAndCancelKeepsTheItems() = runTest {
        val v = cvm()
        v.onDiscardRequest(chat) // nothing pending: ignored
        assertTrue(!v.state.value.chatComments.confirmDiscard)
        v.chatComment("a", "one")
        v.onDiscardRequest(chat)
        assertTrue(v.state.value.chatComments.confirmDiscard)
        v.onDiscardCancel(chat)
        assertEquals(1, v.chatDrafts().size)
        v.onDiscardRequest(chat)
        v.onDiscardConfirm(chat)
        assertTrue(v.chatDrafts().isEmpty())
        assertTrue(!v.state.value.chatComments.confirmDiscard)
    }

    @Test
    fun chatSendSendsTheExactSessionBatchOnceAndClearsOnlyTheSessionDraft() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("plan words", "plan comment")
        v.chatComment("alpha", "one", "t1", false)
        v.chatComment("beta", "two", "t2", true)
        val expected = sessionCommentMessage("s1", v.chatDrafts())
        assertEquals(listOf("t1", "t2"), v.chatDrafts().map { it.turnId })
        v.onPendingToggle(chat)
        v.onCommentsSend(chat)
        runCurrent()
        assertEquals(listOf(expected), sentMessages)
        assertTrue(v.chatDrafts().isEmpty())
        val ui = v.state.value.chatComments
        assertEquals(1, ui.sentNotice)
        assertTrue(!ui.sending && !ui.showPending && !ui.sendError)
        // the plan batch and its sheet are untouched
        assertEquals(1, v.drafts().size)
        assertEquals(0, v.state.value.planSheet!!.comments.sentNotice)
    }

    @Test
    fun chatSendFailureKeepsTheItemsAndARetrySends() = runTest {
        val v = cvm()
        v.chatComment("a", "one")
        sendResult = false
        v.onCommentsSend(chat)
        runCurrent()
        assertTrue(v.state.value.chatComments.sendError)
        assertTrue(!v.state.value.chatComments.sending)
        assertEquals(1, v.chatDrafts().size)
        sendResult = true
        v.onCommentsSend(chat)
        runCurrent()
        assertEquals(2, sentMessages.size)
        assertEquals(sentMessages[0], sentMessages[1])
        assertTrue(v.chatDrafts().isEmpty())
        assertTrue(!v.state.value.chatComments.sendError)
    }

    @Test
    fun chatDoubleSendSendsOnceAndEveryChatActionIsIgnoredWhileSending() = runTest {
        val v = cvm()
        v.chatComment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend(chat)
        v.onCommentsSend(chat)
        runCurrent()
        assertTrue(v.state.value.chatComments.sending)
        val id = v.chatDrafts().single().id
        v.onCommentStart(chat, "x", "t9"); v.onCommentEdit(chat, id); v.onCommentRemove(chat, id)
        v.onPendingToggle(chat); v.onDiscardRequest(chat); v.onDiscardConfirm(chat)
        assertNull(v.state.value.chatComments.editor)
        assertEquals(1, v.chatDrafts().size)
        assertTrue(!v.state.value.chatComments.showPending && !v.state.value.chatComments.confirmDiscard)
        gate.complete(Unit)
        runCurrent()
        assertEquals(1, sentMessages.size)
        assertTrue(v.chatDrafts().isEmpty())
    }

    @Test
    fun chatAddIsRefusedWhenTheBatchedMessageWouldPassTheCap() = runTest {
        val v = cvm()
        v.onCommentStart(chat, "a", "t1")
        v.onEditorChange(chat, "x".repeat(MAX_MESSAGE_CHARS))
        v.onEditorAdd(chat)
        assertTrue(v.chatDrafts().isEmpty())
        assertTrue(v.state.value.chatComments.editor != null)
    }

    @Test
    fun aPlanSendDoesNotBlockOrClearTheChatBatchAndTheReverseHolds() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("p", "plan one")
        v.chatComment("c", "chat one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend(plan1)
        runCurrent()
        assertTrue(v.state.value.planSheet!!.comments.sending)
        assertTrue(!v.state.value.chatComments.sending) // chat keeps working while the plan sends
        v.chatComment("d", "chat two")
        assertEquals(2, v.chatDrafts().size)
        gate.complete(Unit)
        runCurrent()
        assertTrue(v.drafts().isEmpty())
        assertEquals(2, v.chatDrafts().size)
        sendGate = null
        v.onCommentsSend(chat)
        runCurrent()
        assertTrue(v.chatDrafts().isEmpty())
        assertEquals(2, sentMessages.size)
        assertTrue(sentMessages[0].startsWith("# Plan comments on"))
        assertTrue(sentMessages[1].startsWith("# Session comments on `metasession:s1`"))
    }

    @Test
    fun theChatBatchSurvivesThePanelClosingAndAPlanTargetIsInertWithoutItsSheet() = runTest {
        val v = cvm()
        v.chatComment("a", "one")
        v.onTogglePanel(); v.onClosePanel()
        assertEquals(1, v.chatDrafts().size)
        v.onCommentStart(plan2, "x") // plan 2's sheet is not open
        assertNull(v.state.value.planSheet)
        v.open(1)
        v.onCommentStart(plan2, "x") // another plan's sheet is open
        assertNull(v.state.value.planSheet!!.comments.editor)
        assertEquals(1, v.chatDrafts().size)
    }

    @Test
    fun withoutASendPathTheChatHasNoCommentAffordance() = runTest {
        val v = vm()
        v.onCommentStart(chat, "selected", "t1")
        assertNull(v.state.value.chatComments.editor)
        assertTrue(!v.state.value.commentsEnabled)
    }

    // ---- F55 Build button ----

    private fun MetaPanelViewModel.build() = state.value.planSheet!!.build

    @Test
    fun buildSendsTheDesktopPromptOnceThenSettlesOnTheBuildingPush() = runTest {
        sendGate = CompletableDeferred()
        val v = cvm()
        v.open()
        runCurrent()
        assertTrue(v.state.value.planBuildShown())
        v.onBuildPlan()
        v.onBuildPlan() // double tap: ignored
        runCurrent()
        assertEquals(PlanBuild.Sending, v.build())
        assertEquals(listOf("Begin build of plan `1` (p1). Call BeginBuildPlan with that planId."), sentMessages)
        sendGate!!.complete(Unit)
        runCurrent()
        assertEquals(PlanBuild.Requested, v.build())
        assertEquals(1, v.state.value.planSheet!!.buildNotice)
        v.onBuildPlan() // requested: ignored until the status moves
        runCurrent()
        assertEquals(1, sentMessages.size)
        planEvents.tryEmit(PlansEvent.Snapshot("wd1", listOf(plan(1).copy(status = "Building"))))
        runCurrent()
        assertEquals(PlanBuild.Idle, v.build())
        assertTrue(!v.state.value.planBuildShown())
    }

    @Test
    fun aReopenedSheetKeepsTheRequestUntilBuildingOrTheTimeout() = runTest {
        val v = cvm()
        v.open()
        runCurrent()
        v.onBuildPlan()
        runCurrent()
        assertEquals(PlanBuild.Requested, v.build())
        v.onDismissPlan()
        v.open()
        runCurrent()
        assertEquals(PlanBuild.Requested, v.build()) // still Draft, but no second prompt
        v.onBuildPlan()
        runCurrent()
        assertEquals(1, sentMessages.size)
        // The Meta Agent never starts it: Build comes back after the timeout.
        advanceTimeBy(BuildRequestTimeoutMs + 1)
        runCurrent()
        assertEquals(PlanBuild.Idle, v.build())
        v.onBuildPlan()
        runCurrent()
        assertEquals(2, sentMessages.size)
    }

    @Test
    fun aFailedBuildShowsTheErrorAndRetries() = runTest {
        sendResult = false
        val v = cvm()
        v.open()
        runCurrent()
        v.onBuildPlan()
        runCurrent()
        assertEquals(PlanBuild.Failed, v.build())
        assertTrue(v.state.value.planBuildShown())
        sendResult = true
        v.onBuildPlan()
        runCurrent()
        assertEquals(PlanBuild.Requested, v.build())
        assertEquals(2, sentMessages.size)
    }

    @Test
    fun buildIsRefusedWhileBuildingDisconnectedOrWithoutASendPath() = runTest {
        hub.detail = HubResult.Ok(PlanDetailDto(1, "p1", "Building", "2026-12-06T08:15:00Z", markdown = "# body"))
        hub.plans = HubResult.Ok(listOf(plan(1).copy(status = "Building")))
        val v = cvm()
        v.open()
        runCurrent()
        v.onBuildPlan()
        runCurrent()
        assertTrue(sentMessages.isEmpty())
        planEvents.tryEmit(PlansEvent.Snapshot("wd1", listOf(plan(1).copy(status = "Completed"))))
        conn.value = ConnState.Offline
        runCurrent()
        v.onBuildPlan()
        runCurrent()
        assertTrue(sentMessages.isEmpty())
        val readOnly = vm()
        readOnly.open()
        runCurrent()
        readOnly.onBuildPlan()
        runCurrent()
        assertTrue(!readOnly.state.value.planBuildShown())
    }
}
