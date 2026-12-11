package co.entitysystems.dysonremote.conversation

import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.ui.test.assertContentDescriptionEquals
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onAllNodesWithContentDescription
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.test.click
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.compose.ui.test.performTouchInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import co.entitysystems.dysonremote.protocol.PendingQuestionDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.protocol.QuestionDto
import co.entitysystems.dysonremote.ui.common.BannerState
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

private fun agent(
    id: String,
    n: Int,
    mode: String = "Drone",
    status: String = "Active",
    running: Boolean = false,
    model: String? = null,
    activity: String? = null,
    todos: Pair<Int, Int>? = null,
    children: List<AgentNodeDto> = emptyList(),
    title: String? = "Agent $id",
) = AgentNodeDto(id, n, mode, title, status, running, model, activity, todos?.first, todos?.second, children)

private fun plan(id: Long, status: String = "Draft", archived: Boolean = false) =
    PlanDto(id, "Plan $id", status, "2026-12-06T08:15:00Z", if (archived) "2026-11-28T12:00:00Z" else null)

private fun pendingQ(id: String) =
    PendingQuestionDto("turn-$id", "Body of $id", "2026-12-06T08:15:00Z", QuestionDto(id, "Which one for $id?", listOf("Alpha", "Beta")))

private class Recorder {
    val calls = mutableListOf<String>()
    val actions = MetaPanelActions(
        onToggle = { calls += "toggle" },
        onClose = { calls += "close" },
        onSelectTab = { calls += "tab:$it" },
        onToggleActivity = { calls += "activity:$it" },
        onToggleNested = { calls += "nested:$it" },
        onRetry = { calls += "retry" },
        onOpenPlan = { calls += "open:${it.id}" },
        onRetryPlan = { calls += "retryPlan" },
        onDismissPlan = { calls += "dismiss" },
        onBuildPlan = { calls += "build" },
        onToggleQuestion = { calls += "qtoggle:$it" },
        onAnswerQuestion = { id, sel, custom -> calls += "answer:$id:${sel.joinToString("|")}:$custom" },
        onShowQuestionInChat = { calls += "qchat:$it" },
        onOpenAgent = { calls += "agent:${it.id}" },
        onCommentStart = { _, text, _, _ -> calls += "cstart:$text" },
        onCommentHeader = { calls += "cheader" },
        onCommentEdit = { _, id -> calls += "cedit:$id" },
        onEditorChange = { _, text -> calls += "echange:$text" },
        onEditorCancel = { calls += "ecancel" },
        onEditorAdd = { calls += "eadd" },
        onCommentRemove = { _, id -> calls += "cremove:$id" },
        onPendingToggle = { calls += "ptoggle" },
        onCommentsSend = { calls += "csend" },
        onDiscardRequest = { calls += "drequest" },
        onDiscardCancel = { calls += "dcancel" },
        onDiscardConfirm = { calls += "dconfirm" },
    )
}

class MetaPanelHelpersTest {
    @Test
    fun agentKindFollowsTheDesktopModeNames() {
        assertEquals(AgentKind.Drone, agentKind("Drone"))
        assertEquals(AgentKind.Drone, agentKind("Meta Agent Drone"))
        assertEquals(AgentKind.Explore, agentKind("Explore"))
        assertEquals(AgentKind.Review, agentKind("Dyson Bug Review"))
        assertEquals(AgentKind.Review, agentKind("Security Review"))
        assertEquals(AgentKind.Other, agentKind("Work"))
    }


    @Test
    fun archivedPlansAreSplitOffKeepingServerOrder() {
        val (active, archived) = splitPlans(listOf(plan(3), plan(2, archived = true), plan(1)))
        assertEquals(listOf(3L, 1L), active.map { it.id })
        assertEquals(listOf(2L), archived.map { it.id })
    }
}

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class MetaPanelUiTest {
    @get:Rule
    val compose = createComposeRule()

    private val rec = Recorder()

    /** The markdown library needs Java 21 and unit tests run on 17: render markdown as plain text here. */
    private fun setUi(content: @Composable () -> Unit) {
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { text, mod -> Text(text, mod) }) { DysonTheme(content) }
        }
    }

    private fun panel(state: MetaPanelUiState) = setUi { MetaPanelContent(state, rec.actions) }

    private fun screen(title: String, meta: MetaPanelUi?) = setUi {
        ConversationScreen(
            title = title, state = ConversationUiState(loading = false), banner = BannerState.Hidden, connected = true,
            onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
            onRetrySend = {}, onLoadOlder = {}, meta = meta,
        )
    }

    private val sample = listOf(
        agent("a", 3, running = true, model = "Sonnet 5.5", activity = "Editing DysonRemoteHub.cs", todos = 2 to 5, children = listOf(
            agent("c1", 4, mode = "Explore", status = "Completed", title = "Find writers"),
            agent("c2", 5, running = true, activity = "Running tests", model = "Opus"),
        )),
    )

    @Test
    fun noMetaMeansNoToggleAndTheTitleIsShown() {
        screen("Fix build", meta = null)
        compose.onAllNodesWithTag("S6.g").assertCountEquals(0)
        compose.onNodeWithText("Fix build").assertIsDisplayed()
    }

    @Test
    fun metaRootShowsTheToggleAndItCallsBack() {
        screen("Meta - DysonHarness", MetaPanelUi(MetaPanelUiState(), rec.actions))
        compose.onNodeWithText("Meta - DysonHarness").assertIsDisplayed()
        compose.onNodeWithTag("S6.g").assertIsDisplayed().performClick()
        assertEquals(listOf("toggle"), rec.calls)
    }

    @Test
    fun compactWidthOpensTheDrawerWithHeaderAndTabs() {
        screen("Meta - X", MetaPanelUi(MetaPanelUiState(panelOpen = true, agents = Loadable.Ready(sample), plans = Loadable.Ready(emptyList())), rec.actions))
        compose.waitForIdle()
        compose.onNodeWithTag("S10.a").assertIsDisplayed()
        compose.onNodeWithTag("S10.b").assertIsDisplayed()
        compose.onNodeWithText("Agents (1)").assertIsDisplayed()
        compose.onNodeWithText("Plans (0)").assertIsDisplayed()
    }

    @Test
    fun compactDrawerScrimTapReportsClose() {
        screen("Meta - X", MetaPanelUi(MetaPanelUiState(panelOpen = true, agents = Loadable.Ready(sample)), rec.actions))
        compose.waitForIdle()
        // The sheet covers the scrim's centre: tap the strip the sheet leaves at the start edge.
        compose.onNodeWithContentDescription("Close navigation menu").performTouchInput { click(Offset(4f, centerY)) }
        compose.waitForIdle()
        assertEquals(listOf("close"), rec.calls)
    }

    @Test
    fun closedPanelHasNoNodes() {
        screen("Meta - X", MetaPanelUi(MetaPanelUiState(panelOpen = false), rec.actions))
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10.a").assertCountEquals(0)
    }

    @Test
    @Config(sdk = [35], qualifiers = "w900dp-h700dp")
    fun wideWidthShowsAPermanentPaneOnlyWhileOpen() {
        screen("Meta - X", MetaPanelUi(MetaPanelUiState(panelOpen = true, agents = Loadable.Ready(sample)), rec.actions))
        compose.waitForIdle()
        compose.onNodeWithTag("S10").assertIsDisplayed()
        compose.onNodeWithTag("S10.a").assertIsDisplayed()
    }

    @Test
    @Config(sdk = [35], qualifiers = "w900dp-h700dp")
    fun widePaneIsAbsentWhileClosed() {
        screen("Meta - X", MetaPanelUi(MetaPanelUiState(panelOpen = false), rec.actions))
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10").assertCountEquals(0)
        compose.onNodeWithTag("S6.g").assertIsDisplayed()
    }

    @Test
    fun closeButtonAndTabsCallBack() {
        panel(MetaPanelUiState(agents = Loadable.Ready(sample), plans = Loadable.Ready(listOf(plan(1)))))
        compose.onNodeWithTag("S10.a.close").performClick()
        compose.onNodeWithTag("S10.b.plans").performClick()
        assertEquals(listOf("close", "tab:Plans"), rec.calls)
    }

    @Test
    fun cardsAndRowsShowTheStatusBadgeAndWordWithoutTheRunningEdge() {
        val agents = listOf(
            agent("r", 1, running = true, todos = 2 to 5),
            agent("d", 2, status = "Completed", children = listOf(
                agent("f", 3, status = "Failed", mode = "Explore", title = "Find it"),
                agent("b", 4, status = "Blocked", activity = "Waiting for key"),
            )),
        )
        panel(MetaPanelUiState(agents = Loadable.Ready(agents)))
        compose.onAllNodesWithTag("S10.c1.meta", useUnmergedTree = true)[0].assertTextEquals("Drone · Running")
        compose.onAllNodesWithTag("S10.c1.meta", useUnmergedTree = true)[1].assertTextEquals("Drone · Done")
        compose.onNodeWithText("Explore · Failed", useUnmergedTree = true).assertExists()
        compose.onNodeWithText("Drone · Blocked · Waiting for key", useUnmergedTree = true).assertExists()
        for (cue in listOf("running", "completed", "failed", "blocked")) {
            compose.onAllNodesWithTag("S10.c.badge.$cue", useUnmergedTree = true).assertCountEquals(1)
        }
        // TalkBack names follow the desktop AccessibleName.
        compose.onAllNodesWithTag("S10.c1")[0].assertContentDescriptionEquals("Agent r #1, Drone, Running, 2 of 5 tasks complete")
        compose.onAllNodesWithTag("S10.c1")[1].assertContentDescriptionEquals("Agent d #2, Drone, Done")
        compose.onAllNodesWithTag("S10.c2")[0].assertContentDescriptionEquals("Find it #3, Explore, Failed")
    }

    @Test
    fun agentCardShowsTitleIdModelTodosActivityAndNestedRows() {
        panel(MetaPanelUiState(agents = Loadable.Ready(sample)))
        compose.onNodeWithText("Agent a").assertIsDisplayed()
        compose.onNodeWithText("#3").assertIsDisplayed()
        compose.onNodeWithText("Sonnet 5.5").assertIsDisplayed()
        compose.onNodeWithText("2/5 todos").assertIsDisplayed()
        compose.onNodeWithText("Editing DysonRemoteHub.cs").assertIsDisplayed()
        compose.onAllNodesWithTag("S10.c2").assertCountEquals(2)
        compose.onNodeWithText("Opus").assertIsDisplayed() // differs from the parent's label
        compose.onNodeWithTag("S10.c1.expand").performClick() // the chevron expands; the card itself opens the log
        assertEquals(listOf("activity:a"), rec.calls)
    }

    @Test
    fun tappingACardOrANestedRowOpensThatAgentsLog() {
        panel(MetaPanelUiState(agents = Loadable.Ready(sample)))
        compose.onNodeWithTag("S10.c1").performClick()
        compose.onNodeWithText("Find writers").performClick()
        assertEquals(listOf("agent:a", "agent:c1"), rec.calls)
    }

    @Test
    fun agentLogTitleIsTheAgentTitleElseItsSubagentId() {
        assertEquals("Agent a", agentLogTitle(agent("a", 3)))
        assertEquals("#7", agentLogTitle(agent("b", 7, title = null)))
        assertEquals("#7", agentLogTitle(agent("b", 7, title = "  ")))
    }

    @Test
    fun readOnlyConversationHidesTheComposerButKeepsTheFeed() {
        setUi {
            ConversationScreen(
                title = "#3", state = ConversationUiState(loading = false), banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {}, readOnly = true,
            )
        }
        compose.onAllNodesWithTag("S6.f").assertCountEquals(0)
        compose.onAllNodesWithTag("S6.f.send").assertCountEquals(0)
        compose.onNodeWithTag("S6.d").assertExists()
        compose.onNodeWithText("#3").assertIsDisplayed()
    }

    @Test
    fun metaRootShowsAMenuButtonInsteadOfBackAndItCallsBack() {
        var menu = 0
        setUi {
            ConversationScreen(
                title = "Meta - X", state = ConversationUiState(loading = false), banner = BannerState.Hidden, connected = true,
                onRetryNow = {}, onRetryLoad = {}, onBack = {}, onDraftChange = {}, onSend = {}, onStop = {},
                onRetrySend = {}, onLoadOlder = {}, onMenu = { menu++ },
            )
        }
        compose.onAllNodesWithContentDescription("Back").assertCountEquals(0)
        compose.onNodeWithTag("S6.a.menu").assertIsDisplayed().performClick()
        assertEquals(1, menu)
    }

    @Test
    fun otherSessionsKeepTheBackArrow() {
        screen("Fix build", meta = null)
        compose.onAllNodesWithTag("S6.a.menu").assertCountEquals(0)
        compose.onNodeWithContentDescription("Back").assertIsDisplayed()
    }

    @Test
    fun nestedRowsAreCappedAtThreeWithShowAllAndShowLess() {
        val many = listOf(agent("p", 1, children = (1..5).map { agent("k$it", 10 + it) }))
        panel(MetaPanelUiState(agents = Loadable.Ready(many)))
        compose.onAllNodesWithTag("S10.c2").assertCountEquals(3)
        compose.onNodeWithText("Show all (5)").performScrollTo().performClick() // the meta line made the card taller than the test screen allows
        assertEquals(listOf("nested:p"), rec.calls)
    }

    @Test
    fun expandedNestedShowsEveryChildAndShowLess() {
        val many = listOf(agent("p", 1, children = (1..5).map { agent("k$it", 10 + it) }))
        panel(MetaPanelUiState(agents = Loadable.Ready(many), expandedNested = setOf("p")))
        compose.onAllNodesWithTag("S10.c2").assertCountEquals(5)
        compose.onNodeWithText("Show less").assertExists() // below the fold of the small test screen, so not "displayed"
    }

    @Test
    fun agentsLoadingEmptyAndErrorStates() {
        panel(MetaPanelUiState(agents = Loadable.Loading))
        compose.onNodeWithTag("S10.e").assertIsDisplayed()
    }

    @Test
    fun agentsEmptyShowsTheEmptyState() {
        panel(MetaPanelUiState(agents = Loadable.Ready(emptyList())))
        compose.onNodeWithText("No agents yet").assertIsDisplayed()
    }

    @Test
    fun agentsErrorOffersRetry() {
        panel(MetaPanelUiState(agents = Loadable.Failed))
        compose.onNodeWithText("Retry").performClick()
        assertEquals(listOf("retry"), rec.calls)
    }

    @Test
    fun questionsTabShowsTheCountAndRowsAndToggles() {
        val qs = Loadable.Ready(listOf(pendingQ("a"), pendingQ("b")))
        panel(MetaPanelUiState(selectedTab = MetaTab.Questions, questions = qs))
        compose.onNodeWithText("Questions (2)").assertIsDisplayed()
        compose.onAllNodesWithTag("S10.g.row").assertCountEquals(2)
        compose.onAllNodesWithTag("S7").assertCountEquals(0)
        compose.onNodeWithText("Which one for a?").performClick()
        assertEquals(listOf("qtoggle:a"), rec.calls)
    }

    @Test
    fun anExpandedQuestionReusesTheQuestionCardAndSubmitsAndOffersShowInChat() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Questions, questions = Loadable.Ready(listOf(pendingQ("a"))), expandedQuestion = "a"))
        compose.onAllNodesWithTag("S7").assertCountEquals(1)
        compose.onNodeWithText("Alpha").performClick()
        compose.onNodeWithTag("S7.e").performClick()
        assertEquals(listOf("answer:a:Alpha:null"), rec.calls)
        compose.onNodeWithTag("S10.g.chat").performScrollTo().performClick()
        assertEquals("qchat:turn-a", rec.calls.last())
    }

    @Test
    fun anExpandedQuestionShowsTheFullMessage() {
        val long = "Intro paragraph. " + "word ".repeat(200) + "END-OF-MESSAGE"
        panel(MetaPanelUiState(selectedTab = MetaTab.Questions, questions = Loadable.Ready(listOf(pendingQ("a").copy(message = long))), expandedQuestion = "a"))
        compose.onNodeWithTag("S10.g.message", useUnmergedTree = true).assertExists()
        compose.onNodeWithText(long, useUnmergedTree = true).assertExists()
    }

    @Test
    fun aCollapsedQuestionShowsOnlyAPreview() {
        val long = "Intro paragraph. " + "word ".repeat(200) + "END-OF-MESSAGE"
        panel(MetaPanelUiState(selectedTab = MetaTab.Questions, questions = Loadable.Ready(listOf(pendingQ("a").copy(message = long)))))
        compose.onAllNodesWithTag("S10.g.message").assertCountEquals(0)
        compose.onAllNodesWithText("END-OF-MESSAGE", substring = true).assertCountEquals(0)
        compose.onNodeWithText("Intro paragraph.", substring = true).assertExists()
    }

    @Test
    fun questionsEmptyStateAndTabCountWhileLoading() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Questions, questions = Loadable.Ready(emptyList())))
        compose.onNodeWithText("No open questions").assertIsDisplayed()
        compose.onNodeWithText("Questions (0)").assertIsDisplayed()
    }

    @Test
    fun plansEmptyAndErrorStates() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Plans, plans = Loadable.Ready(emptyList())))
        compose.onNodeWithText("No plans yet").assertIsDisplayed()
    }

    @Test
    fun plansListRowsOpenAndArchivedStaysCollapsedUntilTapped() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Plans, plans = Loadable.Ready(listOf(plan(14, "Building"), plan(13), plan(9, "Completed", archived = true)))))
        compose.onAllNodesWithTag("S10.d.row").assertCountEquals(2)
        compose.onNodeWithText("Archived (1)").assertIsDisplayed()
        compose.onAllNodesWithText("Plan 9").assertCountEquals(0)
        compose.onNodeWithText("Archived (1)").performClick()
        compose.onAllNodesWithTag("S10.d.row").assertCountEquals(3)
        compose.onNodeWithText("Plan 14").performClick()
        assertEquals(listOf("open:14"), rec.calls)
    }

    @Test
    fun eachPlanRowShowsItsIdPillReadAsPlanN() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Plans, plans = Loadable.Ready(listOf(plan(480, "Building"), plan(13)))))
        val pills = compose.onAllNodesWithTag("S10.plan.id", useUnmergedTree = true)
        pills.assertCountEquals(2)
        pills[0].assertTextEquals("#480").assertContentDescriptionEquals("Plan 480")
        pills[1].assertTextEquals("#13").assertContentDescriptionEquals("Plan 13")
    }

    @Test
    fun planSheetHeaderShowsTheIdPill() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Plans, plans = Loadable.Ready(listOf(plan(14))), planSheet = PlanSheetState(480, "Plan 480", Loadable.Ready("body"))))
        compose.waitForIdle()
        compose.onNodeWithContentDescription("Plan 480").assertIsDisplayed().assertTextEquals("#480")
    }

    @Test
    fun planSheetShowsTheMarkdownBody() {
        panel(MetaPanelUiState(selectedTab = MetaTab.Plans, plans = Loadable.Ready(listOf(plan(14))), planSheet = PlanSheetState(14, "Plan 14", Loadable.Ready("# Heading body"))))
        compose.waitForIdle()
        compose.onNodeWithText("# Heading body").assertIsDisplayed()
    }

    // ---- plan comments (S10.f1-f3) ----

    private val items = listOf(PlanCommentItem("i1", "first quote", "first comment"), PlanCommentItem("i2", "second quote", "second comment"))

    private fun commentSheet(sheet: PlanSheetState, drafts: List<PlanCommentItem> = emptyList(), enabled: Boolean = true) = panel(
        MetaPanelUiState(
            selectedTab = MetaTab.Plans, plans = Loadable.Ready(listOf(plan(14))),
            planSheet = sheet, commentDrafts = if (drafts.isEmpty()) emptyMap() else mapOf(CommentTarget.Plan(14L) to drafts), commentsEnabled = enabled,
        ),
    )

    private fun ready(editor: PlanCommentEditor? = null, sending: Boolean = false, sendError: Boolean = false, showPending: Boolean = false, confirm: Boolean = false) =
        PlanSheetState(14, "Plan 14", Loadable.Ready("body"), CommentUi(editor, showPending, sending, sendError, confirm))

    @Test
    fun withoutASendPathThePlanSheetHasNoCommentAffordance() {
        commentSheet(ready(), items, enabled = false)
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10.f.comment").assertCountEquals(0)
        compose.onAllNodesWithTag("S10.f.pending").assertCountEquals(0)
        compose.onAllNodesWithTag("S10.f.send").assertCountEquals(0)
    }

    @Test
    fun theHeaderCommentButtonCallsBack() {
        commentSheet(ready())
        compose.waitForIdle()
        compose.onNodeWithContentDescription("Comment on plan").performClick()
        assertEquals(listOf("cheader"), rec.calls)
        compose.onAllNodesWithTag("S10.f.send").assertCountEquals(0) // nothing pending: no badge, no Send bar
        compose.onAllNodesWithTag("S10.f.pending").assertCountEquals(0)
    }

    @Test
    fun theEditorShowsTheQuoteAndAddIsDisabledUntilThereIsText() {
        commentSheet(ready(editor = PlanCommentEditor("quoted words")))
        compose.waitForIdle()
        compose.onNodeWithText("quoted words").assertIsDisplayed()
        compose.onNodeWithTag("S10.f2.add").assertIsNotEnabled()
        compose.onNodeWithTag("S10.f2.cancel").performClick()
        assertEquals(listOf("ecancel"), rec.calls)
    }

    @Test
    fun addIsEnabledWithTextAndEditingLabelsItSave() {
        commentSheet(ready(editor = PlanCommentEditor("q", "typed")))
        compose.waitForIdle()
        compose.onNodeWithText("Add comment").assertIsEnabled().performClick()
        assertEquals(listOf("eadd"), rec.calls)
    }

    @Test
    fun editingShowsSaveAndTheEditTitle() {
        commentSheet(ready(editor = PlanCommentEditor("q", "typed", editingId = "i1")), items)
        compose.waitForIdle()
        compose.onNodeWithText("Save").assertIsEnabled()
        compose.onNodeWithText("Edit comment").assertIsDisplayed()
    }

    @Test
    fun theBadgeShowsTheCountAndTheSendBarCallsBack() {
        commentSheet(ready(), items)
        compose.waitForIdle()
        compose.onNodeWithContentDescription("Comments (2)").assertIsDisplayed()
        compose.onNodeWithText("Send comments (2)").assertIsDisplayed().performClick()
        assertEquals(listOf("csend"), rec.calls)
    }

    @Test
    fun thePendingListShowsRowsWithEditRemoveAndDiscardAll() {
        commentSheet(ready(showPending = true), items)
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10.f3.row").assertCountEquals(2)
        compose.onNodeWithText("first quote").assertIsDisplayed()
        compose.onNodeWithText("second comment").assertIsDisplayed()
        compose.onAllNodesWithTag("S10.f3.edit")[1].performClick()
        compose.onAllNodesWithTag("S10.f3.remove")[0].performClick()
        compose.onNodeWithTag("S10.f3.discard").performClick()
        assertEquals(listOf("cedit:i2", "cremove:i1", "drequest"), rec.calls)
    }

    @Test
    fun theBadgeTogglesThePendingList() {
        commentSheet(ready(), items)
        compose.waitForIdle()
        compose.onNodeWithTag("S10.f.pending").performClick()
        assertEquals(listOf("ptoggle"), rec.calls)
    }

    @Test
    fun aSendErrorIsShownAndSendingDisablesTheSendButton() {
        commentSheet(ready(sendError = true), items)
        compose.waitForIdle()
        compose.onNodeWithText("Couldn't send the comments. Check the connection and try again.").assertIsDisplayed()
    }

    @Test
    fun whileSendingTheSendButtonIsDisabled() {
        commentSheet(ready(sending = true), items)
        compose.waitForIdle()
        compose.onNodeWithTag("S10.f.send").assertIsNotEnabled()
    }

    // ---- Meta chat comments (S6.i collapsed bubble, S6.j expanded card; the editor and discard dialog live in ChatComments) ----

    private val chatItems = listOf(
        PlanCommentItem("i1", "user quote", "user comment", "turn-1", fromAgent = false),
        PlanCommentItem("i2", "agent quote", "agent comment", "turn-2", fromAgent = true),
    )

    private fun chat(ui: CommentUi, drafts: List<PlanCommentItem> = chatItems) = setUi {
        ChatComments(
            MetaPanelUi(MetaPanelUiState(commentsEnabled = true, chatComments = ui, commentDrafts = if (drafts.isEmpty()) emptyMap() else mapOf(CommentTarget.Session to drafts)), rec.actions),
            androidx.compose.runtime.remember { androidx.compose.material3.SnackbarHostState() },
        )
    }

    /** The floating bubble over a fixed state; [state] holds the live state when a test wants the actions to change it. */
    private fun bubble(
        ui: CommentUi,
        drafts: List<PlanCommentItem> = chatItems,
        state: androidx.compose.runtime.MutableState<MetaPanelUiState> = androidx.compose.runtime.mutableStateOf(
            MetaPanelUiState(commentsEnabled = true, chatComments = ui, commentDrafts = if (drafts.isEmpty()) emptyMap() else mapOf(CommentTarget.Session to drafts)),
        ),
        actions: MetaPanelActions = rec.actions,
        onBack: ((androidx.activity.OnBackPressedDispatcher) -> Unit)? = null,
    ) = setUi {
        onBack?.invoke(androidx.activity.compose.LocalOnBackPressedDispatcherOwner.current!!.onBackPressedDispatcher)
        androidx.compose.foundation.layout.Box(androidx.compose.ui.Modifier.fillMaxSize()) { ChatCommentsBubble(MetaPanelUi(state.value, actions)) }
    }

    @Test
    fun theBubbleIsAbsentAtZeroCommentsAndNeverShowsZero() {
        bubble(CommentUi(), drafts = emptyList())
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.i").assertCountEquals(0)
        compose.onAllNodesWithText("0").assertCountEquals(0)
    }

    @Test
    fun theCollapsedBubbleShowsTheCountAndSendsTheBatchWithoutExpanding() {
        bubble(CommentUi())
        compose.waitForIdle()
        compose.onNodeWithTag("S6.i").assertIsDisplayed()
        // The visible count is cleared from semantics on purpose: the pill's own description already says "(2)", so TalkBack does not read it twice.
        compose.onNodeWithContentDescription("Comments (2), expand").assertExists()
        compose.onAllNodesWithTag("S6.j").assertCountEquals(0)
        compose.onNodeWithTag("S6.i.send").assertIsEnabled().performClick()
        assertEquals(listOf("csend"), rec.calls)
    }

    @Test
    fun tappingTheBubbleTogglesIt() {
        bubble(CommentUi())
        compose.waitForIdle()
        compose.onNodeWithTag("S6.i").performClick()
        assertEquals(listOf("ptoggle"), rec.calls)
    }

    @Test
    fun theCollapsedSendIsDisabledWhileSending() {
        bubble(CommentUi(sending = true))
        compose.waitForIdle()
        compose.onNodeWithTag("S6.i.send").assertIsNotEnabled()
    }

    @Test
    fun backCollapsesTheExpandedBubble() {
        var dispatcher: androidx.activity.OnBackPressedDispatcher? = null
        bubble(CommentUi(showPending = true), onBack = { dispatcher = it })
        compose.waitForIdle()
        compose.runOnUiThread { dispatcher!!.onBackPressed() }
        compose.waitForIdle()
        assertEquals(listOf("ptoggle"), rec.calls)
    }

    @Test
    fun aTapOutsideTheExpandedCardCollapsesIt() {
        bubble(CommentUi(showPending = true))
        compose.waitForIdle()
        compose.onNodeWithTag("S6.j").assertIsDisplayed()
        compose.onNodeWithTag("S6.j").performTouchInput { click(Offset(centerX, -40f)) } // above the card: the scrim
        compose.waitForIdle()
        assertEquals(listOf("ptoggle"), rec.calls)
    }

    @Test
    fun theBubbleFadesOutAfterASuccessfulSend() {
        val state = androidx.compose.runtime.mutableStateOf(
            MetaPanelUiState(commentsEnabled = true, commentDrafts = mapOf(CommentTarget.Session to chatItems)),
        )
        bubble(CommentUi(), state = state)
        compose.waitForIdle()
        compose.onNodeWithTag("S6.i").assertIsDisplayed()
        state.value = state.value.copy(commentDrafts = emptyMap()) // what the ViewModel does after a successful send
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.i").assertCountEquals(0)
    }

    @Test
    fun theBubbleIsAbsentWithoutASendPath() {
        setUi { ChatCommentsBubble(MetaPanelUi(MetaPanelUiState(commentsEnabled = false, commentDrafts = mapOf(CommentTarget.Session to chatItems)), rec.actions)) }
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.i").assertCountEquals(0)
    }

    @Test
    fun theExpandedBubbleShowsRowsWithFromLabelsAndTheSendCount() {
        bubble(CommentUi(showPending = true))
        compose.waitForIdle()
        compose.onNodeWithTag("S6.j").assertExists()
        compose.onNodeWithContentDescription("Comments (2), collapse").assertExists()
        compose.onAllNodesWithTag("S10.f3.row").assertCountEquals(2)
        compose.onNodeWithText("user quote").assertIsDisplayed()
        // The list scrolls inside a card capped at half the (small) test window, so the second row may be below the fold.
        compose.onNodeWithText("agent comment").assertExists()
        val from = compose.onAllNodesWithTag("S10.f3.from")
        from.assertCountEquals(2)
        compose.onNodeWithText("You").assertIsDisplayed()
        compose.onNodeWithText("Meta Agent").assertExists()
        compose.onNodeWithText("Send comments (2)").assertIsDisplayed()
        compose.onNodeWithTag("S6.j.send").performClick()
        compose.onAllNodesWithTag("S10.f3.edit")[1].performClick()
        compose.onAllNodesWithTag("S10.f3.remove")[0].performClick()
        compose.onNodeWithTag("S10.f3.discard").performScrollTo().performClick()
        assertEquals(listOf("csend", "cedit:i2", "cremove:i1", "drequest"), rec.calls)
    }

    @Test
    fun theChatListIsHiddenUntilExpanded() {
        bubble(CommentUi(showPending = false))
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.j").assertCountEquals(0)
    }

    @Test
    fun theExpandedBubbleShowsTheSendError() {
        bubble(CommentUi(showPending = true, sendError = true))
        compose.waitForIdle()
        compose.onNodeWithText("Couldn't send the comments. Check the connection and try again.").assertIsDisplayed()
    }

    @Test
    fun theExpandedSendButtonIsDisabledWhileSending() {
        bubble(CommentUi(showPending = true, sending = true))
        compose.waitForIdle()
        compose.onNodeWithTag("S6.j.send").assertIsNotEnabled()
    }

    @Test
    fun theChatEditorIsTitledCommentOnMessageAndEditingSaysEditComment() {
        chat(CommentUi(editor = PlanCommentEditor("quoted bubble", "typed", turnId = "turn-1")))
        compose.waitForIdle()
        compose.onNodeWithText("Comment on message").assertIsDisplayed()
        compose.onNodeWithText("quoted bubble").assertIsDisplayed()
        compose.onNodeWithText("Add comment").assertIsEnabled().performClick()
        assertEquals(listOf("eadd"), rec.calls)
    }

    @Test
    fun editingAChatCommentShowsTheEditTitle() {
        chat(CommentUi(editor = PlanCommentEditor("q", "typed", editingId = "i1", turnId = "turn-1")))
        compose.waitForIdle()
        compose.onNodeWithText("Edit comment").assertIsDisplayed()
        compose.onNodeWithText("Save").assertIsEnabled()
    }

    @Test
    fun theChatDiscardConfirmationCallsBack() {
        chat(CommentUi(confirmDiscard = true))
        compose.waitForIdle()
        compose.onNodeWithText("Discard 2 comments?").assertIsDisplayed()
        compose.onNodeWithTag("S10.f3.discard.cancel").performClick()
        compose.onNodeWithTag("S10.f3.discard.confirm").performClick()
        assertEquals(listOf("dcancel", "dconfirm"), rec.calls)
    }

    @Test
    fun theDiscardConfirmationAsksForTheCountAndCallsBack() {
        commentSheet(ready(confirm = true), items)
        compose.waitForIdle()
        compose.onNodeWithText("Discard 2 comments?").assertIsDisplayed()
        compose.onNodeWithTag("S10.f3.discard.cancel").performClick()
        compose.onNodeWithTag("S10.f3.discard.confirm").performClick()
        assertEquals(listOf("dcancel", "dconfirm"), rec.calls)
    }

    // ---- F55 Build button (S10.f4) ----

    private fun buildSheet(build: PlanBuild = PlanBuild.Idle, status: String = "Draft", connected: Boolean = true, editor: PlanCommentEditor? = null) = panel(
        MetaPanelUiState(
            selectedTab = MetaTab.Plans, plans = Loadable.Ready(listOf(plan(14, status))),
            planSheet = PlanSheetState(14, "Plan 14", Loadable.Ready("body"), CommentUi(editor = editor), status = status, build = build),
            commentsEnabled = true, connected = connected,
        ),
    )

    @Test
    fun theBuildButtonShowsOnADraftAndCallsBack() {
        buildSheet()
        compose.waitForIdle()
        compose.onNodeWithTag("S10.f4.build").assertIsDisplayed().assertIsEnabled()
        compose.onNodeWithText("Build plan").assertIsDisplayed()
        compose.onNodeWithTag("S10.f4.build").performClick()
        assertEquals(listOf("build"), rec.calls)
        compose.onAllNodesWithTag("S10.f4.error").assertCountEquals(0)
    }

    @Test
    fun theBuildButtonIsHiddenWhileBuildingOfflineOrEditing() {
        buildSheet(status = "Building")
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10.f4.build").assertCountEquals(0)
    }

    @Test
    fun theBuildButtonIsHiddenOffline() {
        buildSheet(connected = false)
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10.f4.build").assertCountEquals(0)
    }

    @Test
    fun theBuildButtonIsHiddenWhileTheCommentEditorIsOpen() {
        buildSheet(editor = PlanCommentEditor("quote"))
        compose.waitForIdle()
        compose.onAllNodesWithTag("S10.f4.build").assertCountEquals(0)
    }

    @Test
    fun sendingAndRequestedDisableTheButtonAndFailedShowsTheError() {
        buildSheet(PlanBuild.Sending)
        compose.waitForIdle()
        compose.onNodeWithTag("S10.f4.build").assertIsNotEnabled()
        compose.onNodeWithTag("S10.f4.build").performClick()
        assertTrue(rec.calls.isEmpty())
    }

    @Test
    fun requestedShowsItsLabelDisabled() {
        buildSheet(PlanBuild.Requested)
        compose.waitForIdle()
        compose.onNodeWithText("Build requested").assertIsDisplayed()
        compose.onNodeWithTag("S10.f4.build").assertIsNotEnabled()
    }

    @Test
    fun failedShowsTheErrorAndTheButtonRetries() {
        buildSheet(PlanBuild.Failed)
        compose.waitForIdle()
        compose.onNodeWithTag("S10.f4.error").assertIsDisplayed()
        compose.onNodeWithTag("S10.f4.build").assertIsEnabled().performClick()
        assertEquals(listOf("build"), rec.calls)
    }
}
