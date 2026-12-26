package co.entitysystems.dysonremote.a2ui

import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.PagerState
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowLeft
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.conversation.ImageLoad
import co.entitysystems.dysonremote.conversation.LocalChatImageLoader
import co.entitysystems.dysonremote.conversation.ZoomableImageContent
import co.entitysystems.dysonremote.conversation.rememberLoadedImage
import co.entitysystems.dysonremote.files.WorkImage
import co.entitysystems.dysonremote.protocol.A2uiMediaDto
import co.entitysystems.dysonremote.protocol.DysonJson
import kotlinx.coroutines.launch
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull
import kotlin.math.abs

/**
 * One ImageGallery slide. [raw] is the url or work-relative path ("" = an invalid item), [name] the alt text (alt, description,
 * title, then file name or host, as the desktop `DysonA2uiGalleryItem.Name`), [title] the single-line band text.
 */
internal class GalleryItem(val raw: String, val name: String, val title: String, val caption: String) {
    val isUrl get() = isHttpUrl(raw)

    /**
     * A remote image the phone may fetch once the user tapped "Load remote images": https (the app allows no cleartext) and a public
     * host (the AudioPlayer rule, [A2uiAudioUrl]). The chat loader follows no redirects, so the checked host is the one fetched.
     */
    val isLoadableUrl get() = raw.startsWith("https://", ignoreCase = true) && A2uiAudioUrl.playable(raw) != null
}

/** A string item (url or path) or an object with exactly one of `url` / `path`. [str] resolves bound text fields. */
internal fun galleryItem(e: JsonElement, str: (JsonElement?) -> String): GalleryItem {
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
        raw = if (u.isEmpty() == p.isEmpty()) "" else u.ifEmpty { p }
        alt = str(e["alt"]).trim(); cap = str(e["caption"]).trim(); ttl = str(e["title"]); desc = str(e["description"]).trim()
    }
    val title = ttl.replace(Regex("\\s+"), " ").trim()
    val fallback = if (isHttpUrl(raw)) a2uiHost(raw) else a2uiFileName(raw)
    return GalleryItem(raw, listOf(alt, desc, title).firstOrNull { it.isNotBlank() } ?: fallback, title, cap)
}

/** Next slide: clamped inline ([wrap] false), wrapped in the full-screen viewer. Port of `DysonA2uiImageGallery.Step`. */
internal fun galleryStep(index: Int, delta: Int, count: Int, wrap: Boolean): Int {
    if (count <= 0) return 0
    val next = index + delta
    return if (wrap) Math.floorMod(next, count) else next.coerceIn(0, count - 1)
}

/** Distinct hosts, in order, of the slides that may load after consent (desktop `RemoteHosts`). */
internal fun galleryRemoteHosts(items: List<GalleryItem>): List<String> =
    items.filter { it.isLoadableUrl }.map { a2uiHost(it.raw) }.filter { it.isNotEmpty() }.distinct()

private sealed interface Slide {
    /** Nothing to fetch (a url before consent or on a blocked host, an undecorated path): the placeholder tile. */
    class Note(val title: String, val sub: String) : Slide
    class Error(val text: String) : Slide
    class Picture(val load: ImageLoad) : Slide
}

@Composable
private fun rememberSlide(n: A2uiNode, item: GalleryItem, consented: Boolean): Slide {
    if (item.raw.isEmpty()) return Slide.Error(stringResource(R.string.a2ui_image_failed))
    if (item.isUrl) {
        if (!item.isLoadableUrl || !consented) return Slide.Note(item.name, a2uiHost(item.raw))
        val loader = LocalChatImageLoader.current
        return Slide.Picture(rememberLoadedImage(item.raw) { loader(item.raw) })
    }
    val key = item.raw
    ((n.props["@mediaError"] as? JsonObject)?.get(key) as? JsonPrimitive)?.contentOrNull?.let { return Slide.Error(it) }
    val media = ((n.props["@media"] as? JsonObject)?.get(key) as? JsonObject)
        ?.let { runCatching { DysonJson.decodeFromJsonElement(A2uiMediaDto.serializer(), it) }.getOrNull() }
        ?: return Slide.Note(item.name, "")
    // Keyed on path + etag: each push carries the same token again and must not re-run the load.
    return Slide.Picture(rememberLoadedImage(key to media.etag) { (n.ctx.media.loadImage(key, media) as? WorkImage.Loaded)?.bitmap })
}

@Composable
private fun remoteImagesLabel(count: Int, hosts: List<String>): String {
    val base = pluralStringResource(R.plurals.a2ui_gallery_load_remote, count, count)
    if (hosts.isEmpty()) return base
    val more = if (hosts.size > 1) pluralStringResource(R.plurals.a2ui_gallery_more_hosts, hosts.size - 1, hosts.size - 1) else ""
    return "$base (${hosts[0]}$more)"
}

/**
 * One slide at a time with a title band, the caption under it, and Previous / counter / Next under that (clamped, like the desktop);
 * swipe pages too. Remote https images load only after one "Load N remote images" tap per gallery. A tap on a loaded picture opens
 * the full-screen viewer on that slide.
 */
@Composable
internal fun ImageGalleryView(n: A2uiNode) {
    val items = n.elements(50).map { e -> galleryItem(e) { n.str(it) } }
    if (items.isEmpty()) {
        Text(stringResource(R.string.a2ui_no_images), style = MaterialTheme.typography.bodySmall)
        return
    }
    val maxH = LocalConfiguration.current.screenHeightDp * 0.6
    val height = minOf((n.number("height") ?: 320.0).coerceIn(120.0, 800.0), maxH).dp
    val pager = rememberPagerState { items.size }
    val scope = rememberCoroutineScope()
    // Consent covers the hosts named on the button: a new remote set (the surface updated) asks again.
    val remoteKey = items.filter { it.isLoadableUrl }.joinToString("\n") { it.raw }
    var consented by rememberSaveable(remoteKey) { mutableStateOf(false) }
    var viewer by rememberSaveable { mutableStateOf<Int?>(null) }
    val remote = items.count { it.isLoadableUrl }
    val page = pager.currentPage.coerceIn(0, items.lastIndex)
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        n.string("title").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.titleSmall) }
        if (remote > 0 && !consented) {
            OutlinedButton({ consented = true }, Modifier.testTag("a2ui:ImageGallery.loadRemote")) { Text(remoteImagesLabel(remote, galleryRemoteHosts(items))) }
        }
        HorizontalPager(
            pager,
            Modifier.fillMaxWidth().height(height).clip(MaterialTheme.shapes.medium).background(MaterialTheme.colorScheme.surfaceContainerHighest).testTag("a2ui:ImageGallery.pager"),
        ) { i -> InlineSlide(n, items[i], consented) { viewer = i } }
        items[page].caption.takeIf { it.isNotBlank() }?.let {
            Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.testTag("a2ui:ImageGallery.caption"))
        }
        if (items.size > 1) {
            GalleryNav(page, items.size, wrap = false, MaterialTheme.colorScheme.onSurface) { d -> scope.launch { pager.go(galleryStep(page, d, items.size, false)) } }
        }
    }
    viewer?.let { start ->
        GalleryViewer(n, items, start, consented) { last ->
            viewer = null
            scope.launch { pager.scrollToPage(last) }
        }
    }
}

/** Adjacent pages animate; a wrap from the last slide to the first (or a far jump) snaps. */
private suspend fun PagerState.go(target: Int) = if (abs(target - currentPage) == 1) animateScrollToPage(target) else scrollToPage(target)

@Composable
private fun InlineSlide(n: A2uiNode, item: GalleryItem, consented: Boolean, onOpen: () -> Unit) {
    Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
        when (val s = rememberSlide(n, item, consented)) {
            is Slide.Note -> A2uiImagePlaceholder(s.title, s.sub)
            is Slide.Error -> Text(s.text, Modifier.padding(12.dp), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error, textAlign = TextAlign.Center)
            is Slide.Picture -> when (val load = s.load) {
                ImageLoad.Loading -> CircularProgressIndicator(Modifier.size(24.dp), strokeWidth = 2.dp)
                ImageLoad.Failed -> Text(stringResource(R.string.a2ui_image_failed), style = MaterialTheme.typography.bodySmall)
                is ImageLoad.Done -> {
                    Image(
                        load.bitmap.asImageBitmap(), item.name,
                        Modifier.fillMaxSize().clickable(role = Role.Button, onClick = onOpen).testTag("a2ui:ImageGallery.image"),
                        contentScale = ContentScale.Fit,
                    )
                    if (item.title.isNotBlank()) TitleBand(item.title, Modifier.align(Alignment.BottomCenter))
                }
            }
        }
    }
}

@Composable
private fun TitleBand(title: String, modifier: Modifier) {
    Text(
        title,
        modifier.fillMaxWidth().background(Color.Black.copy(alpha = 0.55f)).padding(horizontal = 12.dp, vertical = 6.dp).testTag("a2ui:ImageGallery.band"),
        color = Color.White, style = MaterialTheme.typography.labelLarge, maxLines = 1, overflow = TextOverflow.Ellipsis,
    )
}

/** Previous, "n / N", Next. Inline the ends disable (clamped); the viewer wraps so they never do. */
@Composable
private fun GalleryNav(page: Int, count: Int, wrap: Boolean, color: Color, onStep: (Int) -> Unit) {
    val colors = IconButtonDefaults.iconButtonColors(contentColor = color)
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
        IconButton({ onStep(-1) }, Modifier.testTag("a2ui:ImageGallery.prev"), enabled = wrap || page > 0, colors = colors) {
            Icon(Icons.AutoMirrored.Filled.KeyboardArrowLeft, stringResource(R.string.a2ui_previous))
        }
        Text("${page + 1} / $count", Modifier.testTag("a2ui:ImageGallery.counter"), color = color, style = MaterialTheme.typography.labelLarge)
        IconButton({ onStep(1) }, Modifier.testTag("a2ui:ImageGallery.next"), enabled = wrap || page < count - 1, colors = colors) {
            Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, stringResource(R.string.a2ui_next))
        }
    }
}

/**
 * Full-screen viewer: swipe or Previous / Next (wrapping) between the slides, pinch or double-tap to zoom, title and caption at the
 * bottom. Back, Close or a tap at 1x closes it and reports the slide it ended on. ponytail: no thumbnail strip.
 */
@Composable
private fun GalleryViewer(n: A2uiNode, items: List<GalleryItem>, start: Int, consented: Boolean, onDismiss: (Int) -> Unit) {
    val pager = rememberPagerState(initialPage = start.coerceIn(0, items.lastIndex)) { items.size }
    val scope = rememberCoroutineScope()
    val close = { onDismiss(pager.currentPage) }
    val failed = stringResource(R.string.a2ui_image_failed)
    Dialog(close, DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        Box(Modifier.fillMaxSize().background(Color.Black).testTag("a2ui:ImageGallery.viewer")) {
            HorizontalPager(pager, Modifier.fillMaxSize()) { i ->
                val item = items[i]
                when (val s = rememberSlide(n, item, consented)) {
                    is Slide.Picture -> ZoomableImageContent(s.load, item.name, failed, onTap = close, imageTag = "a2ui:ImageGallery.zoom")
                    is Slide.Note -> Box(Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) { A2uiImagePlaceholder(s.title, s.sub) }
                    is Slide.Error -> Box(Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) { Text(s.text, color = Color.White, textAlign = TextAlign.Center) }
                }
            }
            IconButton(close, Modifier.align(Alignment.TopEnd).statusBarsPadding().padding(4.dp).testTag("a2ui:ImageGallery.close")) {
                Icon(Icons.Rounded.Close, stringResource(R.string.common_close), tint = Color.White)
            }
            val page = pager.currentPage.coerceIn(0, items.lastIndex)
            val cur = items[page]
            Column(
                Modifier.align(Alignment.BottomCenter).fillMaxWidth().background(Color.Black.copy(alpha = 0.6f)).navigationBarsPadding().padding(horizontal = 8.dp, vertical = 4.dp),
                verticalArrangement = Arrangement.spacedBy(2.dp),
            ) {
                if (cur.title.isNotBlank()) Text(cur.title, Modifier.padding(horizontal = 8.dp), color = Color.White, style = MaterialTheme.typography.titleSmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                if (cur.caption.isNotBlank()) Text(cur.caption, Modifier.padding(horizontal = 8.dp), color = Color.White.copy(alpha = 0.85f), style = MaterialTheme.typography.bodySmall, maxLines = 3, overflow = TextOverflow.Ellipsis)
                if (items.size > 1) GalleryNav(page, items.size, wrap = true, Color.White) { d -> scope.launch { pager.go(galleryStep(page, d, items.size, true)) } }
            }
        }
    }
}
