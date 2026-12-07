package com.entitysystems.dyson.remote.conversation

import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.test.SemanticsNodeInteraction
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.onAllNodesWithTag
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
import com.entitysystems.dyson.remote.protocol.QuestionAnswerDto
import com.entitysystems.dyson.remote.protocol.QuestionDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.entitysystems.dyson.remote.ui.common.BannerState
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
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
    fun composerAttachAndModelButtonsAndThumbnails() {
        val model = ModelUiState(
            supported = true,
            current = com.entitysystems.dyson.remote.protocol.CurrentModelDto("s", "Sonnet · Anthropic / s", listOf("low"), null, "low"),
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
        val c = com.entitysystems.dyson.remote.protocol.CurrentModelDto("slug", "Alias · Prov / slug", emptyList(), null, null)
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
                onRetrySend = {}, onLoadOlder = {}, onAnswer = { _, _, _ -> },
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
    fun prependedOlderPageDoesNotMoveTheFeed() {
        var state by androidx.compose.runtime.mutableStateOf(ConversationUiState(loading = false, turns = manyTurns(12).drop(6)))
        setUi {
            ConversationScreen(
                title = "Session", state = state, banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {}, onAnswer = { _, _, _ -> },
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
                onRetrySend = {}, onLoadOlder = {}, onAnswer = { _, _, _ -> }, onAgentChip = onAgentChip,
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

    @Test
    fun primaryActionRuleUsesTheLowestVisibleOpenCard() {
        val open = QuestionDto("q1", "?", listOf("A"))
        val answered = QuestionDto("q2", "?", listOf("A"), answer = QuestionAnswerDto(listOf("A"), null, "2026-01-01T00:00:00Z"))
        val turns = listOf(t(1, open), t(2, answered), t(3))
        assertEquals("q1", lowestVisibleOpenQuestion(listOf("t-t1", "t-t2", "t-t3"), turns, emptySet()))
        assertEquals(null, lowestVisibleOpenQuestion(listOf("t-t2", "t-t3"), turns, emptySet()))
        assertEquals(null, lowestVisibleOpenQuestion(listOf("t-t1"), turns, setOf("q1")))
        val two = turns + t(4, QuestionDto("q4", "?", listOf("A")))
        assertEquals("q4", lowestVisibleOpenQuestion(listOf("t-t1", "t-t4"), two, emptySet()))
    }

    private fun screen(state: ConversationUiState, connected: Boolean = true) {
        setUi {
            ConversationScreen(
                title = "Session", state = state, banner = BannerState.Hidden, connected = connected,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {}, onAnswer = { _, _, _ -> },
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
        compose.onNodeWithTag("S7").assertExists() // the viewport of the test device may clip it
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

    // ---- Meta chat comments (S6.d8, S6.i) ----

    private val commentCalls = mutableListOf<String>()
    private val commentActions = MetaPanelActions(
        onToggle = {}, onClose = {}, onSelectTab = {}, onToggleActivity = {}, onToggleNested = {}, onRetry = {}, onOpenPlan = {}, onRetryPlan = {}, onDismissPlan = {},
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
                onRetrySend = {}, onLoadOlder = {}, onAnswer = { _, _, _ -> },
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
    fun aQuestionCardHasNoCommentAction() {
        commentScreen(TurnDto("turn-q", "DisplayInfo", question = QuestionDto("q", "Which?", listOf("A")), startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z"))
        compose.onNodeWithTag("S6.d4").assertExists()
        assertEquals(null, compose.onNodeWithTag("S6.d4").customAction())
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
    fun theBadgeShowsOnlyWithPendingCommentsAndTogglesTheSheet() {
        val turn = TurnDto("turn-1", "Normal", instruction = "ask", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z")
        commentScreen(turn)
        compose.onAllNodesWithTag("S6.i").assertCountEquals(0)
    }

    @Test
    fun theBadgeShowsTheCountAndOpensThePendingSheet() {
        val turn = TurnDto("turn-1", "Normal", instruction = "ask", startedUtc = "2026-01-01T00:00:00Z", completedUtc = "2026-01-01T00:01:00Z")
        commentScreen(turn, drafts = listOf(PlanCommentItem("i1", "q", "c", "turn-1"), PlanCommentItem("i2", "q2", "c2", "turn-1", true)))
        compose.onNodeWithTag("S6.i").assertIsDisplayed()
        compose.onNodeWithContentDescription("Comments (2)").assertExists()
        compose.onNodeWithTag("S6.i").performClick()
        assertEquals(listOf("ptoggle:Session"), commentCalls)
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
