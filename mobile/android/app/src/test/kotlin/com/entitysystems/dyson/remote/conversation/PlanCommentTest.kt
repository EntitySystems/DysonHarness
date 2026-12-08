package com.entitysystems.dyson.remote.conversation

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PlanCommentTest {
    private fun fixtureCases() = Json.parseToJsonElement(
        checkNotNull(javaClass.classLoader.getResourceAsStream("v1/plan-comment-message.json")) { "v1/plan-comment-message.json is not on the test classpath" }
            .readBytes().toString(Charsets.UTF_8),
    ).jsonObject.getValue("cases").jsonArray

    @Test
    fun everyFixtureCaseMatchesTheDesktopFormat() {
        val cases = fixtureCases()
        assertTrue(cases.isNotEmpty())
        var multi = false
        for (c in cases) {
            val o = c.jsonObject
            val name = o.getValue("name").jsonPrimitive.content
            val comments = o.getValue("comments").jsonArray.map { it.jsonObject }
            val items = comments.mapIndexed { i, it ->
                PlanCommentItem("i$i", planCommentExcerpt(it.getValue("selection").jsonPrimitive.content), it.getValue("comment").jsonPrimitive.content.trim())
            }
            if (items.size >= 2) multi = true
            val title = o["title"]?.takeIf { it !is kotlinx.serialization.json.JsonNull }?.jsonPrimitive?.content
            val expected = o.getValue("message").jsonPrimitive.content.replace("\r\n", "\n")
            assertEquals("case $name", expected, planCommentMessage(o.getValue("planId").jsonPrimitive.content.toLong(), title, items))
        }
        assertTrue("the fixture must cover a multi-comment batch", multi)
    }

    @Test
    fun everySessionFixtureCaseMatchesTheEngineFormat() {
        val cases = Json.parseToJsonElement(
            checkNotNull(javaClass.classLoader.getResourceAsStream("v1/session-comment-message.json")) { "v1/session-comment-message.json is not on the test classpath" }
                .readBytes().toString(Charsets.UTF_8),
        ).jsonObject.getValue("cases").jsonArray
        assertTrue(cases.isNotEmpty())
        var multiTurn = false
        for (c in cases) {
            val o = c.jsonObject
            val name = o.getValue("name").jsonPrimitive.content
            val items = o.getValue("comments").jsonArray.mapIndexed { i, e ->
                val it = e.jsonObject
                PlanCommentItem(
                    "i$i", planCommentExcerpt(it.getValue("selection").jsonPrimitive.content), it.getValue("comment").jsonPrimitive.content.trim(),
                    it.getValue("turnId").jsonPrimitive.content, it.getValue("fromAgent").jsonPrimitive.boolean,
                )
            }
            if (items.map { it.turnId }.distinct().size >= 2) multiTurn = true
            assertEquals("case $name", o.getValue("message").jsonPrimitive.content.replace("\r\n", "\n"), sessionCommentMessage(o.getValue("sessionId").jsonPrimitive.content, items))
        }
        assertTrue("the fixture must cover a batch with two distinct turn ids", multiTurn)
    }

    @Test
    fun sessionMessageLabelsTheSenderUsesLfAndEndsWithANewline() {
        val m = sessionCommentMessage("s", listOf(PlanCommentItem("1", "a", "first", "t1", false), PlanCommentItem("2", "b", "second", "t2", true)))
        assertTrue(m.startsWith("# Session comments on `metasession:s`\n\nEach comment quotes a message"))
        assertTrue(m.contains("**Turn:** `t1` · user\n\n**On:** a\n\nfirst\n\n---\n\n**Turn:** `t2` · Meta Agent\n\n**On:** b\n\nsecond\n"))
        assertTrue(m.endsWith("second\n"))
        assertFalse(m.contains('\r'))
    }

    @Test
    fun withAndTooLongCarryTheTurnFieldsForTheSessionBatch() {
        val editor = PlanCommentEditor("q", " typed ", turnId = "t1", fromAgent = true)
        assertEquals(listOf(PlanCommentItem("n", "q", "typed", "t1", true)), planCommentWith(emptyList(), editor, "n"))
        assertFalse(sessionCommentTooLong("s", emptyList(), editor))
        assertTrue(sessionCommentTooLong("s", emptyList(), PlanCommentEditor("q", "x".repeat(MAX_MESSAGE_CHARS), turnId = "t1")))
        val existing = listOf(PlanCommentItem("1", "q", "y".repeat(MAX_MESSAGE_CHARS - 700), "t1"))
        assertTrue(sessionCommentTooLong("s", existing, PlanCommentEditor("q", "x".repeat(700), turnId = "t2")))
        assertFalse(sessionCommentTooLong("s", existing, PlanCommentEditor("q", "z".repeat(100), editingId = "1", turnId = "t1")))
    }

    @Test
    fun slugKeepsAsciiLettersAndDigitsAndFoldsSeparators() {
        assertEquals("fix-the-build", planCommentSlug("Fix the build"))
        assertEquals("a-b-c-d", planCommentSlug("  A__b - c..d  "))
        assertEquals("v2-plan", planCommentSlug("V2 / Plan!"))
        assertEquals("caf", planCommentSlug("Café"))
        assertEquals("plan", planCommentSlug(""))
        assertEquals("plan", planCommentSlug("   "))
        assertEquals("plan", planCommentSlug(null))
        assertEquals("plan", planCommentSlug("---"))
        assertEquals("a", planCommentSlug("a - "))
    }

    @Test
    fun excerptTrimsFoldsNewlinesAndCapsAt120() {
        assertEquals("one two three", planCommentExcerpt("  one\r\ntwo\nthree \n"))
        assertEquals(120, planCommentExcerpt("x".repeat(500)).length)
        assertEquals("x".repeat(120), planCommentExcerpt("x".repeat(500)))
    }

    @Test
    fun messageHasOneSeparatorBetweenItemsUsesLfAndEndsWithANewline() {
        val m = planCommentMessage(7, "My plan", listOf(PlanCommentItem("1", "a", "first"), PlanCommentItem("2", "b", "second")))
        assertTrue(m.startsWith("# Plan comments on `metaplan:7/my-plan.md`\n\nPlan 7 can be edited in place with EditMetaPlan"))
        assertEquals(1, Regex("\n---\n").findAll(m).count())
        assertTrue(m.endsWith("second\n"))
        assertFalse(m.contains('\r'))
        assertTrue(m.contains("**On:** a\n\nfirst\n\n---\n\n**On:** b\n\nsecond\n"))
    }

    @Test
    fun tooLongIsTrueOnlyWhenTheBatchedMessageWouldPassTheLimit() {
        val editor = PlanCommentEditor("q", "x".repeat(100))
        assertFalse(planCommentTooLong(1, "t", emptyList(), editor))
        assertTrue(planCommentTooLong(1, "t", emptyList(), PlanCommentEditor("q", "x".repeat(MAX_MESSAGE_CHARS))))
        val existing = listOf(PlanCommentItem("1", "q", "y".repeat(MAX_MESSAGE_CHARS - 600)))
        assertTrue(planCommentTooLong(1, "t", existing, PlanCommentEditor("q", "x".repeat(600))))
        // editing the same item replaces it instead of adding to it
        assertFalse(planCommentTooLong(1, "t", existing, PlanCommentEditor("q", "z".repeat(100), editingId = "1")))
    }
}
