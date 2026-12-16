package co.entitysystems.dysonremote

import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.files.FuncRoute
import co.entitysystems.dysonremote.files.FuncRouter
import co.entitysystems.dysonremote.protocol.AuthPoll
import co.entitysystems.dysonremote.protocol.AuthRequestBody
import co.entitysystems.dysonremote.protocol.AuthRequestCreated
import co.entitysystems.dysonremote.protocol.ContractCheck
import co.entitysystems.dysonremote.protocol.ConversationDto
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.ImageUploadDto
import co.entitysystems.dysonremote.protocol.InfoDto
import co.entitysystems.dysonremote.protocol.SessionModelDto
import co.entitysystems.dysonremote.protocol.MeDto
import co.entitysystems.dysonremote.protocol.MetaAgentsDto
import co.entitysystems.dysonremote.protocol.MetaHudDto
import co.entitysystems.dysonremote.hub.RemoteHub
import co.entitysystems.dysonremote.protocol.PipelineCardDto
import co.entitysystems.dysonremote.protocol.jobDtos
import co.entitysystems.dysonremote.protocol.runDto
import co.entitysystems.dysonremote.protocol.PlanDetailDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.protocol.ProblemDetails
import co.entitysystems.dysonremote.protocol.SendPromptResult
import co.entitysystems.dysonremote.protocol.ServerInfo
import co.entitysystems.dysonremote.protocol.SessionDto
import co.entitysystems.dysonremote.protocol.SessionStatusDto
import co.entitysystems.dysonremote.protocol.ToolCallDetailDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryDto
import co.entitysystems.dysonremote.protocol.ScratchFileDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryListingDto
import co.entitysystems.dysonremote.protocol.WorkFileDto
import co.entitysystems.dysonremote.protocol.checkContract
import co.entitysystems.dysonremote.protocol.parseUtc
import co.entitysystems.dysonremote.testing.Fixtures
import java.io.File
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

class ProtocolFixturesTest {
    private val decoders: Map<String, (String) -> Any> = mapOf(
        "txt-records.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["cases"]!!.jsonArray.also { assertTrue(it.size > 10) } },
        // Plan comment messages (F39): content is judged by PlanCommentTest; here only that it parses and has cases.
        "plan-build-message.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["cases"]!!.jsonArray.also { assertTrue(it.isNotEmpty()) } },
        "plan-comment-message.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["cases"]!!.jsonArray.also { assertTrue(it.isNotEmpty()) } },
        // Session comment messages (F40): content is judged by PlanCommentTest; here only that it parses and has cases.
        "session-comment-message.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["cases"]!!.jsonArray.also { assertTrue(it.isNotEmpty()) } },
        "info.json" to { s -> DysonJson.decodeFromString<InfoDto>(s) },
        "auth-request-body.json" to { s -> DysonJson.decodeFromString<AuthRequestBody>(s) },
        "auth-request-created.json" to { s -> DysonJson.decodeFromString<AuthRequestCreated>(s) },
        "auth-poll-pending.json" to { s -> DysonJson.decodeFromString<AuthPoll>(s) },
        "auth-poll-accepted.json" to { s -> DysonJson.decodeFromString<AuthPoll>(s) },
        "auth-poll-denied.json" to { s -> DysonJson.decodeFromString<AuthPoll>(s) },
        "auth-poll-expired.json" to { s -> DysonJson.decodeFromString<AuthPoll>(s) },
        "me.json" to { s -> DysonJson.decodeFromString<MeDto>(s) },
        "problem-invalid-token.json" to { s -> DysonJson.decodeFromString<ProblemDetails>(s) },
        "problem-revoked.json" to { s -> DysonJson.decodeFromString<ProblemDetails>(s) },
        "problem-too-many-pending.json" to { s -> DysonJson.decodeFromString<ProblemDetails>(s) },
        "problem-rate-limited.json" to { s -> DysonJson.decodeFromString<ProblemDetails>(s) },
        "problem-server-error.json" to { s -> DysonJson.decodeFromString<ProblemDetails>(s) },
        "problem-bad-request.json" to { s -> DysonJson.decodeFromString<ProblemDetails>(s) },
        "hub-server-info.json" to { s -> DysonJson.decodeFromString<ServerInfo>(s) },
        "hub-work-directories.json" to { s -> DysonJson.decodeFromString<List<WorkDirectoryDto>>(s) },
        "hub-sessions.json" to { s -> DysonJson.decodeFromString<List<SessionDto>>(s) },
        "hub-conversation-page.json" to { s -> DysonJson.decodeFromString<ConversationDto>(s) },
        "hub-conversation-minimal.json" to { s -> DysonJson.decodeFromString<ConversationDto>(s) },
        "hub-send-prompt-result.json" to { s -> DysonJson.decodeFromString<SendPromptResult>(s) },
        "hub-send-prompt-result-queued.json" to { s -> DysonJson.decodeFromString<SendPromptResult>(s) },
        "hub-session-status.json" to { s -> DysonJson.decodeFromString<SessionStatusDto>(s) },
        "hub-event-turn-upserted.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<TurnDto>(a[1].toString())
        },
        "hub-event-session-status.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<SessionStatusDto>(a[1].toString())
        },
        "hub-meta-agents.json" to { s -> DysonJson.decodeFromString<MetaAgentsDto>(s) },
        "hub-plans.json" to { s -> DysonJson.decodeFromString<List<PlanDto>>(s) },
        "hub-pending-questions.json" to { s -> DysonJson.decodeFromString<List<co.entitysystems.dysonremote.protocol.PendingQuestionDto>>(s) },
        "hub-plan.json" to { s -> DysonJson.decodeFromString<PlanDetailDto>(s) },
        "hub-session-model.json" to { s -> DysonJson.decodeFromString<SessionModelDto>(s) },
        "hub-send-prompt-images-args.json" to { s ->
            val a = DysonJson.parseToJsonElement(s).jsonArray
            a[3].jsonArray.map { DysonJson.decodeFromString<ImageUploadDto>(it.toString()) }
        },
        "hub-conversation-meta.json" to { s -> DysonJson.decodeFromString<ConversationDto>(s) },
        "hub-event-turn-upserted-tool-calls.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<TurnDto>(a[1].toString())
        },
        "hub-conversation-tool-calls.json" to { s -> DysonJson.decodeFromString<ConversationDto>(s) },
        "hub-tool-call.json" to { s -> DysonJson.decodeFromString<ToolCallDetailDto>(s) },
        "hub-event-turn-upserted-actions.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<TurnDto>(a[1].toString())
        },
        "hub-scratch-file.json" to { s -> DysonJson.decodeFromString<ScratchFileDto>(s) },
        "hub-work-file-text.json" to { s -> DysonJson.decodeFromString<WorkFileDto>(s) },
        "hub-work-file-image.json" to { s -> DysonJson.decodeFromString<WorkFileDto>(s) },
        "hub-work-file-video.json" to { s -> DysonJson.decodeFromString<WorkFileDto>(s) },
        "hub-work-file-unplayable.json" to { s -> DysonJson.decodeFromString<WorkFileDto>(s) },
        "hub-work-file-binary.json" to { s -> DysonJson.decodeFromString<WorkFileDto>(s) },
        "hub-work-directory-entries.json" to { s -> DysonJson.decodeFromString<WorkDirectoryListingDto>(s) },
        "hub-event-meta-agents-changed.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<MetaAgentsDto>(a[1].toString())
        },
        "hub-event-plans-changed.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<List<PlanDto>>(a[1].toString())
        },
        // A2UI (plan 462): content is judged by the a2ui tests (A2uiBindingTest, A2uiRegistryTest, A2uiExamplesTest); here only that it parses.
        "a2ui-catalog.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["components"]!!.jsonArray.also { assertTrue(it.size > 50) } },
        "a2ui-component-examples.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject.also { assertTrue(it.size > 50) } },
        "a2ui-binding-cases.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["cases"]!!.jsonArray.also { assertTrue(it.isNotEmpty()) } },
        "a2ui-chart-cases.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject["cases"]!!.jsonArray.also { assertTrue(it.isNotEmpty()) } },
        // C34-C37.
        "hub-event-turn-upserted-a2ui.json" to { s -> upserted(s) },
        "hub-event-turn-upserted-a2ui-question.json" to { s -> upserted(s) },
        "hub-event-turn-upserted-a2ui-deleted.json" to { s -> upserted(s) },
        "hub-event-turn-upserted-question-card.json" to { s -> upserted(s) },
        "hub-event-turn-upserted-question-card-answered.json" to { s -> upserted(s) },
        "hub-conversation-a2ui.json" to { s -> DysonJson.decodeFromString<ConversationDto>(s) },
        "hub-pipeline-card.json" to { s -> DysonJson.decodeFromString<PipelineCardDto>(s) },
        "hub-submit-a2ui-action-args.json" to { s ->
            val a = DysonJson.parseToJsonElement(s).jsonArray
            assertEquals(5, a.size)
            a
        },
        // C45 (plan 522).
        "hub-meta-hud.json" to { s -> DysonJson.decodeFromString<MetaHudDto>(s) },
        "hub-event-meta-hud-changed.json" to { s ->
            val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
            a[0] to DysonJson.decodeFromString<MetaHudDto>(a[1].toString())
        },
        // C46 (F63): `[active]`, one JSON boolean.
        "hub-event-desktop-active.json" to { s ->
            DysonJson.parseToJsonElement(s).jsonArray.also { assertEquals(true, it.single().toString().toBooleanStrict()) }
        },
        // C39-C42 (plan 468): desktop-only consumers, PARITY.md rows C39-C42 (Android n/a); here only that the fixtures parse.
        "auth-request-body-desktop.json" to { s -> DysonJson.parseToJsonElement(s).jsonObject },
        "hub-scratch-files.json" to { s -> DysonJson.parseToJsonElement(s).jsonArray },
        "hub-event-scratch-changed.json" to { s -> DysonJson.parseToJsonElement(s).jsonArray },
        "hub-session-todos.json" to { s -> DysonJson.parseToJsonElement(s).jsonArray },
        "hub-stop-agent-args.json" to { s -> DysonJson.parseToJsonElement(s).jsonArray },
    )

    private fun upserted(s: String): Pair<kotlinx.serialization.json.JsonElement, TurnDto> {
        val a: JsonArray = DysonJson.parseToJsonElement(s).jsonArray
        return a[0] to DysonJson.decodeFromString<TurnDto>(a[1].toString())
    }

    @Test
    fun a2uiTurnFixturesCarryTheSurface() {
        val (sid, turn) = upserted(Fixtures.text("hub-event-turn-upserted-a2ui.json"))
        assertEquals("d4e5f6a7-b8c9-4d0e-9f1a-2b3c4d5e6f70", (sid as kotlinx.serialization.json.JsonPrimitive).content)
        val a2ui = checkNotNull(turn.a2ui)
        assertEquals("deploy_status", (a2ui["surfaceId"] as kotlinx.serialization.json.JsonPrimitive).content)
        assertEquals(3, (a2ui["revision"] as kotlinx.serialization.json.JsonPrimitive).content.toInt())
        assertNull(upserted(Fixtures.text("hub-event-turn-upserted-a2ui-deleted.json")).second.a2ui)

        val q = upserted(Fixtures.text("hub-event-turn-upserted-a2ui-question.json")).second
        assertEquals("layout", (checkNotNull(q.a2ui)["surfaceId"] as kotlinx.serialization.json.JsonPrimitive).content)
        assertEquals(2, q.a2ui!!["embeddedQuestions"]!!.jsonArray.size)
        assertNotNull(q.a2ui!!["embeddedQuestions"]!!.jsonArray[0].jsonObject["card"])

        // C34c: a root Meta question turn carries its derived A2UI card next to the question and actions.
        val open = upserted(Fixtures.text("hub-event-turn-upserted-question-card.json")).second
        val card = checkNotNull(open.a2ui)
        val qid = checkNotNull(open.question).id
        assertEquals("dyson_question_" + qid.replace("-", ""), (card["surfaceId"] as kotlinx.serialization.json.JsonPrimitive).content)
        assertEquals(qid, (card["questionId"] as kotlinx.serialization.json.JsonPrimitive).content)
        assertTrue(open.actions.isNotEmpty())
        assertTrue("submit" in card.toString())
        val answered = upserted(Fixtures.text("hub-event-turn-upserted-question-card-answered.json")).second
        assertNotNull(answered.question!!.answer)
        assertTrue("\"submit\"" !in answered.a2ui.toString())

        val turns = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-a2ui.json")).turns
        assertEquals(2, turns.size)
        assertEquals("report", (checkNotNull(turns[0].a2ui)["surfaceId"] as kotlinx.serialization.json.JsonPrimitive).content)
        assertTrue(turns[1].questionEmbedded)
        assertNull(turns[1].question)
    }

    @Test
    fun metaHudFixturesCarryTheHudSurface() {
        val hud = DysonJson.decodeFromString<MetaHudDto>(Fixtures.text("hub-meta-hud.json"))
        assertEquals("c3d4e5f6-a7b8-4c9d-8e0f-1a2b3c4d5e6f", hud.turnId)
        assertEquals(3, hud.revision)
        assertEquals("meta_hud_surface", (hud.surface["surfaceId"] as kotlinx.serialization.json.JsonPrimitive).content)
        assertTrue("open_plan:464" in hud.surface.toString())
        val a = DysonJson.parseToJsonElement(Fixtures.text("hub-event-meta-hud-changed.json")).jsonArray
        assertEquals(hud, DysonJson.decodeFromString<MetaHudDto>(a[1].toString()))
        // A cleared HUD is a JSON null payload; GetMetaHud likewise answers null.
        assertNull(DysonJson.decodeFromString<MetaHudDto?>("null"))
    }

    @Test
    fun pipelineCardFixtureDecodesTypedRunAndJobs() {
        val card = DysonJson.decodeFromString<PipelineCardDto>(Fixtures.text("hub-pipeline-card.json"))
        assertTrue(card.isActive)
        val g = card.groups[0]
        assertEquals(3, g.hiddenJobs)
        val run = checkNotNull(g.runDto())
        assertEquals(12L, run.runId)
        assertTrue(run.isRunning)
        assertEquals("open_url:https://github.com/example/repo/actions/runs/12", run.openFunc)
        val jobs = g.jobDtos()
        assertEquals(listOf(101L, 102L), jobs.map { it.id })
        assertEquals("1m 12s", jobs[0].duration)
        assertNull(card.groups[1].runDto())
        assertEquals("Job 999 not found", card.groups[1].jobDtos().single().message)
    }

    @Test
    fun submitA2uiActionArgsMatchTheFixture() {
        val fixture = DysonJson.parseToJsonElement(Fixtures.text("hub-submit-a2ui-action-args.json")).jsonArray
        val model = fixture[4].jsonObject
        val args = RemoteHub.a2uiActionArgs(
            fixture[0].toString().trim('"'), fixture[1].toString().trim('"'), fixture[2].toString().trim('"'), fixture[3].toString().trim('"'), model,
        )
        assertEquals(listOf<Any?>("d4e5f6a7-b8c9-4d0e-9f1a-2b3c4d5e6f70", "5a6b7c8d-9e0f-4a1b-8c2d-3e4f5a6b7c8d", "deploy_form", "submit"), args.take(4))
        assertEquals(com.google.gson.JsonParser.parseString(model.toString()), args[4])
    }

    @Test
    fun everyFixtureFileDecodes() {
        val dir = File(checkNotNull(javaClass.classLoader.getResource("v1/info.json")).toURI()).parentFile
        val files = dir.listFiles { f -> f.extension == "json" && f.name != "strings.json" }!!.map { it.name }.toSet()
        assertEquals("fixture files without a decoder (add one) or decoders without a file", files, decoders.keys)
        for (name in files) assertNotNull(name, decoders.getValue(name)(Fixtures.text(name)))
    }

    @Test
    fun conversationPageDecodesUnknownKindQuestionsAndTimestamps() {
        val page = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-page.json"))
        assertTrue(page.hasMore)
        assertEquals("SomeFutureKind", page.turns[0].kind)
        val answered = page.turns[1].question!!
        assertTrue(answered.multiSelect)
        assertEquals(listOf("Android", "iOS"), answered.answer!!.selected)
        assertEquals("and a quick smoke on macOS", answered.answer!!.customText)
        assertNull(page.turns[2].question!!.answer)
        assertNull(page.turns[4].completedUtc)
        assertEquals("3f6a1c2e-8b4d-4f7a-9e05-c1d2b3a4f5e6", page.turns[5].clientMessageId)
        page.turns.forEach { assertNotNull(it.id, parseUtc(it.startedUtc)) }
        page.turns.mapNotNull { it.completedUtc }.forEach { assertNotNull(it, parseUtc(it)) }
    }

    @Test
    fun sessionModelAndImageFixturesKeepTheirFields() {
        val m = DysonJson.decodeFromString<SessionModelDto>(Fixtures.text("hub-session-model.json"))
        assertEquals("medium", m.current.effort)
        assertEquals("high", m.current.defaultEffort)
        assertEquals(3, m.models.size)
        assertTrue(m.models[2].efforts.isEmpty())
        val args = DysonJson.parseToJsonElement(Fixtures.text("hub-send-prompt-images-args.json")).jsonArray
        val images = args[3].jsonArray.map { DysonJson.decodeFromString<ImageUploadDto>(it.toString()) }
        assertEquals("IMG_0001.jpg", images[0].fileName)
        assertNull(images[1].fileName)
        assertTrue(images[1].dataBase64.isNotEmpty())
        val turns = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-meta.json")).turns
        assertEquals("open the plan", turns[0].instruction) // a voice input maps to a user bubble
        assertNull(turns[0].assistantText)
        assertEquals(0, turns[1].imageCount)
        assertEquals(2, turns[2].imageCount)
        assertEquals(1, turns[3].imageCount)
    }

    @Test
    fun timestampsWithZeroThreeAndSevenFractionDigitsParse() {
        assertEquals(1_794_997_600L, parseUtc("2026-11-18T10:26:40Z")!!.epochSecond)
        assertNotNull(parseUtc("2026-11-27T14:20:31.904Z"))
        assertNotNull(parseUtc("2026-11-29T09:58:12.2210945Z"))
        assertNull(parseUtc("nope"))
        assertNull(parseUtc(null))
    }

    @Test
    fun sessionsAllowMissingTitleAndPascalCaseStatus() {
        val s = DysonJson.decodeFromString<List<SessionDto>>(Fixtures.text("hub-sessions.json"))
        assertNull(s[2].title)
        assertEquals("Completed", s[2].status)
        assertEquals("Meta Agent", s[1].agentMode)
        assertTrue(s[1].isMetaAgent)
        assertEquals(2, s[0].queuedCount)
    }

    @Test
    fun metaPanelPayloadsKeepTheirTreeAndArchiveMarker() {
        val agents = DysonJson.decodeFromString<MetaAgentsDto>(Fixtures.text("hub-meta-agents.json")).agents
        assertEquals(2, agents.size)
        assertEquals(2, agents[0].children.size)
        assertEquals(2, agents[0].todoDone); assertEquals(5, agents[0].todoTotal)
        assertNull(agents[1].activity) // persisted nodes carry no live fields
        assertEquals("Failed", agents[1].children.single().status)
        assertEquals("Dyson Bug Review", agents[1].children.single().agentMode)
        val plans = DysonJson.decodeFromString<List<PlanDto>>(Fixtures.text("hub-plans.json"))
        assertEquals(listOf(14L, 13L, 12L, 11L, 9L), plans.map { it.id })
        assertEquals(listOf(9L), plans.filter { it.archivedUtc != null }.map { it.id })
        plans.forEach { assertNotNull(parseUtc(it.updatedUtc)) }
        val plan = DysonJson.decodeFromString<PlanDetailDto>(Fixtures.text("hub-plan.json"))
        assertEquals(14L, plan.id)
        assertTrue(plan.markdown.isNotBlank())
    }

    @Test
    fun minimalPayloadsDecodeWithEveryOptionalFieldMissing() {
        val turn = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-minimal.json")).turns.single()
        assertNull(turn.instruction); assertNull(turn.assistantText); assertNull(turn.title)
        assertNull(turn.completedUtc); assertNull(turn.clientMessageId); assertNull(turn.question)
        assertEquals(0, turn.toolCallCount)
        val poll = DysonJson.decodeFromString<AuthPoll>("""{"status":"denied"}""")
        assertNull(poll.token); assertNull(poll.deviceId); assertNull(poll.retryAfterMs)
        assertNull(DysonJson.decodeFromString<SendPromptResult>("""{"turnId":"t","queued":false}""").clientMessageId)
        assertNull(DysonJson.decodeFromString<WorkDirectoryDto>("""{"id":"a","name":"n","path":"p"}""").lastOpenedUtc)
        val q = DysonJson.decodeFromString<TurnDto>("""{"id":"a","kind":"Normal","startedUtc":"2026-11-29T09:00:00Z","question":{"id":"q","question":"?"}}""").question!!
        assertTrue(q.choices.isEmpty()); assertFalse(q.multiSelect); assertNull(q.answer)
    }

    @Test
    fun toolCallFixturesKeepStatusesFlagsAndIgnoreFutureFields() {
        val turns = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-tool-calls.json")).turns
        val old = turns[0]
        assertTrue(old.toolCallCount > old.toolCalls.size) // older calls were cut by the server's window
        val live = turns[1]
        assertEquals(7, live.toolCalls.size)
        assertEquals(listOf("Completed", "Failed", "Completed", "Completed", "Working", "Queued", "Paused"), live.toolCalls.map { it.status })
        assertEquals(listOf(0, 0, 0, 1, 1, 1, 1), live.toolCalls.map { it.round })
        assertEquals("Paused", live.toolCalls.last().status) // unknown status survives as raw text
        assertNull(live.toolCalls.last().summary)
        assertTrue(live.toolCalls[1].isError)
        assertFalse(live.toolCalls[0].isError)
        assertTrue(live.toolCalls[2].redacted)
        assertFalse(live.toolCalls[0].redacted)
        assertNull(live.toolCalls[2].resultPreview)
        assertNull(live.toolCalls[4].completedUtc)
        live.toolCalls.mapNotNull { it.startedUtc }.forEach { assertNotNull(it, parseUtc(it)) }
        assertEquals(listOf(0, 1), live.interimTexts.map { it.round })
        assertTrue(live.interimTexts[1].text.contains("seconds"))
        assertTrue(old.interimTexts.isEmpty())
        // a turn without the C27 fields (old server, Meta root) decodes with empty defaults
        val plain = DysonJson.decodeFromString<ConversationDto>(Fixtures.text("hub-conversation-page.json")).turns
        assertTrue(plain.all { it.toolCalls.isEmpty() && it.interimTexts.isEmpty() })

        val detail = DysonJson.decodeFromString<ToolCallDetailDto>(Fixtures.text("hub-tool-call.json"))
        assertEquals("Failed", detail.status)
        assertTrue(detail.argumentsTruncated)
        assertTrue(detail.resultTruncated)
        assertTrue(detail.isError)
        assertFalse(detail.redacted)
        assertTrue(detail.argumentsJson.startsWith("{"))
        assertTrue(detail.result!!.contains("Expected: 200"))
        assertNull(detail.argumentsError)

        val pushed = DysonJson.decodeFromString<List<kotlinx.serialization.json.JsonElement>>(Fixtures.text("hub-event-turn-upserted-tool-calls.json"))
        val pushedTurn = DysonJson.decodeFromString<TurnDto>(pushed[1].toString())
        assertEquals("Working", pushedTurn.toolCalls.single().status)
        assertNull(pushedTurn.completedUtc)
    }

    @Test
    fun turnCommentsDecodeAndDefaultToEmpty() {
        val harness = DysonJson.decodeFromString<TurnDto>("""{"id":"h","kind":"SubagentReportProcessing","startedUtc":"2026-12-07T09:00:00Z","toolCallCount":0,"comments":["steer"]}""")
        assertEquals(listOf("steer"), harness.comments)
        assertNull(harness.instruction)
        val old = DysonJson.decodeFromString<TurnDto>("""{"id":"o","kind":"Normal","startedUtc":"2026-12-07T09:00:00Z"}""")
        assertTrue(old.comments.isEmpty())
    }

    @Test
    fun problemTitleIsTheStableKeyWhateverTypeSays() {
        fun title(f: String) = DysonJson.decodeFromString<ProblemDetails>(Fixtures.text(f)).title
        assertEquals("invalid_token", title("problem-invalid-token.json"))
        assertEquals("revoked", title("problem-revoked.json"))
        assertEquals("too_many_pending", title("problem-too-many-pending.json")) // no `type` at all
        assertEquals("rate_limited", title("problem-rate-limited.json"))
        assertEquals("server_error", title("problem-server-error.json"))
        assertEquals("invalid_request", title("problem-bad-request.json"))
    }

    @Test
    fun requestBodyEncodesLikeTheFixture() {
        val body = DysonJson.encodeToString(AuthRequestBody(deviceName = "Pixel 9", appVersion = "1.0.0"))
        assertEquals(DysonJson.parseToJsonElement(Fixtures.text("auth-request-body.json")), DysonJson.parseToJsonElement(body))
    }

    @Test
    fun contractVersionGate() {
        assertEquals(ContractCheck.Compatible, checkContract(1, 1))
        assertEquals(ContractCheck.UpdateApp, checkContract(2, 1))
        assertEquals(ContractCheck.UpdateDesktop, checkContract(0, 1))
        assertEquals(ContractCheck.UpdateDesktop, checkContract(null, 1))
    }

    @Test
    fun txtRecordsFixtureIsAnObject() {
        assertTrue(DysonJson.parseToJsonElement(Fixtures.text("txt-records.json")) is JsonObject)
    }
}

/** C28: its own class because [FuncRouter] parses URLs with android.net.Uri, which needs Robolectric. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ProtocolFixturesActionsTest {
    @Test
    fun actionsFixtureKeepsRunsOnAndRoutesOnlyThePhoneFuncs() {
        val pushed = DysonJson.parseToJsonElement(Fixtures.text("hub-event-turn-upserted-actions.json")).jsonArray
        val actions = DysonJson.decodeFromString<TurnDto>(pushed[1].toString()).actions
        assertEquals(8, actions.size)
        assertTrue(actions.take(5).all { it.isPhone })
        assertTrue(actions.take(5).all { FuncRouter.route(it.func) != null })
        assertEquals(FuncRoute.OpenFolder(""), FuncRouter.route(actions[3].func))
        assertFalse(actions[5].isPhone) // pc, custom key
        assertNull(FuncRouter.route(actions[5].func))
        assertFalse(actions[6].isPhone) // pc, bad path
        assertNull(FuncRouter.route("open_file:../secrets.txt"))
        assertFalse(actions[7].isPhone) // "watch": unknown runsOn is pc even though the func itself is routable
        assertEquals("watch", actions[7].runsOn)
    }

    @Test
    fun aTurnFromAnOldServerHasNoActions() {
        assertTrue(DysonJson.decodeFromString<TurnDto>("""{"id":"o","kind":"Normal","startedUtc":"2026-12-07T09:00:00Z"}""").actions.isEmpty())
    }
}
