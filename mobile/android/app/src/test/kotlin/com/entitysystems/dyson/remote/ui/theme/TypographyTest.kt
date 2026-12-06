package com.entitysystems.dyson.remote.ui.theme

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** Plan 446 item 6: Markdown headings are capped and step down; JVM only (the renderer needs Java 21). */
class TypographyTest {
    private val sizes = DysonMarkdownHeadings.map { it.fontSize.value }

    @Test
    fun sixHeadingLevels() = assertEquals(6, DysonMarkdownHeadings.size)

    @Test
    fun headingsAreCappedAtTwentySp() = assertTrue("sizes $sizes", sizes.all { it <= 20f })

    @Test
    fun headingsNeverGrowFromH1ToH6() = assertTrue("sizes $sizes", sizes.zipWithNext().all { (a, b) -> a >= b })

    @Test
    fun headingsAreNotSmallerThanBody() = assertTrue("sizes $sizes", sizes.all { it >= DysonMarkdownBody.fontSize.value })

    @Test
    fun bodyIsSixteenOverTwentyFour() {
        assertEquals(16f, DysonMarkdownBody.fontSize.value)
        assertEquals(24f, DysonMarkdownBody.lineHeight.value)
    }

    @Test
    fun m3HeadlinesAreCapped() {
        assertTrue(DysonTypography.headlineLarge.fontSize.value <= 28f)
    }
}
