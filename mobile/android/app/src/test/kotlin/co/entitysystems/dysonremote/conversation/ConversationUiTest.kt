package co.entitysystems.dysonremote.conversation

import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.getBoundsInRoot
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.height
import androidx.compose.ui.unit.width
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.assertIsNotSelected
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.performKeyInput
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.test.pressKey
import androidx.compose.ui.test.swipeDown
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import org.junit.Assert.assertFalse
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.protocol.InterimTextDto
import co.entitysystems.dysonremote.protocol.QuestionAnswerDto
import co.entitysystems.dysonremote.protocol.ToolCallDetailDto
import co.entitysystems.dysonremote.protocol.ToolCallDto
import co.entitysystems.dysonremote.protocol.QuestionDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.protocol.TurnImageDto
import co.entitysystems.dysonremote.ui.common.BannerState
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ConversationUiTest {
    @get:Rule
    val compose = createComposeRule()

    /** The markdown library needs Java 21 and unit tests run on 17: render markdown as plain text here. */
    private fun setUi(content: @Composable () -> Unit) {
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { text, mod -> Text(text, mod) }) { DysonTheme(content) }
        }
    }

    private fun card(q: QuestionDto, submitting: Boolean = false, error: Boolean = false, onSubmit: (List<String>, String?) -> Unit = { _, _ -> }) {
        setUi { QuestionCard(q, submitting, error, primary = true, onSubmit = onSubmit) }
    }

    @Test
    fun singleSelectSubmitEnablesOnChoiceAndSendsIt() {
        var got: Pair<List<String>, String?>? = null
        card(QuestionDto("q", "Pick one", listOf("Alpha", "Beta")), onSubmit = { s, c -> got = s to c })
        compose.onNodeWithTag("S7.e").assertIsNotEnabled()
        compose.onNodeWithText("Alpha").performClick()
        compose.onNodeWithText("Beta").performClick() // single select: replaces
        compose.onNodeWithTag("S7.e").assertIsEnabled().performClick()
        assertEquals(listOf("Beta"), got!!.first)
        assertEquals(null, got.second)
    }

    @Test
    fun multiSelectAndCustomText() {
        var got: Pair<List<String>, String?>? = null
        card(QuestionDto("q", "Pick", listOf("A", "B"), multiSelect = true, allowCustomAnswer = true), onSubmit = { s, c -> got = s to c })
        compose.onNodeWithText("A").performClick()
        compose.onNodeWithText("B").performClick()
        compose.onNodeWithTag("S7.d").performTextInput("mine")
        compose.onNodeWithTag("S7.e").performClick()
        assertEquals(listOf("A", "B"), got!!.first)
        assertEquals("mine", got.second)
    }

    @Test
    fun singleSelectTypingCustomClearsChoiceAndPickingChoiceClearsCustom() {
        var got: Pair<List<String>, String?>? = null
        card(QuestionDto("q", "Pick", listOf("A", "B"), allowCustomAnswer = true), onSubmit = { s, c -> got = s to c })
        compose.onNodeWithText("A").performClick()
        compose.onNodeWithTag("S7.d").performTextInput("mine")
        compose.onNodeWithText("A").assertIsNotSelected()
        compose.onNodeWithTag("S7.e").assertIsEnabled().performClick()
        assertEquals(emptyList<String>(), got!!.first)
        assertEquals("mine", got.second)
        compose.onNodeWithText("B").performClick() // picking a choice drops the typed text
        compose.onNodeWithTag("S7.e").performClick()
        assertEquals(listOf("B"), got!!.first)
        assertEquals(null, got.second)
    }

    @Test
    fun customTextAloneEnablesSubmit() {
        card(QuestionDto("q", "Pick", listOf("A"), allowCustomAnswer = true))
        compose.onNodeWithTag("S7.d").performTextInput("x")
        compose.onNodeWithTag("S7.e").assertIsEnabled()
    }

    @Test
    fun submittingLocksControls() {
        card(QuestionDto("q", "Pick", listOf("A")), submitting = true)
        compose.onNodeWithText("Submitting…").assertIsDisplayed()
        compose.onNodeWithTag("S7.e").assertIsNotEnabled()
    }

    @Test
    fun errorIsShownInline() {
        card(QuestionDto("q", "Pick", listOf("A")), error = true)
        compose.onNodeWithText("Couldn't send the answer. Try again.").assertIsDisplayed()
    }

    @Test
    fun answeredIsReadOnly() {
        card(QuestionDto("q", "Pick", listOf("A", "B"), answer = QuestionAnswerDto(listOf("B"), "extra", "2026-01-01T00:00:00Z")))
        compose.onNodeWithText("Answered").assertIsDisplayed()
        compose.onNodeWithText("B").assertIsDisplayed().assertIsSelected() // the chosen option shows as selected
        compose.onNodeWithText("A").assertIsDisplayed().assertIsNotSelected()
        compose.onNodeWithText("• extra").assertIsDisplayed()
        compose.onNodeWithTag("S7.e").assertDoesNotExist()
        compose.onNodeWithTag("S7.d").assertDoesNotExist()
    }

    @Test
    fun answeredMultiSelectShowsEveryChosenOption() {
        card(QuestionDto("q", "Pick", listOf("A", "B", "C"), multiSelect = true, answer = QuestionAnswerDto(listOf("A", "C"), null, "2026-01-01T00:00:00Z")))
        compose.onNodeWithText("A").assertIsSelected()
        compose.onNodeWithText("B").assertIsNotSelected()
        compose.onNodeWithText("C").assertIsSelected()
    }

    @Test
    fun composerFieldIsMultiLineAndEnterNeverSends() {
        var sent = 0
        var text by androidx.compose.runtime.mutableStateOf("")
        compose.setContent { DysonTheme { Composer(text, { text = it }, busy = false, sendEnabled = true, sendTonal = false, showSendError = false, onSend = { sent++ }, onStop = {}) } }
        compose.onNodeWithTag("S6.f.field").performTextInput("one\ntwo")
        compose.onNodeWithTag("S6.f.field").performKeyInput { pressKey(androidx.compose.ui.input.key.Key.Enter) }
        assertEquals(0, sent)
        assertTrue(text.startsWith("one\ntwo"))
    }

    @Test
    fun composerIsOneSlimPillWithAttachAndSendInsideIt() {
        compose.setContent { DysonTheme { Composer("", {}, busy = false, sendEnabled = true, sendTonal = false, showSendError = false, onSend = {}, onStop = {}) } }
        val field = compose.onNodeWithTag("S6.f.field").getBoundsInRoot()
        val attach = compose.onNodeWithTag("S6.f.attach").getBoundsInRoot()
        val send = compose.onNodeWithTag("S6.f.send").getBoundsInRoot()
        assertTrue("empty field is one line, was ${field.height}", field.height <= 64.dp)
        assertTrue("attach sits left of the field", attach.right <= field.left + 1.dp)
        assertTrue("send sits right of the field", send.left >= field.right - 1.dp)
        assertTrue("touch targets are 48dp", attach.width >= 48.dp && send.width >= 48.dp)
    }

    @Test
    fun composerAttachAndModelButtonsAndThumbnails() {
        val model = ModelUiState(
            supported = true,
            current = co.entitysystems.dysonremote.protocol.CurrentModelDto("s", "Sonnet · Anthropic / s", listOf("low"), null, "low"),
        )
        var removed: String? = null
        var modelClicks = 0
        compose.setContent {
            DysonTheme {
                Composer(
                    "", {}, busy = false, sendEnabled = true, sendTonal = false, showSendError = false, onSend = {}, onStop = {},
                    attachments = listOf(PreparedImage("i1", "a.jpg", "QUJD", null)), model = model, onModelClick = { modelClicks++ },
                    onRemoveImage = { removed = it },
                )
            }
        }
        compose.onNodeWithTag("S6.f.attach").assertIsEnabled()
        compose.onNodeWithTag("S6.f.send").assertIsEnabled() // images alone can be sent
        compose.onNodeWithTag("S6.f.model").assertIsDisplayed().performClick()
        compose.onNodeWithText("Sonnet · low").assertExists()
        assertEquals(1, modelClicks)
        compose.onNodeWithTag("S6.f.remove").performClick()
        assertEquals("i1", removed)
    }

    @Test
    fun composerStopShowsOnlyWithoutTextOrImages() {
        compose.setContent {
            DysonTheme {
                Composer("", {}, busy = true, sendEnabled = true, sendTonal = false, showSendError = false, onSend = {}, onStop = {}, attachments = listOf(PreparedImage("i1", "a.jpg", "QUJD", null)))
            }
        }
        compose.onNodeWithTag("S6.f.stop").assertDoesNotExist()
        compose.onNodeWithTag("S6.f.send").assertIsEnabled()
    }

    @Test
    fun modelButtonHiddenWhenUnsupported() {
        compose.setContent { DysonTheme { Composer("", {}, busy = false, sendEnabled = true, sendTonal = false, showSendError = false, onSend = {}, onStop = {}) } }
        compose.onNodeWithTag("S6.f.model").assertDoesNotExist()
    }

    @Test
    fun modelButtonTextUsesTheAliasAndEffort() {
        val c = co.entitysystems.dysonremote.protocol.CurrentModelDto("slug", "Alias · Prov / slug", emptyList(), null, null)
        assertEquals("Alias", modelButtonText(c))
        assertEquals("Alias · high", modelButtonText(c.copy(effort = "high")))
        assertEquals("slug", modelButtonText(c.copy(label = "")))
    }

    @Test
    fun userBubbleShowsImageChip() {
        screen(ConversationUiState(loading = false, turns = listOf(t(1).copy(imageCount = 2), t(2).copy(imageCount = 1, instruction = ""))))
        compose.onNodeWithText("2 images").assertExists()
        compose.onNodeWithText("1 image").assertExists()
    }

    // Follow rule (S6.d / S6.e): pure tracker plus layout-level checks.
    private fun sig(first: String? = "a", last: String? = "z", count: Int = 5, size: Int = 100, near: Boolean = true, end: Int = 1000) =
        FeedSig(first, last, count, size, near, end)

    @Test
    fun nearBottomUsesASmallThreshold() {
        assertTrue(isNearBottom(10, 9, 1040, 1000, 48))
        assertFalse(isNearBottom(10, 9, 1100, 1000, 48))
        assertFalse(isNearBottom(10, 8, 900, 1000, 48)) // last item not even composed
        assertTrue(isNearBottom(0, null, null, 1000, 48))
    }

    @Test
    fun followsAnAppendWhenTheUserWasNearTheBottom() {
        val t = FollowTracker()
        val before = sig()
        t.onSig(null, before)
        assertTrue(t.onSig(before, sig(last = "new", count = 6, near = false))) // the old bottom left the viewport, but they were near
    }

    @Test
    fun followsStreamingGrowthOfTheLastItemOnlyWhenNear() {
        val t = FollowTracker()
        assertTrue(t.onSig(sig(size = 100), sig(size = 160, near = false)))
        val scrolledUp = sig(near = false)
        t.onSig(sig(), scrolledUp) // the user scrolled away
        assertFalse(t.onSig(scrolledUp, sig(size = 240, near = false)))
    }

    @Test
    fun doesNotFollowAnAppendWhenScrolledUp() {
        val t = FollowTracker()
        val up = sig(near = false)
        t.onSig(sig(), up)
        assertFalse(t.onSig(up, sig(last = "new", count = 6, near = false)))
    }

    @Test
    fun prependDoesNotScrollEvenWhenNearTheBottom() {
        val t = FollowTracker()
        assertFalse(t.onSig(sig(), sig(first = "older", count = 55, near = true)))
    }

    @Test
    fun aKeyboardResizeIsNotTheUserLeavingTheBottom() {
        val t = FollowTracker()
        val a = sig()
        t.onSig(null, a)
        t.onSig(a, sig(near = false, end = 600)) // viewport shrank: not a user scroll
        assertTrue(t.following)
    }

    private fun manyTurns(n: Int) = (1..n).map {
        TurnDto(
            id = "t$it", kind = "Normal", instruction = "ask $it", assistantText = "reply $it\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n",
            startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z",
        )
    }

    private fun listState() = compose.onNodeWithTag("S6.d")

    @Test
    fun feedFollowsANewTurnWhileAtTheBottomButNotWhenScrolledUp() {
        var state by androidx.compose.runtime.mutableStateOf(ConversationUiState(loading = false, turns = manyTurns(12)))
        setUi {
            ConversationScreen(
                title = "Session", state = state, banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {},
            )
        }
        compose.waitForIdle()
        compose.onNodeWithText("reply 12", substring = true).assertExists()
        state = state.copy(turns = state.turns + manyTurns(13).last().copy(assistantText = "fresh"))
        compose.waitForIdle()
        compose.onNodeWithText("fresh", substring = true).assertExists() // followed
        listState().performTouchInput { swipeDown(); swipeDown(); swipeDown() }
        compose.waitForIdle()
        state = state.copy(turns = state.turns + manyTurns(14).last().copy(assistantText = "later"))
        compose.waitForIdle()
        compose.onNodeWithText("later", substring = true).assertDoesNotExist() // scrolled up: no jump
        compose.onNodeWithTag("S6.e").assertExists()
    }

    @Test
    fun jumpToLatestLandsAtTheTrueEndEvenWhenTheLastItemIsTallerThanTheViewport() {
        val tall = manyTurns(3).last().copy(assistantText = (1..120).joinToString("\n") { "line $it" })
        val state = ConversationUiState(loading = false, turns = manyTurns(2) + tall)
        screen(state)
        compose.waitForIdle()
        repeat(6) { listState().performTouchInput { swipeDown() } }
        compose.waitForIdle()
        compose.onNodeWithTag("S6.e").assertExists()
        compose.onNodeWithTag("S6.e").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("S6.e").assertDoesNotExist()
        compose.onNodeWithText("line 120", substring = true).assertIsDisplayed()
        val range = listState().fetchSemanticsNode().config[androidx.compose.ui.semantics.SemanticsProperties.VerticalScrollAxisRange]
        assertEquals(range.maxValue(), range.value(), 0.5f) // canScrollForward is false
    }

    @Test
    fun jumpToLatestKeepsHoldingTheEndWhileTheLastBubbleGrowsAfterTheScroll() {
        // Like the markdown renderer: the bubble first composes a one-line placeholder, then the real (tall) body lands later.
        val tall = (1..120).joinToString("\n") { "line $it" }
        val state = ConversationUiState(loading = false, turns = manyTurns(2) + manyTurns(3).last().copy(assistantText = tall))
        compose.setContent {
            CompositionLocalProvider(
                LocalMarkdownRenderer provides { text, mod ->
                    val shown by androidx.compose.runtime.produceState(if (text.startsWith("line")) "…" else text, text) {
                        if (text.startsWith("line")) { kotlinx.coroutines.delay(1500); value = text }
                    }
                    Text(shown, mod)
                },
            ) {
                DysonTheme {
                    ConversationScreen(
                        title = "Session", state = state, banner = BannerState.Hidden, connected = true,
                        onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                        onRetrySend = {}, onLoadOlder = {},
                    )
                }
            }
        }
        compose.waitForIdle()
        repeat(6) { listState().performTouchInput { swipeDown() } }
        compose.waitForIdle()
        compose.onNodeWithTag("S6.e").performClick()
        compose.mainClock.advanceTimeBy(5000)
        compose.waitForIdle()
        compose.onNodeWithTag("S6.e").assertDoesNotExist()
        compose.onNodeWithText("line 120", substring = true).assertIsDisplayed()
    }

    @Test
    fun prependedOlderPageDoesNotMoveTheFeed() {
        var state by androidx.compose.runtime.mutableStateOf(ConversationUiState(loading = false, turns = manyTurns(12).drop(6)))
        setUi {
            ConversationScreen(
                title = "Session", state = state, banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {},
            )
        }
        compose.waitForIdle()
        compose.onNodeWithText("reply 12", substring = true).assertExists()
        state = state.copy(turns = manyTurns(12)) // older turns land at the top
        compose.waitForIdle()
        compose.onNodeWithText("reply 12", substring = true).assertExists() // still at the newest end
        compose.onNodeWithText("reply 1\n", substring = true).assertDoesNotExist()
    }

    @Test
    fun composerSwitchesBetweenSendAndStop() {
        var text = ""
        var sent = 0
        var stopped = 0
        compose.setContent {
            DysonTheme {
                Composer(text, { text = it }, busy = true, sendEnabled = true, sendTonal = false, showSendError = false, onSend = { sent++ }, onStop = { stopped++ })
            }
        }
        compose.onNodeWithTag("S6.f.stop").assertIsDisplayed().performClick()
        assertEquals(1, stopped)
        compose.onNodeWithTag("S6.f.send").assertDoesNotExist()
    }

    @Test
    fun composerSendDisabledWhenEmptyOrNotConnected() {
        compose.setContent {
            DysonTheme { Composer("", {}, busy = false, sendEnabled = true, sendTonal = false, showSendError = false, onSend = {}, onStop = {}) }
        }
        compose.onNodeWithTag("S6.f.send").assertIsNotEnabled()
    }

    @Test
    fun composerSendDisabledWhileDisconnected() {
        compose.setContent {
            DysonTheme { Composer("hi", {}, busy = false, sendEnabled = false, sendTonal = false, showSendError = false, onSend = {}, onStop = {}) }
        }
        compose.onNodeWithTag("S6.f.send").assertIsNotEnabled()
    }

    @Test
    fun composerSendsWhenConnectedWithText() {
        var sent = 0
        compose.setContent {
            DysonTheme { Composer("hi", {}, busy = true, sendEnabled = true, sendTonal = true, showSendError = false, onSend = { sent++ }, onStop = {}) }
        }
        compose.onNodeWithTag("S6.f.send").assertIsEnabled().performClick() // tonal: still enabled
        assertEquals(1, sent)
    }

    @Test
    fun charCountShownNearTheLimit() {
        compose.setContent {
            DysonTheme { Composer("x".repeat(19_500), {}, busy = false, sendEnabled = true, sendTonal = false, showSendError = false, onSend = {}, onStop = {}) }
        }
        compose.onNodeWithText("19500 / 20000").assertIsDisplayed()
    }

    private fun t(n: Int, q: QuestionDto? = null) = TurnDto(
        id = "t$n", kind = "Normal", instruction = "ask $n", assistantText = "reply $n", startedUtc = "2026-01-01T00:00:0${n}Z",
        completedUtc = "2026-01-01T00:01:00Z", question = q,
    )

    private fun chipScreen(chip: AgentChip, onAgentChip: ((String) -> Unit)?) {
        setUi {
            ConversationScreen(
                title = "Session", state = ConversationUiState(loading = false, turns = listOf(t(1)), agentChips = listOf(chip)),
                banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {}, onAgentChip = onAgentChip,
            )
        }
    }

    @Test
    fun agentStartedChipShowsTheFormattedTextAndOpensTheAgent() {
        var opened: String? = null
        chipScreen(AgentChip("g1", 12, "Plan 443 B0", "t1")) { opened = it }
        compose.onNodeWithTag("S6.d7").assertIsDisplayed()
        compose.onNodeWithText("Drone #12 started · Plan 443 B0").assertIsDisplayed()
        compose.onNodeWithTag("S6.d7").performClick()
        assertEquals("g1", opened)
    }

    @Test
    fun untitledAgentStartedChipFallsBack() {
        chipScreen(AgentChip("g1", 7, "  ", "t1")) {}
        compose.onNodeWithText("Drone #7 started").assertIsDisplayed()
    }

    @Test
    fun noAgentChipWithoutTheCallback() {
        chipScreen(AgentChip("g1", 7, "x", "t1"), onAgentChip = null)
        compose.onNodeWithTag("S6.d7").assertDoesNotExist()
    }

    @Test
    fun feedKeysCountChipsAndTheLastKeyFollowsTheLastItem() {
        val chip = AgentChip("g1", 1, null, "t2")
        val two = ConversationUiState(loading = false, turns = listOf(t(1), t(2)))
        assertEquals("t-t2", feedKeys(two).last)
        val withChip = feedKeys(two, listOf(chip))
        assertEquals("agent:g1", withChip.last)
        assertEquals(3, withChip.count)
        assertEquals("agent:g1", feedKeys(two, listOf(AgentChip("g1", 1, null, null))).last) // null anchor: before pending
        assertEquals("p-c1", feedKeys(two.copy(pending = listOf(PendingSend("c1", "x"))), listOf(chip)).last)
    }

    /** A C34c card: the turn's a2ui names the question. */
    private fun cardSurface(q: QuestionDto) = kotlinx.serialization.json.JsonObject(
        mapOf("surfaceId" to kotlinx.serialization.json.JsonPrimitive("dyson_question_" + q.id), "questionId" to kotlinx.serialization.json.JsonPrimitive(q.id)),
    )

    @Test
    fun primaryActionRuleUsesTheLowestVisibleOpenCard() {
        val open = QuestionDto("q1", "?", listOf("A"))
        val answered = QuestionDto("q2", "?", listOf("A"), answer = QuestionAnswerDto(listOf("A"), null, "2026-01-01T00:00:00Z"))
        val turns = listOf(t(1, open).copy(a2ui = cardSurface(open)), t(2, answered).copy(a2ui = cardSurface(answered)), t(3))
        // The card is the k- surface item (C34c); the t- item no longer holds a card.
        assertEquals("q1", lowestVisibleOpenQuestion(listOf("t-t1", "k-t1", "k-t2", "t-t3"), turns))
        assertEquals(null, lowestVisibleOpenQuestion(listOf("t-t1", "k-t2", "t-t3"), turns))
        val two = turns + t(4, QuestionDto("q4", "?", listOf("A"))).let { it.copy(a2ui = cardSurface(it.question!!)) }
        assertEquals("q4", lowestVisibleOpenQuestion(listOf("k-t1", "k-t4"), two))
        // A surface bound to another question, or a turn with no a2ui (old server: the note), is not a card.
        val other = listOf(t(5, open).copy(a2ui = cardSurface(QuestionDto("x", "?"))), t(6, open))
        assertEquals(null, lowestVisibleOpenQuestion(listOf("t-t5", "k-t5", "t-t6", "a-t6"), other))
    }

    private fun screen(state: ConversationUiState, connected: Boolean = true) {
        setUi {
            ConversationScreen(
                title = "Session", state = state, banner = BannerState.Hidden, connected = connected,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {},
            )
        }
    }

    @Test
    fun screenShowsRegionsInOrderAndOpenCardIsPrimary() {
        val open = QuestionDto("q1", "Which?", listOf("A", "B"))
        screen(ConversationUiState(loading = false, turns = listOf(t(1), t(2, open)), busy = true))
        compose.onNodeWithTag("S6").assertIsDisplayed()
        val topBar = compose.onNodeWithTag("S6.a").fetchSemanticsNode().boundsInRoot.top
        val feed = compose.onNodeWithTag("S6.d").fetchSemanticsNode().boundsInRoot.top
        val composer = compose.onNodeWithTag("S6.f").fetchSemanticsNode().boundsInRoot.top
        assertTrue(topBar < feed && feed < composer)
        compose.onNodeWithTag("S6.c").assertIsDisplayed()
        compose.onNodeWithTag("S6.d4").assertExists() // no a2ui (old server): the fallback note, never the native S7 card
        compose.onNodeWithTag("S7").assertDoesNotExist()
        compose.onNodeWithText("reply 2").assertExists() // the feed lands on the newest turn
    }

    @Test
    fun emptyAndFailedStatesRender() {
        screen(ConversationUiState(loading = false))
        compose.onNodeWithText("No messages yet. Send a prompt to start.").assertIsDisplayed()
    }

    @Test
    fun unknownKindRendersAsPlainTextRow() {
        val unknown = TurnDto("u", "SomeFutureKind", instruction = null, assistantText = "**not bold**", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:00:01Z")
        assertEquals(false, isMarkdownKind(unknown.kind))
        screen(ConversationUiState(loading = false, turns = listOf(unknown)))
        compose.onNodeWithText("**not bold**").assertIsDisplayed()
    }

    @Test
    fun anAgentMessageCarriesTheSentByAiMarkAndRoomAroundIt() {
        val t = TurnDto("a", "Normal", instruction = null, assistantText = "hello there", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:00:01Z")
        screen(ConversationUiState(loading = false, turns = listOf(t)))
        val mark = compose.onNodeWithTag("S6.d3a", useUnmergedTree = true)
        mark.assertExists()
        compose.onNodeWithContentDescription("Sent by AI", useUnmergedTree = true).assertExists()
        val msg = compose.onNodeWithTag("S6.d3").getBoundsInRoot()
        assertTrue("the mark sits on the right", mark.getBoundsInRoot().left > msg.left + msg.width / 2)
        assertTrue("12 dp above the text", compose.onNodeWithText("hello there").getBoundsInRoot().top - msg.top >= 12.dp)
    }

    // ---- Meta chat comments (S6.d8, S6.i) ----

    private val commentCalls = mutableListOf<String>()
    private val commentActions = MetaPanelActions(
        onToggle = { commentCalls += "toggle" }, onClose = {}, onSelectTab = { commentCalls += "tab:$it" }, onToggleActivity = {}, onToggleNested = {}, onRetry = {}, onOpenPlan = {}, onRetryPlan = {}, onDismissPlan = {},
        onCommentStart = { target, text, turnId, fromAgent -> commentCalls += "$target|$turnId|$fromAgent|$text" },
        onPendingToggle = { commentCalls += "ptoggle:$it" },
    )

    private fun commentScreen(
        turn: TurnDto,
        enabled: Boolean = true,
        readOnly: Boolean = false,
        drafts: List<PlanCommentItem> = emptyList(),
        withMeta: Boolean = true,
    ) {
        val state = MetaPanelUiState(commentsEnabled = enabled, commentDrafts = if (drafts.isEmpty()) emptyMap() else mapOf(CommentTarget.Session to drafts))
        setUi {
            ConversationScreen(
                title = "Meta", state = ConversationUiState(loading = false, turns = listOf(turn)), banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {},
                meta = if (withMeta) MetaPanelUi(state, commentActions) else null, readOnly = readOnly,
            )
        }
        compose.waitForIdle()
    }

    private fun SemanticsNodeInteraction.customAction() =
        fetchSemanticsNode().config.getOrNull(SemanticsActions.CustomActions)?.firstOrNull { it.label == "Comment" }

    private fun invoke(node: SemanticsNodeInteraction) {
        val action = node.customAction()!!
        compose.runOnUiThread { action.action() }
    }

    @Test
    fun commentableBubblesExposeTheCommentActionWithTheirTurnId() {
        commentScreen(TurnDto("turn-1", "Normal", instruction = "ask it", assistantText = "agent says", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z", comments = listOf("my note")))
        val bubbles = compose.onAllNodesWithTag("S6.d2")
        bubbles.assertCountEquals(2)
        invoke(bubbles[0])
        invoke(bubbles[1])
        invoke(compose.onNodeWithTag("S6.d3"))
        assertEquals(
            listOf(
                "Session|turn-1|false|ask it",
                "Session|turn-1|false|my note",
                "Session|turn-1|true|agent says",
            ),
            commentCalls,
        )
    }

    @Test
    fun aQuestionNoteHasNoCommentActionAndOpensTheQuestionsTab() {
        commentScreen(TurnDto("turn-q", "DisplayInfo", question = QuestionDto("q", "Which?", listOf("A")), startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z"))
        compose.onNodeWithText("Answer this question in Questions").assertExists()
        assertEquals(null, compose.onNodeWithTag("S6.d4").customAction())
        compose.onNodeWithTag("S6.d4").performClick()
        assertEquals(listOf("tab:Questions", "toggle"), commentCalls)
    }

    @Test
    fun withoutACommentPathThereIsNoCommentAction() {
        val turn = TurnDto("turn-1", "Normal", instruction = "ask", assistantText = "reply", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z")
        commentScreen(turn, enabled = false) // Meta root without a send path
        assertEquals(null, compose.onNodeWithTag("S6.d2").customAction())
        assertEquals(null, compose.onNodeWithTag("S6.d3").customAction())
    }

    @Test
    fun anAgentLogHasNoCommentAction() {
        commentScreen(TurnDto("turn-1", "Normal", instruction = "ask", assistantText = "reply", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z"), readOnly = true)
        assertEquals(null, compose.onNodeWithTag("S6.d2").customAction())
        assertEquals(null, compose.onNodeWithTag("S6.d3").customAction())
        compose.onAllNodesWithTag("S6.i").assertCountEquals(0)
    }

    @Test
    fun aNonMetaSessionHasNoCommentAction() {
        commentScreen(TurnDto("turn-1", "Normal", instruction = "ask", assistantText = "reply", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z"), withMeta = false)
        assertEquals(null, compose.onNodeWithTag("S6.d2").customAction())
    }

    @Test
    fun theBubbleShowsOnlyWithPendingComments() {
        val turn = TurnDto("turn-1", "Normal", instruction = "ask", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z")
        commentScreen(turn)
        compose.onAllNodesWithTag("S6.i").assertCountEquals(0)
    }

    @Test
    fun theBubbleShowsTheCountAboveTheComposerAndTogglesTheList() {
        val turn = TurnDto("turn-1", "Normal", instruction = "ask", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z")
        commentScreen(turn, drafts = listOf(PlanCommentItem("i1", "q", "c", "turn-1"), PlanCommentItem("i2", "q2", "c2", "turn-1", true)))
        compose.onNodeWithTag("S6.i").assertIsDisplayed()
        compose.onNodeWithContentDescription("Comments (2), expand").assertExists()
        val bubble = compose.onNodeWithTag("S6.i").fetchSemanticsNode().boundsInRoot
        val composer = compose.onNodeWithTag("S6.f").fetchSemanticsNode().boundsInRoot
        assertTrue("bubble sits above the composer", bubble.bottom <= composer.top + 0.5f)
        compose.onNodeWithTag("S6.i").performClick()
        assertEquals(listOf("ptoggle:Session"), commentCalls)
    }

    @Test
    fun theTopBarHasNoCommentsBadgeAnymore() {
        val turn = TurnDto("turn-1", "Normal", instruction = "ask", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z")
        commentScreen(turn, drafts = listOf(PlanCommentItem("i1", "q", "c", "turn-1")))
        compose.onAllNodesWithTag("S6.a").assertCountEquals(1)
        compose.onNodeWithTag("S6.a").assertIsDisplayed()
        val bar = compose.onNodeWithTag("S6.a").fetchSemanticsNode().boundsInRoot
        val bubble = compose.onNodeWithTag("S6.i").fetchSemanticsNode().boundsInRoot
        assertTrue(bubble.top >= bar.bottom)
    }

    // ---- images in the user bubble (S6.d2b, S6.d2c) ----

    private fun bitmap(color: Int) = android.graphics.Bitmap.createBitmap(8, 8, android.graphics.Bitmap.Config.ARGB_8888).also { it.eraseColor(color) }

    private fun imageScreen(images: List<TurnImageDto>, load: suspend (String) -> android.graphics.Bitmap?) {
        val turn = TurnDto("turn-1", "Normal", instruction = "look", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z", imageCount = images.size, images = images)
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { text, mod -> Text(text, mod) }, LocalChatImageLoader provides load) {
                DysonTheme {
                    ConversationScreen(
                        title = "Session", state = ConversationUiState(loading = false, turns = listOf(turn)), banner = BannerState.Hidden, connected = true,
                        onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                        onRetrySend = {}, onLoadOlder = {},
                    )
                }
            }
        }
        compose.waitForIdle()
    }

    @Test
    fun anImageMessageShowsThumbnailsWithTheFileNameAndOpensAPagingViewer() {
        imageScreen(listOf(TurnImageDto("kitchen.jpg", "https://x/a"), TurnImageDto("garden.png", "https://x/b"))) { bitmap(android.graphics.Color.RED) }
        compose.onAllNodesWithTag("S6.d2b.thumb").assertCountEquals(2)
        compose.onNodeWithContentDescription("kitchen.jpg").assertExists()
        compose.onAllNodesWithTag("S6.d2a").assertCountEquals(0) // the count chip is replaced by the pictures
        compose.onAllNodesWithTag("S6.d2c").assertCountEquals(0)
        compose.onAllNodesWithTag("S6.d2b.thumb")[1].performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("S6.d2c").assertIsDisplayed()
        compose.onNodeWithText("2 / 2", useUnmergedTree = true).assertExists() // opened on the tapped image
        compose.onNodeWithTag("S6.d2c.close").performClick()
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.d2c").assertCountEquals(0)
    }

    @Test
    fun theViewerCloseButtonDismissesIt() {
        val turn = TurnDto("turn-1", "Normal", instruction = "look", startedUtc = "2026-01-01T00:00:00Z", imageCount = 1, images = listOf(TurnImageDto("a.png", "https://x/a")))
        compose.setContent {
            CompositionLocalProvider(LocalChatImageLoader provides { bitmap(android.graphics.Color.BLUE) }) {
                DysonTheme { ChatImages(turn.images) }
            }
        }
        compose.waitForIdle()
        compose.onNodeWithTag("S6.d2b.thumb").performClick()
        compose.waitForIdle()
        compose.onNodeWithTag("S6.d2c").assertIsDisplayed()
        compose.onNodeWithTag("S6.d2c.close").performClick() // Back / outside tap go through the same onDismissRequest (a Dialog window owns Back)
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.d2c").assertCountEquals(0)
    }

    @Test
    fun aFailedOrExpiredImageKeepsTheImageCaption() {
        imageScreen(listOf(TurnImageDto("gone.png", "https://x/expired"), TurnImageDto("none.png", null))) { null }
        compose.onAllNodesWithTag("S6.d2b.failed", useUnmergedTree = true).assertCountEquals(2)
        compose.onAllNodesWithText("1 image", useUnmergedTree = true).assertCountEquals(2)
        compose.onAllNodesWithTag("S6.d2b.thumb")[0].performClick() // nothing to expand
        compose.onAllNodesWithTag("S6.d2c").assertCountEquals(0)
    }

    @Test
    fun withoutUrlsTheCountChipStays() {
        imageScreen(listOf(TurnImageDto("a.png", null), TurnImageDto("b.png", null))) { null }
        compose.onAllNodesWithTag("S6.d2b").assertCountEquals(0)
        compose.onNodeWithTag("S6.d2a").assertExists()
    }

    // ---- tool log (S6.d9, F43) ----

    private fun tc(n: Int, status: String = "Completed", round: Int = 0) =
        ToolCallDto(callId = "c$n", name = "ReadFile", round = round, status = status, summary = "summary $n", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:00:01Z")

    private fun logTurn(calls: List<ToolCallDto>, done: Boolean = false, interim: List<InterimTextDto> = emptyList()) = TurnDto(
        id = "turn-1", kind = "Normal", instruction = "ask", assistantText = null, startedUtc = "2026-01-01T00:00:00Z",
        completedUtc = if (done) "2026-01-01T00:01:00Z" else null, toolCallCount = calls.size, toolCalls = calls, interimTexts = interim,
    )

    private fun actionsWith(onToggleCall: (String, String) -> Unit = { _, _ -> }, onToggleTurnLog: (String) -> Unit = {}) =
        ConversationActions({}, {}, {}, {}, {}, {}, {}, onToggleCall, onToggleTurnLog)

    private fun logScreen(state: () -> ConversationUiState, actions: ConversationActions = actionsWith()) {
        setUi {
            ConversationScreen(
                title = "Session", state = state(), banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {}, actions = actions,
            )
        }
        compose.waitForIdle()
    }

    @Test
    fun classicSessionShowsRowsAndInterimTextWithTheirTags() {
        val t = logTurn(listOf(tc(1), tc(2, "Failed"), tc(3, "Queued")), interim = listOf(InterimTextDto(0, "let me look")))
        logScreen({ ConversationUiState(loading = false, turns = listOf(t)) })
        compose.onAllNodesWithTag("S6.d9a").assertCountEquals(3)
        compose.onNodeWithText("let me look").assertExists()
        compose.onNodeWithTag("S6.d9i").assertExists()
        compose.onNodeWithText("summary 1").assertExists()
        compose.onAllNodesWithTag("S6.d9b").assertCountEquals(0)
        val row = compose.onAllNodesWithTag("S6.d9a")[0].fetchSemanticsNode()
        assertTrue(row.config[androidx.compose.ui.semantics.SemanticsProperties.StateDescription].startsWith("Completed"))
    }

    @Test
    fun tappingARowAsksToToggleItAndAnExpandedRowShowsItsDetail() {
        var toggled: Pair<String, String>? = null
        val t = logTurn(listOf(tc(1)))
        var state by androidx.compose.runtime.mutableStateOf(ConversationUiState(loading = false, turns = listOf(t)))
        logScreen({ state }, actionsWith(onToggleCall = { turn, call -> toggled = turn to call; state = state.copy(expandedCalls = setOf(toolCallKey(turn, call))) }))
        compose.onNodeWithTag("S6.d9a").performClick()
        assertEquals("turn-1" to "c1", toggled)
        compose.onNodeWithTag("S6.d9b").assertExists() // Loading: spinner until the detail lands
        val dto = ToolCallDetailDto(callId = "c1", name = "ReadFile", status = "Completed", argumentsJson = "{\"path\":\"a\"}", result = "file body", resultTruncated = true)
        state = state.copy(toolDetails = mapOf(toolCallKey("turn-1", "c1") to DetailState.Loaded(dto, "{\n    \"path\": \"a\"\n}", "Completed")))
        compose.waitForIdle()
        compose.onNodeWithText("file body").assertExists()
        compose.onNodeWithText("Truncated, showing the first 64K characters").assertExists()
    }

    @Test
    fun anOlderCompletedTurnShowsOnlyItsHeaderAndTheHeaderToggles() {
        var logToggled: String? = null
        val old = logTurn(listOf(tc(1), tc(2)), done = true)
        val newest = old.copy(id = "turn-2", toolCalls = listOf(tc(3)), toolCallCount = 1)
        logScreen({ ConversationUiState(loading = false, turns = listOf(old, newest)) }, actionsWith(onToggleTurnLog = { logToggled = it }))
        compose.onAllNodesWithTag("S6.d9a").assertCountEquals(1) // only the newest turn's row
        compose.onNodeWithText("2 tool calls").assertExists()
        compose.onNodeWithTag("S6.d9h").performClick()
        assertEquals("turn-1", logToggled)
    }

    @Test
    fun detailCopiesArgsAndResultToTheClipboardAsSensitive() {
        val call = tc(1)
        val dto = ToolCallDetailDto(callId = "c1", name = "ReadFile", argumentsJson = "{}", result = "secret result")
        setUi { ToolCallDetail(call, DetailState.Loaded(dto, "{ }", "Completed")) }
        compose.onNodeWithText("Copy result").performClick()
        compose.waitForIdle()
        val cm = androidx.test.core.app.ApplicationProvider.getApplicationContext<android.content.Context>()
            .getSystemService(android.content.Context.CLIPBOARD_SERVICE) as android.content.ClipboardManager
        assertEquals("secret result", cm.primaryClip!!.getItemAt(0).text.toString())
        assertTrue(cm.primaryClip!!.description.extras!!.getBoolean(android.content.ClipDescription.EXTRA_IS_SENSITIVE))
        compose.onNodeWithText("Copy arguments").performClick()
        compose.waitForIdle()
        assertEquals("{ }", cm.primaryClip!!.getItemAt(0).text.toString())
    }

    @Test
    fun redactedAndUnavailableDetailsShowTheirNotes() {
        setUi { ToolCallDetail(tc(1).copy(redacted = true), DetailState.Loading) }
        compose.onNodeWithText("Withheld: this call may contain secrets.").assertExists()
    }

    @Test
    fun unavailableDetailKeepsThePreview() {
        setUi { ToolCallDetail(tc(1).copy(resultPreview = "first line"), DetailState.Unavailable) }
        compose.onNodeWithText("Details are not available from this desktop.").assertExists()
        compose.onNodeWithText("first line").assertExists()
    }

    @Test
    fun aMetaRootHasNoToolLog() {
        val t = logTurn(listOf(tc(1), tc(2)), done = true, interim = listOf(InterimTextDto(0, "hmm")))
        commentScreen(t.copy(assistantText = "reply"))
        compose.onAllNodesWithTag("S6.d9").assertCountEquals(0)
        compose.onAllNodesWithTag("S6.d9a").assertCountEquals(0)
        compose.onAllNodesWithTag("S6.d9h").assertCountEquals(0)
        compose.onNodeWithTag("S6.d3").assertExists()
    }

    @Test
    fun toolLogFollowsANewRowNearTheBottomButNotWhenScrolledUp() {
        var state by androidx.compose.runtime.mutableStateOf(ConversationUiState(loading = false, turns = listOf(logTurn((1..300).map { tc(it) }))))
        logScreen({ state })
        compose.onNodeWithText("summary 300").assertExists() // landed at the end
        fun add(n: Int) { state = state.copy(turns = listOf(logTurn((1..n).map { tc(it) }))) }
        add(301)
        compose.waitForIdle()
        compose.onNodeWithText("summary 301").assertExists() // followed
        listState().performTouchInput { swipeDown(); swipeDown(); swipeDown() }
        compose.waitForIdle()
        add(302)
        compose.waitForIdle()
        compose.onNodeWithText("summary 302").assertDoesNotExist() // scrolled up: no jump
        compose.onNodeWithTag("S6.e").assertExists()
    }

    @Test
    fun durationsAreFormatted() {
        assertEquals("0.4 s", formatToolDuration(400))
        assertEquals("12 s", formatToolDuration(12_900))
        assertEquals("1 m 05 s", formatToolDuration(65_000))
    }

    @Test
    fun pendingAndFailedBubblesShow() {
        screen(
            ConversationUiState(
                loading = false,
                pending = listOf(PendingSend("c1", "sending one"), PendingSend("c2", "queued one", queued = true), PendingSend("c3", "bad one", failed = true)),
            ),
        )
        compose.onNodeWithText("Sending…").assertIsDisplayed()
        compose.onNodeWithText("Queued").assertIsDisplayed()
        compose.onNodeWithText("Couldn't send", substring = false).assertExists()
    }
}
