package com.entitysystems.dyson.remote.conversation

import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.MetaAgentsEvent
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.events.PlansEvent
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubResult
import com.entitysystems.dyson.remote.protocol.AgentNodeDto
import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDetailDto
import com.entitysystems.dyson.remote.protocol.PlanDto
import kotlinx.coroutines.CompletableDeferred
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
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

private fun node(id: String) = AgentNodeDto(id = id, subagentId = 1, agentMode = "Drone", status = "Active")
private fun plan(id: Long) = PlanDto(id = id, title = "p$id", status = "Draft", updatedUtc = "2026-12-06T08:15:00Z")

private class FakeMetaHub : MetaPanelHub {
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

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun TestScope.vm(publishStarted: (MetaAgentsEvent.Started) -> Unit = {}): MetaPanelViewModel {
        val v = MetaPanelViewModel("s1", "wd1", hub, agentEvents, planEvents, conn, epoch, this, publishStarted)
        runCurrent()
        return v
    }

    private fun MetaPanelViewModel.agentIds() = ((state.value.agents as Loadable.Ready).value).map { it.id }
    private fun MetaPanelViewModel.planIds() = ((state.value.plans as Loadable.Ready).value).map { it.id }

    @Test
    fun connectSubscribesThenListsBoth() = runTest {
        val v = vm()
        assertEquals("subscribe", hub.calls.first())
        assertEquals(setOf("agents(s1)", "plans(wd1)"), hub.calls.drop(1).toSet())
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
        assertEquals(before + 3, hub.calls.size)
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
    private fun MetaPanelViewModel.drafts(id: Long = 1) = state.value.commentDrafts[id].orEmpty()
    private fun MetaPanelViewModel.comment(selected: String, text: String) {
        onCommentStart(selected); onEditorChange(text); onEditorAdd()
    }

    @Test
    fun aBlankSelectionDoesNothingAndAddAppendsAnItemAndClosesTheEditor() = runTest {
        val v = cvm()
        v.open()
        v.onCommentStart("  \n ")
        assertNull(v.state.value.planSheet!!.editor)
        v.onCommentStart("selected\r\ntext")
        assertEquals("selected text", v.state.value.planSheet!!.editor!!.quote)
        v.onEditorChange("   ")
        v.onEditorAdd() // blank: refused
        assertTrue(v.drafts().isEmpty())
        v.onEditorChange("  my comment  ")
        v.onEditorAdd()
        assertNull(v.state.value.planSheet!!.editor)
        assertEquals(listOf(PlanCommentItem(v.drafts().single().id, "selected text", "my comment")), v.drafts())
    }

    @Test
    fun theHeaderButtonQuotesThePlanTitle() = runTest {
        val v = cvm()
        v.open()
        v.onCommentHeader()
        assertEquals("p1", v.state.value.planSheet!!.editor!!.quote)
    }

    @Test
    fun editSavesInPlaceAndRemoveDeletesAndTheLastRemoveDropsTheKey() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        v.comment("b", "two")
        val (first, second) = v.drafts()
        v.onCommentEdit(first.id)
        assertEquals(first.id, v.state.value.planSheet!!.editor!!.editingId)
        assertEquals("one", v.state.value.planSheet!!.editor!!.text)
        v.onEditorChange("one edited")
        v.onEditorAdd()
        assertEquals(listOf(first.copy(text = "one edited"), second), v.drafts())
        v.onCommentRemove(first.id)
        assertEquals(listOf(second), v.drafts())
        v.onCommentRemove(second.id)
        assertTrue(1L !in v.state.value.commentDrafts)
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
        v.onDiscardRequest()
        assertTrue(v.state.value.planSheet!!.confirmDiscard)
        v.onDiscardCancel()
        assertTrue(!v.state.value.planSheet!!.confirmDiscard)
        assertEquals(1, v.drafts().size)
        v.onDiscardRequest()
        v.onDiscardConfirm()
        assertTrue(v.drafts().isEmpty())
        assertTrue(!v.state.value.planSheet!!.confirmDiscard)
    }

    @Test
    fun sendSuccessSendsTheExactBatchOnceClearsTheDraftAndBumpsSentNotice() = runTest {
        val v = cvm()
        v.open()
        v.comment("alpha", "one")
        v.comment("beta", "two")
        val expected = planCommentMessage(1, "p1", v.drafts())
        v.onPendingToggle()
        v.onCommentsSend()
        runCurrent()
        assertEquals(listOf(expected), sentMessages)
        assertTrue(v.drafts().isEmpty())
        val sheet = v.state.value.planSheet!!
        assertEquals(1, sheet.sentNotice)
        assertTrue(!sheet.sending && !sheet.showPending && !sheet.sendError)
    }

    @Test
    fun sendFailureKeepsTheItemsFlagsTheErrorAndARetrySucceeds() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        sendResult = false
        v.onCommentsSend()
        runCurrent()
        assertTrue(v.state.value.planSheet!!.sendError)
        assertTrue(!v.state.value.planSheet!!.sending)
        assertEquals(1, v.drafts().size)
        sendResult = true
        v.onCommentsSend()
        runCurrent()
        assertEquals(2, sentMessages.size)
        assertEquals(sentMessages[0], sentMessages[1])
        assertTrue(v.drafts().isEmpty())
        assertTrue(!v.state.value.planSheet!!.sendError)
    }

    @Test
    fun everyActionIsIgnoredWhileSendingAndADoubleSendSendsOnce() = runTest {
        val v = cvm()
        v.open()
        v.comment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend()
        v.onCommentsSend()
        runCurrent()
        assertTrue(v.state.value.planSheet!!.sending)
        val id = v.drafts().single().id
        v.onCommentStart("x"); v.onCommentHeader(); v.onCommentEdit(id); v.onCommentRemove(id)
        v.onPendingToggle(); v.onDiscardRequest(); v.onDiscardConfirm()
        assertNull(v.state.value.planSheet!!.editor)
        assertEquals(1, v.drafts().size)
        assertTrue(!v.state.value.planSheet!!.showPending && !v.state.value.planSheet!!.confirmDiscard)
        gate.complete(Unit)
        runCurrent()
        assertEquals(1, sentMessages.size)
        assertTrue(v.drafts().isEmpty())
    }

    @Test
    fun aResultAfterTheSheetMovedToAnotherPlanClearsOnlyTheSentDraft() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend()
        runCurrent()
        v.onDismissPlan()
        v.open(2)
        v.comment("b", "other")
        gate.complete(Unit)
        runCurrent()
        assertTrue(v.drafts(1).isEmpty())
        assertEquals(1, v.drafts(2).size)
        val sheet = v.state.value.planSheet!!
        assertEquals(2L, sheet.planId)
        assertEquals(0, sheet.sentNotice)
        assertTrue(!sheet.sending)
    }

    @Test
    fun reopeningAPlanThatIsStillSendingShowsItAsSendingUntilTheResult() = runTest {
        val v = cvm()
        v.open(1)
        v.comment("a", "one")
        val gate = CompletableDeferred<Unit>()
        sendGate = gate
        v.onCommentsSend()
        runCurrent()
        v.onDismissPlan()
        v.open(1)
        assertTrue(v.state.value.planSheet!!.sending)
        v.onCommentsSend() // ignored
        gate.complete(Unit)
        runCurrent()
        assertEquals(1, sentMessages.size)
        assertTrue(!v.state.value.planSheet!!.sending)
        assertEquals(1, v.state.value.planSheet!!.sentNotice)
        assertTrue(v.drafts(1).isEmpty())
    }

    @Test
    fun addIsRefusedWhenTheBatchedMessageWouldPassTheCap() = runTest {
        val v = cvm()
        v.open()
        v.onCommentStart("a")
        v.onEditorChange("x".repeat(MAX_MESSAGE_CHARS))
        v.onEditorAdd()
        assertTrue(v.drafts().isEmpty())
        assertTrue(v.state.value.planSheet!!.editor != null)
    }

    @Test
    fun withoutASendPathThereIsNoCommentAffordance() = runTest {
        val v = vm()
        v.onOpenPlan(plan(1))
        assertTrue(!v.state.value.commentsEnabled)
        v.onCommentStart("selected")
        v.onCommentHeader()
        assertNull(v.state.value.planSheet!!.editor)
    }
}
