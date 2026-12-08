package com.entitysystems.dyson.remote.ui.common

import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.platform.UriHandler
import com.entitysystems.dyson.remote.ui.theme.DysonMarkdownBody
import com.entitysystems.dyson.remote.ui.theme.DysonMarkdownHeadings
import com.mikepenz.markdown.m3.Markdown as LibMarkdown
import com.mikepenz.markdown.m3.markdownTypography

/** Only absolute http/https links may be opened; everything else (intent:, file:, javascript:, ...) is ignored. */
internal fun isOpenableLink(uri: String): Boolean {
    val scheme = uri.trim().substringBefore(':', missingDelimiterValue = "").lowercase()
    return scheme == "http" || scheme == "https"
}

private val INLINE_CODE = Regex("(?<!`)`([^`\\n]+)`(?!`)")
private val BREAK_AFTER = Regex("([_/,])")
private val FENCE = Regex("^ {0,3}(`{3,}|~{3,})")

/**
 * Inline code spans (`a_long_file_name.mp4`) have no break opportunity, so the renderer clips them at the right edge. Adds a zero-width space
 * after `_`, `/` and `,` inside each span (outside fenced blocks, which scroll and stay verbatim) so the span wraps there.
 * A fence closes only with the same character and at least the opening length (CommonMark).
 * ponytail: a copied span carries the invisible spaces, and indented (4-space) code blocks, blockquoted fences and escaped backticks
 * are not recognised; the upgrade is a custom code-span renderer.
 */
internal fun softWrapInlineCode(md: String): String {
    if ('`' !in md) return md
    var open: String? = null // the opening fence run while inside a fenced block
    return md.lineSequence().joinToString("\n") { line ->
        val fence = FENCE.find(line)?.groupValues?.get(1)
        when {
            open == null && fence != null -> { open = fence; line }
            open != null -> { if (fence != null && fence[0] == open!![0] && fence.length >= open!!.length && line.trim() == fence) open = null; line }
            else -> INLINE_CODE.replace(line) { m -> "`" + BREAK_AFTER.replace(m.groupValues[1], "$1\u200B") + "`" }
        }
    }
}

/**
 * Markdown renderer wrapper (plan Q4). The library stays behind this file so it can be swapped for an in-house renderer.
 * Server text is rendered as markdown only, never as HTML.
 */
@Composable
fun Markdown(content: String, modifier: Modifier = Modifier) {
    val delegate = LocalUriHandler.current
    val handler = remember(delegate) {
        object : UriHandler {
            override fun openUri(uri: String) {
                if (isOpenableLink(uri)) delegate.openUri(uri.trim())
            }
        }
    }
    CompositionLocalProvider(LocalUriHandler provides handler) {
        // The library's defaults map h1 to displayLarge (57 sp); use the capped ladder from Type.kt.
        val h = DysonMarkdownHeadings
        val typography = markdownTypography(
            h1 = h[0], h2 = h[1], h3 = h[2], h4 = h[3], h5 = h[4], h6 = h[5],
            text = DysonMarkdownBody,
            paragraph = DysonMarkdownBody,
        )
        val wrapped = remember(content) { softWrapInlineCode(content) }
        LibMarkdown(content = wrapped, typography = typography, modifier = modifier)
    }
}
