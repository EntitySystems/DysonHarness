package com.entitysystems.dyson.remote.ui.common

import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.platform.UriHandler
import com.mikepenz.markdown.m3.Markdown as LibMarkdown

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
        LibMarkdown(content = content, modifier = modifier)
    }
}
