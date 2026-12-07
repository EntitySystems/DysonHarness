package com.entitysystems.dyson.remote.a2ui

import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.protocol.PipelineCardDto
import com.google.gson.JsonObject as GsonObject
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class A2uiHubArgsTest {
    @Test
    fun submitActionArgsArePositionalWithTheModelAsAJsonTree() {
        val model = JsonObject(mapOf("name" to JsonPrimitive("Ada"), "n" to JsonPrimitive(2)))
        val args = RemoteHub.a2uiActionArgs("sess", "turn", "surf", "btn", model)
        assertEquals(5, args.size)
        assertEquals(listOf<Any?>("sess", "turn", "surf", "btn"), args.take(4))
        val tree = args[4] as GsonObject
        assertEquals("Ada", tree.get("name").asString)
        assertEquals(2, tree.get("n").asInt)
    }

    @Test
    fun pipelineCardDecodesWithOptionalFieldsMissing() {
        val card = DysonJson.decodeFromString<PipelineCardDto>("""{"groups":[{"jobs":[{"id":"j"}],"hiddenJobs":2}],"isActive":true}""")
        assertTrue(card.isActive)
        assertEquals(2, card.groups.single().hiddenJobs)
        assertEquals("j", card.groups.single().jobs.single().jsonObject["id"]?.let { (it as JsonPrimitive).content })
    }
}
