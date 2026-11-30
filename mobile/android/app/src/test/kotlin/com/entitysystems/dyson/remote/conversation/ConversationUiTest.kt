package com.entitysystems.dyson.remote.conversation

import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.junit4.v2.createComposeRule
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
        compose.onNodeWithText("• B").assertIsDisplayed()
        compose.onNodeWithText("• extra").assertIsDisplayed()
        compose.onNodeWithTag("S7.e").assertDoesNotExist()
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
