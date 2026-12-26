package co.entitysystems.dysonremote.a2ui

import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.testing.Fixtures
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Runs the shared a2ui-binding-cases.json (generated from the C# engine) against the Kotlin port, plus a few inline cases. */
class A2uiBindingTest {
    private val cases = DysonJson.parseToJsonElement(Fixtures.text("a2ui-binding-cases.json")).jsonObject["cases"]!!.jsonArray

    @Test
    fun sharedCasesMatchTheEngine() {
        assertTrue(cases.size > 80)
        val failures = ArrayList<String>()
        for (case in cases) {
            val c = case.jsonObject
            val name = c["name"]!!.jsonPrimitive.content
            try {
                check(c)
            } catch (e: AssertionError) {
                failures += "$name: ${e.message}"
            }
        }
        assertTrue("failing cases:\n" + failures.joinToString("\n"), failures.isEmpty())
    }

    private fun check(c: JsonObject) {
        val op = c["op"]!!.jsonPrimitive.content
        val model = c["model"] as? JsonObject ?: JsonObject(emptyMap())
        val scope = c["scope"]?.jsonPrimitive?.content ?: ""
        val input = c["input"]
        val expected = c["expected"]
        when (op) {
            "resolveString" -> assertEquals(expected!!.jsonPrimitive.content, A2uiBinding.resolveString(input, model, scope))
            "resolveNumber" -> {
                val want = (expected as? JsonPrimitive)?.takeIf { it !is JsonNull }?.doubleOrNull
                val got = A2uiBinding.resolveNumber(input, model, scope)
                if (want == null) assertNull(got) else assertEquals(want, got!!, 1e-9)
            }
            "resolveBool" -> assertEquals(expected!!.jsonPrimitive.booleanOrNull, A2uiBinding.resolveBool(input, model, scope))
            "resolveStringList" ->
                assertEquals(expected!!.jsonArray.map { it.jsonPrimitive.content }, A2uiBinding.resolveStringList(input, model, scope))
            "evaluate" -> assertEquals(expected, A2uiBinding.evaluate(input!!.jsonObject, model, scope))
            "failedChecks" ->
                assertEquals(expected!!.jsonArray.map { it.jsonPrimitive.content }, A2uiBinding.failedChecks(input!!.jsonObject, model, scope))
            "expandChildren" -> assertEquals(
                expected!!.jsonArray.map { it.jsonObject["componentId"]!!.jsonPrimitive.content to it.jsonObject["scope"]!!.jsonPrimitive.content },
                A2uiBinding.expandChildren(input, model, scope).map { it.id to it.scope },
            )
            "write" -> {
                val i = input!!.jsonObject
                val result = A2uiBinding.write(model, i["pointer"]!!.jsonPrimitive.content, i["value"])
                val want = expected!!.jsonObject
                if (want["ok"]!!.jsonPrimitive.booleanOrNull == true) {
                    assertEquals(want["model"], (result as A2uiWriteResult.Ok).model)
                } else {
                    assertTrue("expected a rejected write, got $result", result is A2uiWriteResult.Error)
                }
            }
            "formatNumber" -> {
                val i = input!!.jsonObject
                assertEquals(
                    expected!!.jsonPrimitive.content,
                    A2uiFormat.number(i["value"]!!.jsonPrimitive.doubleOrNull!!, i["format"]?.jsonPrimitive?.content, i["unit"]?.jsonPrimitive?.content),
                )
            }
            "formatDate" -> assertEquals(expected!!.jsonPrimitive.content, A2uiFormat.date(input!!.jsonPrimitive.content))
            "questionCoupling" -> {
                val i = input!!.jsonObject
                val result = A2uiBinding.questionCoupling(
                    model, i["pointer"]!!.jsonPrimitive.content, i["value"],
                    i["multiSelect"]!!.jsonPrimitive.booleanOrNull!!, i["hasCustom"]!!.jsonPrimitive.booleanOrNull!!,
                )
                assertEquals(expected, (result as A2uiWriteResult.Ok).model)
            }
            else -> throw AssertionError("unknown op $op: add it to A2uiBindingTest")
        }
    }

    @Test
    fun everyOpInTheFixtureIsCovered() {
        val ops = cases.map { it.jsonObject["op"]!!.jsonPrimitive.content }.toSet()
        assertEquals(
            setOf("resolveString", "resolveNumber", "resolveBool", "resolveStringList", "evaluate", "failedChecks", "expandChildren", "write", "formatNumber", "formatDate", "questionCoupling"),
            ops,
        )
    }

    @Test
    fun templateExpansionIsCappedAt200() {
        val model = JsonObject(mapOf("n" to JsonArray(List(500) { JsonPrimitive(it) })))
        val template = JsonObject(mapOf("componentId" to JsonPrimitive("c"), "path" to JsonPrimitive("/n")))
        assertEquals(200, A2uiBinding.expandChildren(template, model).size)
    }

    @Test
    fun surfaceStateWriteSetsDirtyAndKeepsTheOldModelOnRejection() {
        val state = A2uiSurfaceState(JsonObject(mapOf("a" to JsonPrimitive("x"))))
        assertFalse(state.dirty)
        assertFalse(state.write("not-a-pointer", JsonPrimitive(1)))
        assertFalse(state.dirty)
        assertTrue(state.write("/a", JsonPrimitive("y")))
        assertTrue(state.dirty)
        assertEquals("y", A2uiBinding.resolveString(JsonObject(mapOf("@path" to JsonPrimitive("/a"))), state.model, ""))
    }

    @Test
    fun jsonElementTypeUsedByTheHelpersIsPlainKotlinxJson() {
        val e: JsonElement = JsonPrimitive(true)
        assertEquals(true, e.jsonPrimitive.booleanOrNull)
    }
}
