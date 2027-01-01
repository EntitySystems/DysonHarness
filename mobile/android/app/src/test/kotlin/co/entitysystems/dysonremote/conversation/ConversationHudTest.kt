package co.entitysystems.dysonremote.conversation

import co.entitysystems.dysonremote.a2ui.A2uiEmbeddedQuestion
import co.entitysystems.dysonremote.a2ui.parseA2uiSurface
import co.entitysystems.dysonremote.hub.ConnState
import co.entitysystems.dysonremote.hub.HubEvent
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.protocol.A2uiActionResult
import co.entitysystems.dysonremote.protocol.ConversationDto
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.a2uiMedia
import co.entitysystems.dysonremote.protocol.a2uiMediaError
import co.entitysystems.dysonremote.protocol.ImageUploadDto
import co.entitysystems.dysonremote.protocol.MetaHudDto
import co.entitysystems.dysonremote.protocol.SendPromptResult
import co.entitysystems.dysonremote.protocol.SessionModelDto
import co.entitysystems.dysonremote.protocol.ToolCallDetailDto
import kotlinx.coroutines.CompletableDeferred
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
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/** A C45 HUD surface with every kind the deny-list used to drop: a QuestionSlot with its C34c card and C37-decorated media. */
private const val HUD_SURFACE = """{"surfaceId":"meta_hud_surface","revision":4,"dataModel":{},
"components":[{"id":"root","component":"Column","children":["slot","img","clip"]},
{"id":"slot","component":"QuestionSlot","questionId":"q1"},
{"id":"img","component":"Image","path":"a.png","@media":{"token":"mt-1","contentType":"image/png","size":10,"kind":"image"}},
{"id":"clip","component":"AudioPlayer","path":"a.mp3","@mediaError":"File not found"}],
"embeddedQuestions":[{"id":"q1","question":"Pick?","choices":["A"],"card":{"surfaceId":"dyson_question_q1","questionId":"q1","components":[{"id":"root","component":"Text","text":"Pick?"}],"dataModel":{},"revision":1}}]}"""

private fun hud(rev: Int, turn: String = "h1") = MetaHudDto(turn, buildJsonObject { put("surfaceId", "meta_hud_surface"); put("revision", rev) })

private class HudHub : ConversationHub {
    val calls = mutableListOf<String>()
    var hudResult: HubResult<MetaHudDto?> = HubResult.Ok(hud(1))
    var gate: CompletableDeferred<Unit>? = null
    override suspend fun subscribe(sessionId: String): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun unsubscribe(sessionId: String): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun getConversation(sessionId: String, beforeTurnId: String?, sinceTurnId: String?, limit: Int?): HubResult<ConversationDto> {
        if (sinceTurnId != null) calls += "getConversation(since=$sinceTurnId)"
        return HubResult.Ok(ConversationDto(emptyList()))
    }
    override suspend fun submitA2uiAction(sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JsonObject): HubResult<A2uiActionResult> {
        calls += "submit($turnId,$surfaceId)"
        return HubResult.Ok(A2uiActionResult(true))
    }
    override suspend fun sendPrompt(sessionId: String, text: String, clientMessageId: String?): HubResult<SendPromptResult> = HubResult.NotConnected
    override suspend fun sendPromptWithImages(sessionId: String, text: String?, clientMessageId: String?, images: List<ImageUploadDto>): HubResult<SendPromptResult> =
        HubResult.NotConnected
    override suspend fun cancelPrompt(sessionId: String): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun answerQuestion(sessionId: String, questionId: String, selected: List<String>, customText: String?): HubResult<Unit> = HubResult.Ok(Unit)
    override suspend fun getSessionModel(sessionId: String): HubResult<SessionModelDto> = HubResult.Failed("model_switch_unsupported")
    override suspend fun setSessionModel(sessionId: String, slug: String, effort: String?): HubResult<SessionModelDto> = HubResult.NotConnected
    override suspend fun getToolCall(sessionId: String, turnId: String, callId: String): HubResult<ToolCallDetailDto> = HubResult.NotConnected
    override suspend fun getMetaHud(sessionId: String): HubResult<MetaHudDto?> {
        calls += "getMetaHud($sessionId)"
        gate?.await()
        return hudResult
    }
}

@OptIn(ExperimentalCoroutinesApi::class)
class ConversationHudTest {
    private val hub = HudHub()
    private val events = MutableSharedFlow<HubEvent>(extraBufferCapacity = 16)
    private val hudEvents = MutableSharedFlow<HubEvent.MetaHudChanged>(extraBufferCapacity = 16)
    private val conn = MutableStateFlow<ConnState>(ConnState.Connected)
    private val epoch = MutableStateFlow(1)

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun TestScope.vm(meta: Boolean = true): ConversationViewModel {
        val v = ConversationViewModel(
            "s1", hub, events, conn, epoch, this, metaHud = if (meta) hudEvents else null,
            workDispatcher = StandardTestDispatcher(testScheduler),
        )
        runCurrent()
        return v
    }

    @Test
    fun loadsOnSubscribeThenFollowsPushesAndANullPushClears() = runTest {
        val v = vm()
        assertEquals(listOf("getMetaHud(s1)"), hub.calls)
        assertEquals(hud(1), v.hud.value)
        assertTrue(v.hudLoaded.value)
        hudEvents.emit(HubEvent.MetaHudChanged("other", hud(9)))
        hudEvents.emit(HubEvent.MetaHudChanged("s1", hud(2)))
        runCurrent()
        assertEquals(2, v.hud.value!!.revision)
        hudEvents.emit(HubEvent.MetaHudChanged("s1", null))
        runCurrent()
        assertNull(v.hud.value)
    }

    @Test
    fun reloadsOnReconnectBecauseTheBusHasNoReplay() = runTest {
        val v = vm()
        hub.hudResult = HubResult.Ok(hud(5))
        conn.value = ConnState.Reconnecting(1, 1)
        runCurrent()
        epoch.value = 2
        conn.value = ConnState.Connected
        runCurrent()
        assertEquals(2, hub.calls.size)
        assertEquals(5, v.hud.value!!.revision)
    }

    @Test
    fun anOldServerWithoutGetMetaHudIsSilentlyNoHud() = runTest {
        hub.hudResult = HubResult.Failed("Failed to invoke 'GetMetaHud' due to an error on the server. HubException: Method does not exist.")
        val v = vm()
        assertNull(v.hud.value)
        assertTrue(v.hudLoaded.value)
        assertFalse(v.state.value.error)
    }

    @Test
    fun aPushDuringTheLoadWinsOverTheOlderAnswer() = runTest {
        hub.gate = CompletableDeferred()
        val v = vm()
        hudEvents.emit(HubEvent.MetaHudChanged("s1", hud(4)))
        runCurrent()
        hub.gate!!.complete(Unit)
        runCurrent()
        assertEquals(4, v.hud.value!!.revision)
    }

    @Test
    fun withoutAHudFlowThereIsNoCall() = runTest {
        val v = vm(meta = false)
        assertTrue(hub.calls.isEmpty())
        assertNull(v.hud.value)
    }

    @Test
    fun aSameRevisionRePushWithAChangedEmbeddedQuestionReplacesTheHud() = runTest {
        val v = vm()
        val open = MetaHudDto("h1", DysonJson.parseToJsonElement(HUD_SURFACE).jsonObject)
        val answered = MetaHudDto("h1", DysonJson.parseToJsonElement(HUD_SURFACE.replace("\"choices\"", "\"answer\":{\"selected\":[\"A\"],\"answeredUtc\":\"2026-12-16T10:00:00Z\"},\"choices\"")).jsonObject)
        hudEvents.emit(HubEvent.MetaHudChanged("s1", open))
        runCurrent()
        hudEvents.emit(HubEvent.MetaHudChanged("s1", answered))
        runCurrent()
        assertEquals(answered, v.hud.value)
        assertEquals(open.revision, v.hud.value!!.revision)
        assertFalse(isNewHudRevision("h1" to open.revision, "h1" to answered.revision)) // same revision: no auto-open
    }

    @Test
    fun aHudQuestionSlotCardActionReloadsTheHudNotAConversationPage() = runTest {
        val v = vm()
        hub.hudResult = HubResult.Ok(hud(1).copy(surface = buildJsonObject { put("surfaceId", "meta_hud_surface"); put("revision", 1); put("answered", true) }))
        v.onA2uiAction("h1", "dyson_question_q1", "submit", buildJsonObject {})
        runCurrent()
        assertEquals(listOf("getMetaHud(s1)", "submit(h1,dyson_question_q1)", "getMetaHud(s1)"), hub.calls)
        assertEquals(hub.hudResult, HubResult.Ok(v.hud.value))
        assertTrue(v.state.value.a2uiBusy.isEmpty())
        assertNull(v.state.value.a2uiErrors["h1"])
    }

    @Test
    fun theHudSurfaceParsesItsEmbeddedQuestionCardAndMedia() {
        val data = parseA2uiSurface(DysonJson.parseToJsonElement(HUD_SURFACE).jsonObject)
        val q = data.embedded["q1"] as A2uiEmbeddedQuestion.Present
        assertEquals("dyson_question_q1", (q.card!!["surfaceId"] as JsonPrimitive).content)
        assertEquals("mt-1", data.components.getValue("img").a2uiMedia()!!.token)
        assertEquals("File not found", data.components.getValue("clip").a2uiMediaError())
    }

    @Test
    fun autoOpenFollowsTheEngineRevisionRule() {
        assertFalse(isNewHudRevision(null, "a" to 1)) // first observation: a reload stays collapsed
        assertFalse(isNewHudRevision("a" to 1, "a" to 1))
        assertFalse(isNewHudRevision("a" to 2, "a" to 1))
        assertTrue(isNewHudRevision("a" to 1, "a" to 2))
        assertTrue(isNewHudRevision("a" to 5, "b" to 1))
        assertTrue(isNewHudRevision("" to -1, "a" to 1)) // created after a cleared/absent observation
        assertFalse(isNewHudRevision("a" to 1, null))
        assertEquals(3, MetaHudDto("t", buildJsonObject { put("revision", JsonPrimitive(3)) }).revision)
    }

    @Test
    fun manualModeNeverAutoOpens() {
        assertTrue(shouldAutoOpenHud(manual = false, "a" to 1, "a" to 2)) // Auto: newer revision opens
        assertTrue(shouldAutoOpenHud(manual = false, "" to -1, "a" to 1))
        assertFalse(shouldAutoOpenHud(manual = true, "a" to 1, "a" to 2)) // Manual: never
        assertFalse(shouldAutoOpenHud(manual = true, "a" to 5, "b" to 1))
        assertFalse(shouldAutoOpenHud(manual = false, null, "a" to 1)) // first observation: never
        assertFalse(shouldAutoOpenHud(manual = true, null, "a" to 1))
        assertFalse(shouldAutoOpenHud(manual = false, "a" to 1, "a" to 1))
    }
}
