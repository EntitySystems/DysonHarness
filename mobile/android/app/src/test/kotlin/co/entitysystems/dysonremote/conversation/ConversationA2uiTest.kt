package co.entitysystems.dysonremote.conversation

import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.assert
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsNotSelected
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.isSelectable
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.a2ui.A2uiContext
import co.entitysystems.dysonremote.a2ui.A2uiTestSupport
import co.entitysystems.dysonremote.files.FuncRoute
import co.entitysystems.dysonremote.hub.ConnState
import co.entitysystems.dysonremote.hub.HubEvent
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.protocol.A2uiActionResult
import co.entitysystems.dysonremote.protocol.ConversationDto
import co.entitysystems.dysonremote.protocol.CurrentModelDto
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.ImageUploadDto
import co.entitysystems.dysonremote.protocol.PipelineCardDto
import co.entitysystems.dysonremote.protocol.QuestionAnswerDto
import co.entitysystems.dysonremote.protocol.QuestionDto
import co.entitysystems.dysonremote.protocol.SendPromptResult
import co.entitysystems.dysonremote.protocol.SessionModelDto
import co.entitysystems.dysonremote.protocol.ToolCallDetailDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.testing.Fixtures
import co.entitysystems.dysonremote.ui.common.BannerState
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

private fun a2uiTurn(id: String, surface: JsonObject? = null, question: QuestionDto? = null, embedded: Boolean = false) = TurnDto(
    id = id, kind = "Normal", instruction = "ask $id", assistantText = "reply $id", startedUtc = "2026-01-01T00:00:00Z",
    completedUtc = "2026-01-01T00:01:00Z", a2ui = surface, question = question, questionEmbedded = embedded,
)

private fun surface(questionId: String? = null): JsonObject =
    JsonObject(buildMap {
        put("surfaceId", JsonPrimitive("s"))
        put("revision", JsonPrimitive(1))
        if (questionId != null) put("questionId", JsonPrimitive(questionId))
    })

/** The feed model and the func handler of the A2UI integration (pure, no layout). */
class A2uiFeedModelTest {
    private fun state(vararg turns: TurnDto) = ConversationUiState(loading = false, turns = turns.toList())

    @Test
    fun aSurfaceIsItsOwnItemAfterTheTurnItemsAndBeforeActionsOnAMetaRoot() {
        val t = a2uiTurn("a", surface())
        val entries = feedEntries(state(t), emptyList(), showToolLog = false)
        assertEquals(listOf("t-a", "k-a"), entries.map { it.key })
        assertEquals("a2ui", entries[1].type)
        assertTrue(entries[1] is FeedEntry.Surface)
    }

    @Test
    fun aClassicTurnPutsTheSurfaceAfterItsTail() {
        val t = a2uiTurn("a", surface()).copy(
            toolCalls = listOf(co.entitysystems.dysonremote.protocol.ToolCallDto(callId = "c1", name = "ReadFile", round = 0, status = "Completed")),
            toolCallCount = 1,
        )
        assertEquals(listOf("t-a", "c-a-c1", "a-a", "k-a"), feedEntries(state(t), emptyList(), showToolLog = true).map { it.key })
    }

    @Test
    fun aTurnWithoutASurfaceHasNoSurfaceItemAndFeedKeysFollowTheEntries() {
        val with = state(a2uiTurn("a", surface()))
        assertEquals("k-a", feedKeys(with).last)
        assertEquals(2, feedKeys(with).count)
        val deleted = state(a2uiTurn("a", surface()).copy(a2ui = null))
        assertEquals(listOf("t-a"), feedEntries(deleted).map { it.key })
        assertEquals("t-a", feedKeys(deleted).last)
    }

    @Test
    fun theBindingIsOpenUntilTheBoundQuestionHasAnAnswer() {
        val open = QuestionDto("q1", "Pick", listOf("A"))
        val answered = open.copy(answer = QuestionAnswerDto(listOf("A"), null, "2026-01-01T00:02:00Z"))
        assertEquals(A2uiBinding(questionBound = false, answered = false), a2uiBinding(surface(), emptyList()))
        assertEquals(A2uiBinding(true, false), a2uiBinding(surface("q1"), listOf(a2uiTurn("a", question = open))))
        assertEquals(A2uiBinding(true, true), a2uiBinding(surface("q1"), listOf(a2uiTurn("a", question = answered))))
        // The bound question is not in the loaded turns (embedded turn omits it): still bound, not known answered.
        assertEquals(A2uiBinding(true, false), a2uiBinding(surface("q1"), listOf(a2uiTurn("a"))))
    }

    @Test
    fun aFuncGoesThroughFuncRouterAndAnUnrunnableOneIsDropped() {
        val got = mutableListOf<FuncRoute>()
        val handler = a2uiFuncHandler { got += it }
        handler("open_plan:7")
        handler("open_plan:abc")
        handler("rm -rf")
        assertEquals(listOf<FuncRoute>(FuncRoute.OpenPlan(7)), got)
        a2uiFuncHandler(null)("open_plan:7") // no handler: no crash
    }

    @Test
    fun theA2uiConversationFixtureYieldsOneSurfaceItemAndNoQuestionCardForTheEmbeddedTurn() {
        val turns = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-a2ui.json")).turns
        val entries = feedEntries(state(*turns.toTypedArray()), emptyList(), showToolLog = false)
        assertEquals(listOf(turns[0].id), entries.filterIsInstance<FeedEntry.Surface>().map { it.turn.id })
        assertTrue(turns[1].questionEmbedded && turns[1].question == null)
    }

    @Test
    fun aQuestionTurnWithItsCardHasOnlyTheSurfaceAndOneWithoutACardKeepsTheNoteTail() {
        val q = QuestionDto("q1", "Pick", listOf("A"))
        val calls = listOf(co.entitysystems.dysonremote.protocol.ToolCallDto(callId = "c1", name = "ReadFile", round = 0, status = "Completed"))
        val carded = a2uiTurn("a", surface("q1"), question = q).copy(assistantText = null)
        assertEquals(listOf("t-a", "k-a"), feedEntries(state(carded), emptyList(), showToolLog = false).map { it.key })
        // A split turn: the card is the surface item, so no tail item is left for the question.
        val split = carded.copy(toolCalls = calls, toolCallCount = 1)
        assertEquals(listOf("t-a", "c-a-c1", "k-a"), feedEntries(state(split), emptyList(), showToolLog = true).map { it.key })
        // An old server (no card): the tail keeps the note.
        val oldServer = split.copy(a2ui = null)
        assertEquals(listOf("t-a", "c-a-c1", "a-a"), feedEntries(state(oldServer), emptyList(), showToolLog = true).map { it.key })
    }
}

private class A2uiFakeHub : ConversationHub {
    val calls = mutableListOf<String>()
    var turns = listOf(a2uiTurn("t1", surface("q1")))
    val since = mutableMapOf<String, HubResult<ConversationDto>>()
    var actionResult: HubResult<A2uiActionResult> = HubResult.Ok(A2uiActionResult(true))
    var pipeline: HubResult<PipelineCardDto> = HubResult.Ok(PipelineCardDto(isActive = true))
    var submits = 0
    var lastModel: JsonObject? = null

    override suspend fun subscribe(sessionId: String): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun unsubscribe(sessionId: String): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?): HubResult<ConversationDto> {
        calls += "get(since=$sinceTurnId)"
        return if (sinceTurnId != null) since[sinceTurnId] ?: HubResult.Ok(ConversationDto(emptyList())) else HubResult.Ok(ConversationDto(turns))
    }
    override suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?): HubResult<SendPromptResult> = HubResult.NotConnected
    override suspend fun sendPromptWithImages(sessionId: String, text: String?, clientMessageId: String?, images: List<ImageUploadDto>): HubResult<SendPromptResult> = HubResult.NotConnected
    override suspend fun cancelPrompt(sessionId: String): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun getSessionModel(sessionId: String): HubResult<SessionModelDto> = HubResult.Failed("model_switch_unsupported")
    override suspend fun setSessionModel(sessionId: String, slug: String, effort: String?): HubResult<SessionModelDto> = HubResult.NotConnected
    override suspend fun getToolCall(sessionId: String, turnId: String, callId: String): HubResult<ToolCallDetailDto> = HubResult.NotConnected
    override suspend fun submitA2uiAction(sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject): HubResult<A2uiActionResult> {
        submits++
        lastModel = localModel
        calls += "submit($turnId,$surfaceId,$sourceComponentId)"
        return actionResult
    }
    override suspend fun getPipelineCard(sessionId: String, turnId: String, componentId: String): HubResult<PipelineCardDto> {
        calls += "pipeline($turnId,$componentId)"
        return pipeline
    }
}

@OptIn(ExperimentalCoroutinesApi::class)
class ConversationA2uiViewModelTest {
    private val hub = A2uiFakeHub()
    private val events = MutableSharedFlow<HubEvent>(extraBufferCapacity = 16)
    private val conn = MutableStateFlow<ConnState>(ConnState.Connected)
    private val epoch = MutableStateFlow(1)
    private val model = JsonObject(mapOf("note" to JsonPrimitive("ship it")))

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun TestScope.vm(): ConversationViewModel {
        val v = ConversationViewModel("s1", hub, events, conn, epoch, this, workDispatcher = StandardTestDispatcher(testScheduler))
        runCurrent()
        return v
    }

    @Test
    fun anActionIsSubmittedWithTheModelThenTheTurnIsCaughtUp() = runTest {
        val v = vm()
        hub.since["t1"] = HubResult.Ok(ConversationDto(listOf(a2uiTurn("t1", surface("q1")).copy(assistantText = "answered"))))
        v.onA2uiAction("t1", "s", "submit", model)
        assertTrue("t1" in v.state.value.a2uiBusy)
        runCurrent()
        assertEquals(model, hub.lastModel)
        assertTrue("submit(t1,s,submit)" in hub.calls)
        assertTrue(v.state.value.a2uiBusy.isEmpty())
        assertNull(v.state.value.a2uiErrors["t1"])
        assertEquals("answered", v.state.value.turns.single().assistantText)
    }

    @Test
    fun aSecondActionWhileOneIsInFlightIsIgnored() = runTest {
        val v = vm()
        v.onA2uiAction("t1", "s", "submit", model)
        v.onA2uiAction("t1", "s", "submit", model)
        runCurrent()
        assertEquals(1, hub.submits)
    }

    @Test
    fun aRejectedActionKeepsTheServerDetailAndAnotherActionClearsIt() = runTest {
        val v = vm()
        hub.actionResult = HubResult.Failed("An unexpected error occurred: HubException: checks_failed: Pick a value.")
        v.onA2uiAction("t1", "s", "submit", model)
        runCurrent()
        assertEquals("checks_failed: Pick a value", v.state.value.a2uiErrors["t1"])
        assertFalse("t1" in v.state.value.a2uiBusy)
        hub.actionResult = HubResult.Ok(A2uiActionResult(true))
        v.onA2uiAction("t1", "s", "submit", model)
        assertNull(v.state.value.a2uiErrors["t1"])
        runCurrent()
    }

    @Test
    fun anAlreadyAnsweredActionRefetchesTheTurnWithoutAnError() = runTest {
        val v = vm()
        hub.since["t1"] = HubResult.Ok(ConversationDto(listOf(a2uiTurn("t1", surface("q1")).copy(assistantText = "fresh"))))
        hub.actionResult = HubResult.Failed("HubException: already answered")
        v.onA2uiAction("t1", "s", "submit", model)
        runCurrent()
        assertTrue("get(since=t1)" in hub.calls)
        assertNull(v.state.value.a2uiErrors["t1"])
        assertTrue(v.state.value.a2uiBusy.isEmpty())
        assertEquals("fresh", v.state.value.turns.single().assistantText)
    }

    @Test
    fun anOldServerWithoutTheMethodShowsTheUnavailableKey() = runTest {
        val v = vm()
        hub.actionResult = HubResult.Failed("Method does not exist")
        v.onA2uiAction("t1", "s", "submit", model)
        runCurrent()
        assertEquals(A2UI_UNAVAILABLE, v.state.value.a2uiErrors["t1"])
    }

    @Test
    fun pipelineCardDelegatesToTheHub() = runTest {
        val v = vm()
        val r = v.pipelineCard("t1", "run")
        assertTrue((r as HubResult.Ok).value.isActive)
        assertTrue("pipeline(t1,run)" in hub.calls)
    }
}

/** The surface item inside the real feed (Robolectric). */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ConversationA2uiUiTest {
    @get:Rule
    val compose = createComposeRule()

    private fun setUi(state: ConversationUiState, ctx: ((TurnDto) -> A2uiContext)?) {
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { text, mod -> Text(text, mod) }) {
                DysonTheme { Screen(state, ctx) }
            }
        }
    }

    @Composable
    private fun Screen(state: ConversationUiState, ctx: ((TurnDto) -> A2uiContext)?) = ConversationScreen(
        title = "Session", state = state, banner = BannerState.Hidden, connected = true,
        onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
        onRetrySend = {}, onLoadOlder = {}, a2uiContext = ctx,
    )

    private fun badgeTurn() = a2uiTurn("a", A2uiTestSupport.exampleSurface("Badge"))

    @Test
    fun aSurfaceRendersInTheFeedWhenTheScreenHasAContext() {
        var asked: String? = null
        setUi(ConversationUiState(loading = false, turns = listOf(badgeTurn()))) { t -> asked = t.id; A2uiContext.Inert }
        compose.waitForIdle()
        compose.onNodeWithTag("S6.k").assertExists()
        assertEquals("a", asked)
    }

    @Test
    fun noContextRendersNoSurface() {
        setUi(ConversationUiState(loading = false, turns = listOf(badgeTurn())), null)
        compose.waitForIdle()
        compose.onNodeWithTag("S6.k").assertDoesNotExist()
    }

    @Test
    fun anEmbeddedQuestionTurnShowsNoQuestionCardOfItsOwn() {
        setUi(ConversationUiState(loading = false, turns = listOf(a2uiTurn("a", embedded = true))), { A2uiContext.Inert })
        compose.waitForIdle()
        compose.onNodeWithTag("S6.d4").assertDoesNotExist()
    }

    private fun questionCardTurn() =
        DysonJson.decodeFromString<TurnDto>(DysonJson.parseToJsonElement(Fixtures.text("hub-event-turn-upserted-question-card.json")).jsonArray[1].toString())

    @Test
    fun aQuestionTurnIsDrawnOnceByItsA2uiCard() {
        setUi(ConversationUiState(loading = false, turns = listOf(questionCardTurn())), { A2uiContext.Preview })
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.k").assertCountEquals(1)
        compose.onNodeWithTag("S6.d4").assertDoesNotExist()
        compose.onNodeWithTag("a2ui:ChoicePicker").assertExists()
        compose.onNodeWithTag("a2ui:Button").assertExists()
    }

    @Test
    fun aQuestionTurnFromAnOldServerShowsTheNote() {
        setUi(ConversationUiState(loading = false, turns = listOf(questionCardTurn().copy(a2ui = null))), { A2uiContext.Preview })
        compose.waitForIdle()
        compose.onNodeWithTag("S6.d4").assertExists()
        compose.onNodeWithText("Answer this question in Questions").assertExists()
    }

    @Test
    fun typingOtherClearsThePickAndPickingClearsOther() {
        setUi(ConversationUiState(loading = false, turns = listOf(questionCardTurn())), { A2uiContext.Preview })
        compose.waitForIdle()
        compose.onNodeWithText("eu-west").performClick()
        compose.onNode(hasText("eu-west") and isSelectable()).assertIsSelected()
        compose.onNodeWithTag("a2ui:TextField.input").performTextInput("x")
        compose.onNode(hasText("eu-west") and isSelectable()).assertIsNotSelected()
        compose.onNodeWithText("us-east").performClick()
        compose.onNodeWithTag("a2ui:TextField.input").assert(hasText("x").not())
    }
}
