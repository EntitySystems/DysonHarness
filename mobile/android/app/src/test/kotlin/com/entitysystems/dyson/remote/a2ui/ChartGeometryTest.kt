package com.entitysystems.dyson.remote.a2ui

import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.testing.Fixtures
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

/** Runs every case of the shared `a2ui-chart-cases.json` (the same file the C# engine tests) against [ChartGeometry] & co. */
class ChartGeometryTest {
    private val cases = DysonJson.parseToJsonElement(Fixtures.text("a2ui-chart-cases.json")).jsonObject["cases"]!!.jsonArray.map { it.jsonObject }

    @Test
    fun everyFixtureCaseMatches() {
        assertTrue(cases.size >= 40)
        for (c in cases) {
            val name = c["name"]!!.jsonPrimitive.content
            val input = c["input"]!!
            val actual = run(c["op"]!!.jsonPrimitive.content, input)
            assertSame(name, c["expected"]!!, actual)
        }
    }

    private fun run(op: String, input: JsonElement): JsonElement = when (op) {
        "niceTicks" -> {
            val o = input.jsonObject
            val a = ChartGeometry.niceTicks(o["min"]!!.dbl(), o["max"]!!.dbl(), o["maxTicks"]?.dbl()?.toInt() ?: 5)
            obj("min" to num(a.min), "max" to num(a.max), "step" to num(a.step), "ticks" to JsonArray(a.ticks.map { num(it) }))
        }
        "clampHeight" -> num(ChartGeometry.clampHeight(input.dbl().toInt()).toDouble())
        "capViolation" -> {
            val o = input.jsonObject
            val at = A2uiChart.capViolation(o["data"]!!.jsonArray, o["xKey"]?.jsonPrimitive?.content, A2uiChart.parseSeries(o["series"]))
            if (at == null) JsonNull else num(at.toDouble())
        }
        "normalize" -> {
            val o = input.jsonObject
            val d = A2uiChart.normalize(o["data"], o["xKey"]?.jsonPrimitive?.content, A2uiChart.parseSeries(o["series"]), o["pie"]?.jsonPrimitive?.content == "true")
            obj(
                "categories" to JsonArray(d.categories.map { JsonPrimitive(it) }),
                "series" to JsonArray(d.series.map { s ->
                    obj("key" to JsonPrimitive(s.key), "label" to JsonPrimitive(s.label), "values" to JsonArray(s.values.map { v -> if (v == null) JsonNull else num(v) }))
                }),
                "dropped" to num(d.dropped.toDouble()), "truncated" to JsonPrimitive(d.truncated), "rowsCut" to JsonPrimitive(d.rowsCut),
                "seriesCut" to JsonPrimitive(d.seriesCut), "isEmpty" to JsonPrimitive(d.isEmpty),
            )
        }
        "geometry" -> {
            val o = input.jsonObject
            summary(ChartGeometry.fromComponent(o["component"]!!.jsonObject, o["dataModel"] ?: JsonObject(emptyMap()), ""))
        }
        "mapPlot" -> {
            val plot = MapPlot.build(input.jsonArray.map { it.jsonArray[0].dbl() to it.jsonArray[1].dbl() })
            obj(
                "points" to JsonArray(plot.points.map { obj("x" to JsonPrimitive(ChartGeometry.f(it.first)), "y" to JsonPrimitive(ChartGeometry.f(it.second))) }),
                "routePoints" to JsonPrimitive(plot.routePoints),
            )
        }
        else -> error("unknown op $op")
    }

    private fun summary(g: ChartGeometry): JsonObject {
        fun s(v: String?): JsonElement = if (v == null) JsonNull else JsonPrimitive(v)
        fun strings(v: List<String>) = JsonArray(v.map { JsonPrimitive(it) })
        return obj(
            "kind" to JsonPrimitive(g.kind.name), "isEmpty" to JsonPrimitive(g.isEmpty), "height" to num(g.height.toDouble()),
            "title" to s(g.title), "subtitle" to s(g.subtitle), "caption" to s(g.caption), "message" to s(g.message),
            "truncated" to JsonPrimitive(g.truncated), "truncationNote" to s(g.truncationNote), "dropped" to num(g.dropped.toDouble()),
            "ignoredNote" to s(g.ignoredNote), "showLegend" to JsonPrimitive(g.showLegend), "description" to s(g.description),
            "centerText" to s(g.centerText), "labels" to strings(g.labels.map { it.text }), "legend" to strings(g.legend.map { it.label }),
            "tableHeader" to strings(g.tableHeader), "tableRows" to JsonArray(g.tableRows.map { strings(it) }),
            "paths" to num(g.paths.size.toDouble()), "dots" to num(g.dots.size.toDouble()), "rects" to num(g.rects.size.toDouble()),
            "arcs" to num(g.arcs.size.toDouble()), "arcDegrees" to JsonArray(g.arcs.map { num(Math.round(it.degrees * 100) / 100.0) }),
        )
    }

    private fun JsonElement.dbl(): Double = jsonPrimitive.doubleOrNull ?: error("not a number: $this")
    private fun num(v: Double): JsonElement = JsonPrimitive(v)
    private fun obj(vararg p: Pair<String, JsonElement>) = JsonObject(p.toMap())

    /** Structural equality with numbers compared by value (1 == 1.0). */
    private fun assertSame(path: String, expected: JsonElement, actual: JsonElement) {
        when {
            expected is JsonObject -> {
                assertTrue("$path: object expected, got $actual", actual is JsonObject)
                assertEquals("$path keys", expected.keys, (actual as JsonObject).keys)
                for ((k, v) in expected) assertSame("$path.$k", v, actual.getValue(k))
            }
            expected is JsonArray -> {
                assertTrue("$path: array expected, got $actual", actual is JsonArray)
                assertEquals("$path size", expected.size, (actual as JsonArray).size)
                expected.forEachIndexed { i, v -> assertSame("$path[$i]", v, actual[i]) }
            }
            expected is JsonNull -> assertTrue("$path: null expected, got $actual", actual is JsonNull)
            else -> {
                val e = expected.jsonPrimitive
                val a = actual.jsonPrimitive
                val en = if (e.isString) null else e.doubleOrNull
                val an = if (a.isString) null else a.doubleOrNull
                if (en != null && an != null) assertTrue("$path: expected $en, got $an", abs(en - an) < 1e-9) else assertEquals(path, e.content, a.content)
            }
        }
    }
}
