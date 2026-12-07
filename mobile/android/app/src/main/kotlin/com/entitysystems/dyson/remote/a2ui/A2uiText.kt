@file:OptIn(ExperimentalLayoutApi::class, ExperimentalMaterial3Api::class)

package com.entitysystems.dyson.remote.a2ui

import android.graphics.Bitmap
import androidx.compose.animation.core.LinearEasing
import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.PlainTooltip
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TooltipBox
import androidx.compose.material3.TooltipDefaults
import androidx.compose.material3.rememberTooltipState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.LocalUriHandler
import androidx.compose.ui.platform.UriHandler
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextDecoration
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.conversation.ImageLoad
import com.entitysystems.dyson.remote.conversation.ZoomableImageContent
import com.entitysystems.dyson.remote.files.WorkImage
import com.entitysystems.dyson.remote.protocol.A2uiMediaDto
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.conversation.LocalMarkdownRenderer
import com.entitysystems.dyson.remote.ui.theme.DysonMono
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull

/**
 * Slice A2 text group. Mobile limits: Text h1 is capped to headlineSmall; Code/CodeBlock/Math show source (no highlighting, no TeX);
 * Markdown links are inert and images show their alt text; Link only routes `open_url:`/`open_*:` funcs through [A2uiNode.openFunc];
 * VideoEmbed is a link card (the thumbnail is never loaded); ImageGrid and remote ImageGallery items are placeholders (remote images are never loaded).
 */
internal val textRenderers: Map<String, A2uiRenderer> = mapOf(
    "Text" to { n ->
        val variant = n.literal("variant")
        val style = when (variant) {
            "h1" -> MaterialTheme.typography.headlineSmall
            "h2" -> MaterialTheme.typography.titleLarge
            "h3" -> MaterialTheme.typography.titleMedium
            "h4", "h5" -> MaterialTheme.typography.titleSmall
            "caption" -> MaterialTheme.typography.bodySmall
            else -> MaterialTheme.typography.bodyMedium
        }
        val mod = if (variant in setOf("h1", "h2", "h3", "h4")) Modifier.semantics { heading() } else Modifier
        Text(n.string("text"), mod, style = style)
    },
    "Title" to { n ->
        val style = when (n.literal("size")) {
            "xl", "2xl", "3xl" -> MaterialTheme.typography.titleLarge
            "xs", "sm" -> MaterialTheme.typography.titleSmall
            else -> MaterialTheme.typography.titleMedium
        }
        Text(n.string("text"), Modifier.semantics { heading() }, style = style)
    },
    "Heading" to { n ->
        val style = when (n.string("level")) {
            "1" -> MaterialTheme.typography.headlineSmall
            "3" -> MaterialTheme.typography.titleMedium
            "4" -> MaterialTheme.typography.titleSmall
            else -> MaterialTheme.typography.titleLarge
        }
        Column(Modifier.semantics(mergeDescendants = true) { heading() }, verticalArrangement = Arrangement.spacedBy(2.dp)) {
            n.string("eyebrow").takeIf { it.isNotEmpty() }?.let { Text(it, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.primary) }
            Text(n.string("text"), style = style)
            n.string("subtitle").takeIf { it.isNotEmpty() }?.let {
                Text(it, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
    },
    "Caption" to { n -> Text(n.string("text"), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) },
    "Label" to { n -> Text(n.string("text"), style = MaterialTheme.typography.labelLarge) },
    "Bold" to { n -> Text(n.string("text"), fontWeight = FontWeight.Bold) },
    "Italic" to { n -> Text(n.string("text"), fontStyle = FontStyle.Italic) },
    "Underline" to { n -> Text(n.string("text"), textDecoration = TextDecoration.Underline) },
    "Strikethrough" to { n -> Text(n.string("text"), textDecoration = TextDecoration.LineThrough) },
    "ShimmerText" to { n -> ShimmerText(n.string("text")) },
    "Badge" to { n -> BadgeView(n) },
    "Blockquote" to { n -> QuoteView(n) },
    "Quote" to { n -> QuoteView(n) },
    "Code" to { n -> CodeView(n) },
    "CodeBlock" to { n -> CodeView(n) },
    "Kbd" to { n ->
        Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
            n.string("label").takeIf { it.isNotEmpty() }?.let { Text(it, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp), verticalArrangement = Arrangement.spacedBy(4.dp), itemVerticalAlignment = Alignment.CenterVertically) {
                n.stringList("keys").take(8).forEachIndexed { i, key ->
                    if (i > 0) Text("+", style = MaterialTheme.typography.labelMedium)
                    Surface(shape = RoundedCornerShape(6.dp), border = BorderStroke(1.dp, MaterialTheme.colorScheme.outline), color = MaterialTheme.colorScheme.surfaceContainerHigh) {
                        Text(key, Modifier.padding(horizontal = 8.dp, vertical = 2.dp), style = MaterialTheme.typography.labelMedium.merge(DysonMono))
                    }
                }
            }
        }
    },
    "Markdown" to { n ->
        val source = n.string("text").ifEmpty { n.string("content") }
        // A2UI text is agent-authored: links never open (inert handler) and images show their alt text (nothing is fetched).
        CompositionLocalProvider(LocalUriHandler provides InertUriHandler) { LocalMarkdownRenderer.current(source.replace(MD_IMAGE, "$1"), Modifier.fillMaxWidth()) }
    },
    "Math" to { n ->
        val tex = n.string("tex").ifEmpty { n.string("text") }
        Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text("TeX", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(
                tex, Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()),
                style = MaterialTheme.typography.bodyMedium.merge(DysonMono), textAlign = if (n.bool("display")) TextAlign.Center else TextAlign.Start, softWrap = false,
            )
        }
    },
    "Link" to { n ->
        val href = n.string("href")
        val func = a2uiSafeFunc(href)
        TextButton(onClick = { func?.let(n::openFunc) }, enabled = func != null) { Text(n.string("text").ifEmpty { href }) }
    },
    "Tooltip" to { n ->
        val tip = n.string("tip").ifEmpty { n.string("text") }
        TooltipBox(
            positionProvider = TooltipDefaults.rememberTooltipPositionProvider(),
            tooltip = { PlainTooltip { Text(tip) } },
            state = rememberTooltipState(),
        ) { n.RenderChild(n.child()) }
    },
    "VideoEmbed" to { n -> VideoEmbedView(n) },
    "ImageGrid" to { n -> ImageGridView(n) },
    "ImageGallery" to { n -> ImageGalleryView(n) },
)

private val MD_IMAGE = Regex("""!\[([^\]]*)]\([^)]*\)""")

private object InertUriHandler : UriHandler {
    override fun openUri(uri: String) = Unit
}

private val FUNC_PREFIXES = listOf("open_url:", "open_plan:", "open_scratch:", "open_file:", "open_folder:")

internal fun isHttpUrl(url: String): Boolean = url.trim().let { it.startsWith("http://", true) || it.startsWith("https://", true) }

/** The func an agent href may fire: a reserved built-in func (open_url only for http/https), or a raw http(s) URL as `open_url:`. Else null. */
internal fun a2uiSafeFunc(href: String): String? {
    val h = href.trim()
    return when {
        h.startsWith("open_url:") -> h.takeIf { isHttpUrl(h.removePrefix("open_url:")) }
        FUNC_PREFIXES.any { h.startsWith(it) } -> h
        isHttpUrl(h) -> "open_url:$h"
        else -> null
    }
}

/** Lower-case host without a leading "www."; "" when [url] has none. */
internal fun a2uiHost(url: String): String =
    runCatching { java.net.URI(url.trim()).host }.getOrNull()?.lowercase()?.removePrefix("www.").orEmpty()

/** Tone enum -> theme roles. Shared with PulseIndicator. */
internal class A2uiTone(val solid: Color, val onSolid: Color, val soft: Color, val onSoft: Color)

@Composable
internal fun a2uiTone(name: String?): A2uiTone {
    val c = MaterialTheme.colorScheme
    return when (name) {
        "positive", "success" -> A2uiTone(c.tertiary, c.onTertiary, c.tertiaryContainer, c.onTertiaryContainer)
        "negative", "danger" -> A2uiTone(c.error, c.onError, c.errorContainer, c.onErrorContainer)
        "warning", "secondary" -> A2uiTone(c.secondary, c.onSecondary, c.secondaryContainer, c.onSecondaryContainer)
        "info", "accent", "discovery" -> A2uiTone(c.primary, c.onPrimary, c.primaryContainer, c.onPrimaryContainer)
        else -> A2uiTone(c.onSurfaceVariant, c.surface, c.surfaceVariant, c.onSurfaceVariant)
    }
}

@Composable
private fun ShimmerText(text: String) {
    val c = MaterialTheme.colorScheme
    val style = MaterialTheme.typography.bodyMedium
    if (!rememberA2uiAnimationsEnabled()) {
        Text(text, style = style, color = c.onSurfaceVariant)
        return
    }
    val shift by rememberInfiniteTransition(label = "shimmer").animateFloat(
        0f, 1f, infiniteRepeatable(tween(1600, easing = LinearEasing), RepeatMode.Restart), label = "shift",
    )
    val brush = Brush.linearGradient(
        listOf(c.onSurfaceVariant, c.onSurface, c.onSurfaceVariant),
        start = Offset(shift * 600f - 300f, 0f), end = Offset(shift * 600f, 0f),
    )
    Text(text, style = style.copy(brush = brush))
}

@Composable
private fun BadgeView(n: A2uiNode) {
    val tone = a2uiTone(n.literal("color"))
    val variant = n.literal("variant")
    val (bg, fg) = when (variant) {
        "solid" -> tone.solid to tone.onSolid
        "outline" -> Color.Transparent to tone.solid
        else -> tone.soft to tone.onSoft
    }
    val (style, pad) = when (n.literal("size")) {
        "sm" -> MaterialTheme.typography.labelSmall to 6.dp
        "lg" -> MaterialTheme.typography.labelLarge to 12.dp
        else -> MaterialTheme.typography.labelMedium to 8.dp
    }
    Surface(shape = RoundedCornerShape(50), color = bg, contentColor = fg, border = if (variant == "outline") BorderStroke(1.dp, tone.solid) else null) {
        Text(n.string("text").ifEmpty { n.string("label") }, Modifier.padding(horizontal = pad, vertical = 2.dp), style = style, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
private fun QuoteView(n: A2uiNode) {
    val by = listOf("author", "source", "attribution", "cite").map { n.string(it) }.filter { it.isNotBlank() }.joinToString(" · ")
    Row(Modifier.fillMaxWidth().height(IntrinsicSize.Min)) {
        Box(Modifier.width(3.dp).fillMaxHeight().background(MaterialTheme.colorScheme.outline))
        Column(Modifier.padding(start = 12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(n.string("text"), style = MaterialTheme.typography.bodyMedium.copy(fontStyle = FontStyle.Italic))
            if (by.isNotEmpty()) Text(by, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

/** Code / CodeBlock: monospace source, horizontal scroll, selectable. ponytail: no syntax highlighting. */
@Composable
private fun CodeView(n: A2uiNode) {
    val code = n.string("code").ifEmpty { n.string("text") }
    val header = listOf(n.string("title"), n.string("language")).filter { it.isNotBlank() }.joinToString(" · ")
    Column(Modifier.fillMaxWidth().background(MaterialTheme.colorScheme.surfaceContainerHighest, RoundedCornerShape(8.dp)).padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
        if (header.isNotEmpty()) Text(header, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        SelectionContainer {
            Text(code, Modifier.horizontalScroll(rememberScrollState()), style = MaterialTheme.typography.bodySmall.merge(DysonMono), softWrap = false)
        }
    }
}

/** Link card: title, host, Open. The thumbnail is never loaded; only an http(s) url gets a button. */
@Composable
private fun VideoEmbedView(n: A2uiNode) {
    val url = n.string("url").trim()
    val host = a2uiHost(url)
    val title = n.string("title").ifEmpty { n.string("caption") }.ifEmpty { host }
    OutlinedCard(Modifier.fillMaxWidth()) {
        Row(Modifier.padding(12.dp), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f)) {
                Text(title, style = MaterialTheme.typography.titleSmall, maxLines = 2, overflow = TextOverflow.Ellipsis)
                if (host.isNotEmpty() && host != title) Text(host, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            if (isHttpUrl(url)) Button(onClick = { n.openFunc("open_url:$url") }) { Text(stringResource(R.string.a2ui_open)) }
        }
    }
}

/** A tile for an image that is not shown: its title, the "image not loaded" note, then the caption when it differs. Shared with CarouselMediaItem. */
@Composable
internal fun A2uiImagePlaceholder(title: String, caption: String) {
    Column(
        Modifier.fillMaxWidth().background(MaterialTheme.colorScheme.surfaceContainerHighest, RoundedCornerShape(8.dp)).padding(12.dp),
        verticalArrangement = Arrangement.spacedBy(2.dp), horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        if (title.isNotBlank()) Text(title, style = MaterialTheme.typography.labelLarge, textAlign = TextAlign.Center)
        Text(stringResource(R.string.a2ui_image_not_loaded), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (caption.isNotBlank() && caption != title) Text(caption, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
    }
}

/** `images`, else `items`: a literal or bound array (capped). */
private fun A2uiNode.elements(max: Int): List<JsonElement> =
    listOf("images", "items").firstNotNullOfOrNull { k -> (props[k] as? JsonArray) ?: (valueOf(props[k]) as? JsonArray) }?.take(max) ?: emptyList()

@Composable
private fun ImageGridView(n: A2uiNode) {
    val items = n.elements(50).filterIsInstance<JsonObject>()
    if (items.isEmpty()) return
    val cols = (n.literalInt("columns") ?: 3).coerceIn(1, 6)
    val gap = 8.dp
    BoxWithConstraints(Modifier.fillMaxWidth()) {
        val w = (maxWidth - gap * (cols - 1)) / cols - 0.5.dp
        FlowRow(Modifier.fillMaxWidth(), Arrangement.spacedBy(gap), Arrangement.spacedBy(gap), maxItemsInEachRow = cols) {
            items.forEach { o ->
                val title = listOf("title", "alt", "description", "caption").map { n.str(o[it]) }.firstOrNull { it.isNotBlank() } ?: ""
                Box(Modifier.width(w)) { A2uiImagePlaceholder(title, n.str(o["caption"])) }
            }
        }
    }
}

private class GalleryItem(val raw: String, val name: String, val caption: String) {
    val isUrl get() = isHttpUrl(raw)
}

private fun A2uiNode.galleryItem(e: JsonElement): GalleryItem {
    var raw = ""
    var alt = ""
    var cap = ""
    var ttl = ""
    var desc = ""
    if (e is JsonPrimitive && e.isString) {
        raw = e.content.trim()
    } else if (e is JsonObject) {
        val u = str(e["url"]).trim()
        val p = str(e["path"]).trim()
        raw = if (u.isEmpty() == p.isEmpty()) "" else u.ifEmpty { p } // exactly one of url/path
        alt = str(e["alt"]); cap = str(e["caption"]); ttl = str(e["title"]); desc = str(e["description"])
    }
    val fallback = if (isHttpUrl(raw)) a2uiHost(raw) else raw.substringAfterLast('/')
    return GalleryItem(raw, listOf(alt, desc, ttl).firstOrNull { it.isNotBlank() } ?: fallback, cap.ifBlank { ttl.takeIf { alt.isNotBlank() } ?: "" })
}

/** Pager of the server-decorated images (`@media` keyed by path). Remote url items are never loaded. Tap opens a zoomable full-screen view. */
@Composable
private fun ImageGalleryView(n: A2uiNode) {
    val items = n.elements(50).map { n.galleryItem(it) }
    if (items.isEmpty()) {
        Text(stringResource(R.string.a2ui_no_images), style = MaterialTheme.typography.bodySmall)
        return
    }
    val maxH = LocalConfiguration.current.screenHeightDp * 0.6
    val height = minOf((n.number("height") ?: 320.0).coerceIn(120.0, 800.0), maxH).dp
    val pager = rememberPagerState { items.size }
    var zoom by remember { mutableStateOf<Pair<Bitmap, String>?>(null) }
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        n.string("title").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.titleSmall) }
        HorizontalPager(pager, Modifier.fillMaxWidth().height(height)) { i ->
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) { GalleryPage(n, items[i]) { zoom = it to items[i].name } }
        }
        val cur = items[pager.currentPage.coerceIn(0, items.lastIndex)]
        if (cur.caption.isNotBlank()) Text(cur.caption, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        if (items.size > 1) Text("${pager.currentPage + 1} / ${items.size}", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
    zoom?.let { (bitmap, name) ->
        Dialog({ zoom = null }, DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
            Box(Modifier.fillMaxSize().background(Color.Black)) {
                ZoomableImageContent(ImageLoad.Done(bitmap), name, stringResource(R.string.a2ui_image_failed), { zoom = null })
                IconButton({ zoom = null }, Modifier.align(Alignment.TopEnd).statusBarsPadding().padding(4.dp)) {
                    Icon(Icons.Rounded.Close, stringResource(R.string.common_close), tint = Color.White)
                }
            }
        }
    }
}

@Composable
private fun GalleryPage(n: A2uiNode, item: GalleryItem, onZoom: (Bitmap) -> Unit) {
    if (item.raw.isEmpty()) {
        Text(stringResource(R.string.a2ui_image_failed), style = MaterialTheme.typography.bodySmall)
        return
    }
    if (item.isUrl) {
        A2uiImagePlaceholder(item.name, a2uiHost(item.raw))
        return
    }
    val key = item.raw
    val error = ((n.props["@mediaError"] as? JsonObject)?.get(key) as? JsonPrimitive)?.contentOrNull
    val media = ((n.props["@media"] as? JsonObject)?.get(key) as? JsonObject)
        ?.let { runCatching { DysonJson.decodeFromJsonElement(A2uiMediaDto.serializer(), it) }.getOrNull() }
    if (error != null) {
        Text(error, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
        return
    }
    if (media == null) {
        A2uiImagePlaceholder(item.name, "")
        return
    }
    val image by produceState<WorkImage?>(null, key, media) { value = n.ctx.media.loadImage(key, media) }
    when (val img = image) {
        null -> Text(stringResource(R.string.a2ui_loading), style = MaterialTheme.typography.bodySmall)
        is WorkImage.Loaded -> Image(
            img.bitmap.asImageBitmap(), item.name, Modifier.fillMaxSize().clickable(role = Role.Button) { onZoom(img.bitmap) }, contentScale = ContentScale.Fit,
        )
        else -> Text(stringResource(R.string.a2ui_image_failed), style = MaterialTheme.typography.bodySmall)
    }
}
