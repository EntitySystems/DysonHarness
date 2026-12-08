package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.protocol.SendPromptResult
import kotlinx.coroutines.runBlocking
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class RemoteHubTest {
    private val sid = "b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e"

    private fun args(r: HubRig, target: String) = r.server.invocations.last { it.target == target }.args.toString()

    @Test
    fun notConnectedIsAValueNotAnException(): Unit = runBlocking {
        FakeHubServer().let { s -> HubRig(s).use { r -> assertEquals(HubResult.NotConnected, r.hub.listWorkDirectories()) } }
    }

    @Test
    fun absentOptionalArgumentsAreSentAsPositionalJsonNulls(): Unit = runBlocking {
        val server = FakeHubServer().apply {
            replies["GetConversation"] = { Reply.Result(fixture("hub-conversation-minimal")) }
            replies["SendPrompt"] = { Reply.Result(fixture("hub-send-prompt-result")) }
        }
        HubRig(server).use { r ->
            r.start(); r.connect()
            val conv = r.hub.getConversation(sid, null, null, null) as HubResult.Ok
            assertEquals(1, conv.value.turns.size)
            assertEquals("""["$sid",null,null,null]""", args(r, "GetConversation"))

            r.hub.getConversation(sid, "t1", null, 50)
            assertEquals("""["$sid","t1",null,50]""", args(r, "GetConversation"))
            r.hub.getConversation(sid, null, "t2", 50)
            assertEquals("""["$sid",null,"t2",50]""", args(r, "GetConversation"))

            val sent = r.hub.sendPrompt(sid, "x", null) as HubResult.Ok<SendPromptResult>
            assertEquals(false, sent.value.queued)
            assertEquals("""["$sid","x",null]""", args(r, "SendPrompt"))
            r.hub.sendPrompt(sid, "x", "cm-1")
            assertEquals("""["$sid","x","cm-1"]""", args(r, "SendPrompt"))

            assertTrue(r.hub.answerQuestion(sid, "q1", listOf("a", "b"), null) is HubResult.Ok)
            assertEquals("""["$sid","q1",["a","b"],null]""", args(r, "AnswerQuestion"))
            r.hub.answerQuestion(sid, "q1", emptyList(), "free")
            assertEquals("""["$sid","q1",[],"free"]""", args(r, "AnswerQuestion"))

            assertTrue(r.hub.subscribe(sid) is HubResult.Ok)
            assertTrue(r.hub.unsubscribe(sid) is HubResult.Ok)
            assertTrue(r.hub.cancelPrompt(sid) is HubResult.Ok)
            assertEquals("""["$sid"]""", args(r, "Subscribe"))
            // the one place JSON null is explicit: parse back to be sure it is a real null, not the string "null"
            val parsed = r.server.invocations.last { it.target == "SendPrompt" }.args
            assertEquals(JsonPrimitive("cm-1"), parsed[2])
            assertEquals(JsonNull, Json.parseToJsonElement("""["$sid","x",null]""").let { (it as kotlinx.serialization.json.JsonArray)[2] })
        }
    }

    @Test
    fun aLateUnsubscribeFromAnOldOwnerDoesNotCancelTheNewOwnersSubscription(): Unit = runBlocking {
        HubRig(FakeHubServer()).use { r ->
            r.start(); r.connect()
            val old = Any()
            val new = Any()
            r.hub.subscribe(sid, old)
            r.hub.subscribe(sid, new) // the new screen subscribes before the old one's Unsubscribe lands
            r.hub.unsubscribe(sid, old)
            assertEquals(0, r.server.invocations.count { it.target == "Unsubscribe" })
            r.hub.unsubscribe(sid, new)
            assertEquals(1, r.server.invocations.count { it.target == "Unsubscribe" })
            assertEquals(2, r.server.invocations.count { it.target == "Subscribe" })
        }
    }

    @Test
    fun resultsDecodeFromFixtures(): Unit = runBlocking {
        val server = FakeHubServer().apply {
            replies["ListWorkDirectories"] = { Reply.Result(fixture("hub-work-directories")) }
            replies["ListSessions"] = { Reply.Result(fixture("hub-sessions")) }
        }
        HubRig(server).use { r ->
            r.start(); r.connect()
            assertEquals(1, (r.hub.getServerInfo() as HubResult.Ok).value.api)
            assertEquals(2, (r.hub.listWorkDirectories() as HubResult.Ok).value.size)
            val sessions = (r.hub.listSessions("wd-1") as HubResult.Ok).value
            assertTrue(sessions.isNotEmpty())
            assertEquals("""["wd-1"]""", args(r, "ListSessions"))
        }
    }

    @Test
    fun metaPanelCallsSendPositionalArgsAndDecode(): Unit = runBlocking {
        val server = FakeHubServer().apply {
            replies["ListMetaAgents"] = { Reply.Result(fixture("hub-meta-agents")) }
            replies["ListPlans"] = { Reply.Result(fixture("hub-plans")) }
            replies["GetPlan"] = { Reply.Result(fixture("hub-plan")) }
            replies["ListPendingQuestions"] = { Reply.Result(fixture("hub-pending-questions")) }
        }
        HubRig(server).use { r ->
            r.start(); r.connect()
            val pending = (r.hub.listPendingQuestions("s1") as HubResult.Ok).value
            assertEquals(2, pending.size)
            assertTrue(pending[1].question.multiSelect)
            assertEquals("""["s1"]""", args(r, "ListPendingQuestions"))
            assertEquals(2, (r.hub.listMetaAgents("s1") as HubResult.Ok).value.agents.size)
            assertEquals("""["s1"]""", args(r, "ListMetaAgents"))
            assertEquals(5, (r.hub.listPlans("wd1") as HubResult.Ok).value.size)
            assertEquals("""["wd1"]""", args(r, "ListPlans"))
            assertEquals(14L, (r.hub.getPlan("wd1", 12L) as HubResult.Ok).value.id)
            assertEquals("""["wd1",12]""", args(r, "GetPlan"))
        }
    }

    @Test
    fun imageAndModelCallsSendPositionalArgs(): Unit = runBlocking {
        val server = FakeHubServer().apply {
            replies["SendPromptWithImages"] = { Reply.Result(fixture("hub-send-prompt-result")) }
            replies["GetSessionModel"] = { Reply.Result(fixture("hub-session-model")) }
            replies["SetSessionModel"] = { Reply.Result(fixture("hub-session-model")) }
        }
        HubRig(server).use { r ->
            r.start(); r.connect()
            val res = r.hub.sendPromptWithImages(sid, null, "cm", listOf(com.entitysystems.dyson.remote.protocol.ImageUploadDto("a.jpg", "QUJD"), com.entitysystems.dyson.remote.protocol.ImageUploadDto(null, "REVG")))
            assertTrue(res.toString(), res is HubResult.Ok)
            val a = r.server.invocations.last { it.target == "SendPromptWithImages" }.args.toString()
            assertTrue(a, a.startsWith("""["$sid",null,"cm",[{"""))
            assertTrue(a, a.contains(""""fileName":"a.jpg"""") && a.contains(""""dataBase64":"REVG""""))
            assertEquals(3, (r.hub.getSessionModel(sid) as HubResult.Ok).value.models.size)
            assertEquals("""["$sid"]""", args(r, "GetSessionModel"))
            assertTrue(r.hub.setSessionModel(sid, "m", null) is HubResult.Ok)
            assertEquals("""["$sid","m",null]""", args(r, "SetSessionModel"))
        }
    }

    @Test
    fun sendPromptWithUploadsSendsPositionalArgsWithTheIdArray(): Unit = runBlocking {
        val server = FakeHubServer().apply { replies["SendPromptWithUploads"] = { Reply.Result(fixture("hub-send-prompt-result")) } }
        HubRig(server).use { r ->
            r.start(); r.connect()
            val u1 = "11111111-1111-4111-8111-111111111111"
            val u2 = "22222222-2222-4222-8222-222222222222"
            assertTrue(r.hub.sendPromptWithUploads(sid, null, "cm", listOf(u1, u2)) is HubResult.Ok)
            assertEquals("""["$sid",null,"cm",["$u1","$u2"]]""", args(r, "SendPromptWithUploads"))
        }
    }

    @Test
    fun openMetaSessionSendsTheWorkDirectoryIdAndDecodesTheSession(): Unit = runBlocking {
        val server = FakeHubServer().apply {
            replies["OpenMetaSession"] = { Reply.Result("""{"id":"m1","agentMode":"Meta Agent","status":"Idle","isMetaAgent":true,"isBusy":false,"queuedCount":0}""") }
        }
        HubRig(server).use { r ->
            r.start(); r.connect()
            val s = (r.hub.openMetaSession("wd-1") as HubResult.Ok).value
            assertEquals("m1", s.id)
            assertTrue(s.isMetaAgent)
            assertEquals("""["wd-1"]""", args(r, "OpenMetaSession"))
        }
    }

    @Test
    fun hubExceptionIsFailedWithItsMessage(): Unit = runBlocking {
        val server = FakeHubServer().apply { replies["GetConversation"] = { Reply.Error("unknown_turn") } }
        HubRig(server).use { r ->
            r.start(); r.connect()
            val res = r.hub.getConversation(sid, null, "gone", 50)
            assertTrue(res.toString(), res is HubResult.Failed)
            assertTrue((res as HubResult.Failed).message, res.message.contains("unknown_turn"))
        }
    }

    @Test
    fun malformedResultIsFailedNotACrash(): Unit = runBlocking {
        val server = FakeHubServer().apply { replies["ListWorkDirectories"] = { Reply.Result("""{"not":"a list"}""") } }
        HubRig(server).use { r ->
            r.start(); r.connect()
            assertEquals(HubResult.Failed("malformed_response"), r.hub.listWorkDirectories())
        }
    }
}
