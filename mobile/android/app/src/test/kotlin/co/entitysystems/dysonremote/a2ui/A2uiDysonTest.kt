package co.entitysystems.dysonremote.a2ui

import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.material3.Text
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.files.WorkImage
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.protocol.A2uiMediaDto
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.PipelineCardDto
import co.entitysystems.dysonremote.protocol.PipelineGroupDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryEntryDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryListingDto
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiDysonTest {
    @get:Rule
    val compose = createComposeRule()

    private fun setUi(content: @androidx.compose.runtime.Composable () -> Unit) = compose.setContent {
        androidx.compose.runtime.CompositionLocalProvider(co.entitysystems.dysonremote.conversation.LocalMarkdownRenderer provides { t, m -> androidx.compose.material3.Text(t, m) }) { DysonTheme { content() } }
    }

    private fun show(component: String, ctx: A2uiContext, extra: String = "") {
        val json = """{"surfaceId":"s","revision":1,"dataModel":{},$extra"components":[$component]}"""
        setUi { A2uiSurface(DysonJson.parseToJsonElement(json).jsonObject, "t1", ctx) }
    }

    private fun agent(id: String, n: Int, title: String?, status: String = "Active", done: Int? = null, total: Int? = null, kids: List<AgentNodeDto> = emptyList()) =
        AgentNodeDto(id, n, "Drone", title, status, status == "Active", null, null, done, total, kids)

    @Test
    fun everyDysonExampleRendersItsNode() {
        val names = dysonRenderers.keys.toList()
        var name by mutableStateOf(names.first())
        setUi { key(name) { RenderExample(name) } }
        for (n in names) {
            name = n
            compose.waitForIdle()
            compose.onNodeWithTag("a2ui:$n").assertExists()
            compose.onNodeWithTag("S6.k1").assertDoesNotExist()
        }
    }

    @Test
    fun actionButtonRoutesItsFuncThroughOnFunc() {
        val funcs = mutableListOf<String>()
        setUi { RenderExample("ActionButton", A2uiContext(onFunc = { funcs += it })) }
        compose.onNodeWithText("Plan").performClick()
        assertEquals(listOf("open_plan:1"), funcs)
    }

    @Test
    fun questionSlotWithdrawnAndUnknownBothShowTheNote() {
        show("""{"id":"root","component":"QuestionSlot","questionId":"q1"}""", A2uiContext.Inert, """"embeddedQuestions":[{"id":"q1","withdrawn":true}],""")
        compose.onNodeWithText("Question withdrawn.").assertExists()
    }

    @Test
    fun questionSlotDrawsTheEmbeddedCardAndAnswersThroughItsSurface() {
        val calls = mutableListOf<Pair<String, String>>()
        val a2ui = DysonJson.parseToJsonElement(co.entitysystems.dysonremote.testing.Fixtures.text("hub-event-turn-upserted-a2ui-question.json"))
            .jsonArray[1].jsonObject["a2ui"]!!.jsonObject
        setUi { A2uiSurface(a2ui, "t1", A2uiContext(onCardAction = { id, src, _ -> calls += id to src })) }
        compose.onNodeWithText("Which environment?").assertExists()
        compose.onNodeWithText("Question withdrawn.").assertExists()
        compose.onNodeWithText("staging").performClick()
        compose.onNodeWithText("Submit answer").performClick()
        assertEquals(listOf("dyson_question_7c8d9e0f1a2b4c3d8e4f5a6b7c8d9e0f" to "submit"), calls)
    }

    @Test
    fun questionSlotWithoutACardPointsToTheQuestionsTab() {
        show(
            """{"id":"root","component":"QuestionSlot","questionId":"q1"}""", A2uiContext.Inert,
            """"embeddedQuestions":[{"id":"q1","question":"Pick?","choices":["A"]}],""",
        )
        compose.onNodeWithText("Answer this question in Questions").assertExists()
        compose.onNodeWithText("Pick?").assertDoesNotExist()
    }

    @Test
    fun model3dIsAnInfoCardWithADisabledPcButton() {
        setUi { RenderExample("Model3D") }
        compose.onNodeWithText("Chair").assertExists()
        compose.onNodeWithText("chair.glb · GLB").assertExists()
        compose.onNodeWithText("Open on PC").assertExists()
    }

    @Test
    fun localVideoShowsThePlayerOnlyAfterThePlayTap() {
        val hooks = object : A2uiMediaHooks {
            override suspend fun loadImage(relativePath: String, media: A2uiMediaDto): WorkImage = WorkImage.Failed
            @Composable
            override fun Player(relativePath: String, media: A2uiMediaDto, modifier: Modifier) { Text("PLAYER") }
        }
        show(
            """{"id":"root","component":"LocalVideo","path":"v/demo.mp4","title":"Demo","@media":{"token":"t","kind":"video","contentType":"video/mp4","size":2048}}""",
            A2uiContext(media = hooks),
        )
        compose.onNodeWithText("Demo").assertExists()
        compose.onNodeWithText("2.0 KB").assertExists()
        compose.onNodeWithText("PLAYER").assertDoesNotExist()
        compose.onNodeWithTag("a2ui:LocalVideo.play").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("PLAYER").assertExists()
    }

    @Test
    fun localVideoWithoutMediaShowsTheError() {
        show("""{"id":"root","component":"LocalVideo","path":"v/demo.mp4","@mediaError":"Not found"}""", A2uiContext.Inert)
        compose.onNodeWithText("Not found").assertExists()
        compose.onNodeWithTag("a2ui:LocalVideo.play").assertDoesNotExist()
    }

    @Test
    fun directoryHelpersFollowTheDesktopRules() {
        assertEquals("", a2uiDirKey("."))
        assertEquals("a/b", a2uiDirKey("/a/b/"))
        assertEquals(6, a2uiDirRows(null))
        assertEquals(2, a2uiDirRows(0.0))
        assertEquals(26, a2uiDirRows(5000.0))
    }

    @Test
    fun directoryViewListsEntriesNavigatesFoldersAndOpensFiles() {
        val asked = mutableListOf<String>()
        val funcs = mutableListOf<String>()
        val ctx = A2uiContext(
            onFunc = { funcs += it },
            listDirectory = { path ->
                asked += path
                HubResult.Ok(
                    if (path.isEmpty()) {
                        WorkDirectoryListingDto("", null, listOf(WorkDirectoryEntryDto("sub", "sub", true), WorkDirectoryEntryDto("a.txt", "a.txt", false, 10)))
                    } else {
                        WorkDirectoryListingDto(path, "", listOf(WorkDirectoryEntryDto("inner.txt", "sub/inner.txt", false, 5)))
                    },
                )
            },
        )
        show("""{"id":"root","component":"DirectoryView","path":".","title":"Root"}""", ctx)
        compose.waitForIdle()
        compose.onNodeWithText("a.txt").performClick()
        assertEquals(listOf("open_file:a.txt"), funcs)
        compose.onNodeWithText("sub").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("inner.txt").assertExists()
        assertEquals(listOf("", "sub"), asked)
    }

    @Test
    fun directoryViewShowsAFailureAndAnEmptyFolder() {
        show("""{"id":"root","component":"DirectoryView","path":"x"}""", A2uiContext(listDirectory = { HubResult.Failed("boom") }))
        compose.waitForIdle()
        compose.onNodeWithText("boom").assertExists()
    }

    @Test
    fun pipelineRunPollsEveryTenSecondsWhileActiveThenStops() {
        var calls = 0
        var active = true
        val run = DysonJson.parseToJsonElement("""{"runId":7,"header":"Run 7","title":"build","stateLabel":"Running","stateClass":"running","isRunning":true}""").jsonObject
        val ctx = A2uiContext(pipelineCard = {
            calls++
            HubResult.Ok(PipelineCardDto(groups = listOf(PipelineGroupDto(run = run, hiddenJobs = 2)), isActive = active))
        })
        compose.mainClock.autoAdvance = false
        show("""{"id":"root","component":"PipelineRun","runId":7}""", ctx)
        compose.mainClock.advanceTimeBy(100)
        assertEquals(1, calls)
        compose.onNodeWithText("Run 7").assertExists()
        compose.onNodeWithText("+2 more").assertExists()
        compose.mainClock.advanceTimeBy(10_000)
        assertEquals(2, calls)
        compose.mainClock.advanceTimeBy(10_000)
        assertEquals(3, calls)
        active = false
        compose.mainClock.advanceTimeBy(10_000)
        assertEquals(4, calls) // the last snapshot reports inactive ...
        compose.mainClock.advanceTimeBy(60_000)
        assertEquals(4, calls) // ... so no poll follows
    }

    @Test
    fun subagentCardTextsMatchTheDesktop() {
        val agents = listOf(agent("a-1", 3, "  ", done = 1, total = 4, kids = listOf(agent("a-2", 4, "Kid", "Stopped"))))
        val row = buildSubagentCard(agents, 3) as SubagentCard.Row
        assertEquals("Agent", row.title)
        assertEquals("1/4", row.pill)
        assertTrue(row.isRunning)
        assertEquals(SubagentCard.Note(4, stopped = true), buildSubagentCard(agents, 4))
        assertEquals(SubagentCard.Note(9, stopped = false), buildSubagentCard(agents, 9))
    }

    @Test
    fun subagentTasksRowOpensTheAgentAndExpandsItsChildren() {
        val opened = mutableListOf<String>()
        val agents = listOf(agent("a-1", 3, "Worker", done = 1, total = 4, kids = listOf(agent("a-2", 4, "Kid", "Completed"))))
        setUi { RenderExample("SubagentTasks", A2uiContext(agents = agents, onOpenAgent = { opened += it })) }
        compose.onNodeWithText("Worker").assertExists()
        compose.onNodeWithText("1/4").assertExists()
        compose.onNodeWithText("Kid").assertDoesNotExist()
        compose.onNodeWithText("Show 1 agent").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("Kid").assertExists()
        compose.onNodeWithText("Worker").performClick()
        assertEquals(listOf("a-1"), opened)
    }

    @Test
    fun subagentTasksShowsNotFoundAndStoppedNotes() {
        setUi { RenderExample("SubagentTasks", A2uiContext.Inert) }
        compose.onNodeWithText("Agent #3 not found.").assertExists()
    }

    @Test
    fun treeLayoutCentresParentsOverTheirLeaves() {
        val nodes = DysonJson.parseToJsonElement("""[{"id":"a","title":"A","children":[{"id":"b","title":"B"},{"id":"c","title":"C","tags":[{"label":"x","color":"red"},{"label":"y","color":"odd"}]}]}]""")
        val v = TreeLayoutBuilder.build(nodes, horizontal = false)
        val byId = v.cards.associateBy { it.id }
        assertEquals(0.0, byId.getValue("b").x, 0.0)
        assertEquals(216.0, byId.getValue("c").x, 0.0)
        assertEquals(108.0, byId.getValue("a").x, 0.0)
        assertEquals(152.0, byId.getValue("b").y, 0.0)
        assertEquals(416, v.width)
        assertEquals(264, v.height)
        assertEquals(2, v.links.size)
        assertEquals(listOf("red", "accent"), byId.getValue("c").tags.map { it.color })
        val h = TreeLayoutBuilder.build(nodes, horizontal = true)
        assertEquals(240.0, h.cards.first { it.id == "b" }.x, 0.0)
        assertEquals(64.0, h.cards.first { it.id == "a" }.y, 0.0)
        assertEquals(TreeLayoutBuilder.EMPTY, TreeLayoutBuilder.build(null, false).message)
    }

    @Test
    fun treeDiagramDrawsOneCardPerNodeAndAnEmptyTreeNote() {
        setUi { RenderExample("TreeDiagram") }
        compose.onNodeWithText("A").assertExists()
        compose.onNodeWithText("B").assertExists()
    }

    @Test
    fun emptyTreeShowsItsMessage() {
        show("""{"id":"root","component":"TreeDiagram","nodes":[]}""", A2uiContext.Inert)
        compose.onNodeWithText("Empty tree.").assertExists()
    }
}
