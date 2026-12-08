package com.entitysystems.dyson.remote.ui.common

import org.junit.Assert.assertEquals
import org.junit.Test

class MarkdownWrapTest {
    @Test
    fun inlineCodeGetsBreakOpportunitiesAfterUnderscoreSlashAndComma() {
        assertEquals(
            "- `Trailer_\u200B720p60_\u200B16x9.mp4` and `a/\u200Bb,\u200Bc`",
            softWrapInlineCode("- `Trailer_720p60_16x9.mp4` and `a/b,c`"),
        )
    }

    @Test
    fun fencedBlocksAndPlainTextAreUntouched() {
        val md = "plain_text_here\n```\nkeep_this_verbatim\n```\nafter_fence"
        assertEquals(md, softWrapInlineCode(md))
    }

    @Test
    fun aShorterOrOtherFenceInsideAFenceDoesNotCloseIt() {
        val md = "````\n```\n`in_code`\n```\n````\n`a_b`"
        assertEquals("````\n```\n`in_code`\n```\n````\n`a_\u200Bb`", softWrapInlineCode(md))
        val tilde = "~~~\n```\n`x_y`\n~~~"
        assertEquals(tilde, softWrapInlineCode(tilde))
    }
}
