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
        LibMarkdown(content = content, typography = typography, modifier = modifier)
    }
}
