@file:OptIn(ExperimentalLayoutApi::class)

package co.entitysystems.dysonremote.a2ui

import android.media.AudioAttributes
import android.media.MediaPlayer
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.conversation.ImageLoad
import co.entitysystems.dysonremote.conversation.ZoomableImageContent
import co.entitysystems.dysonremote.conversation.rememberLoadedImage
import co.entitysystems.dysonremote.files.WorkImage
import co.entitysystems.dysonremote.protocol.a2uiMedia
import co.entitysystems.dysonremote.protocol.a2uiMediaError
import java.net.URI
import java.util.Locale
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlin.math.roundToInt

/**
 * Slice A5 (media): Image, Icon, Favicon, Video, AudioPlayer, LinkCard, Citation, EntityCard.
 * Remote http(s) images are never loaded; only `@media`-decorated work-directory paths (through [A2uiMediaHooks]). Every link
 * goes out through [A2uiNode.openFunc], never an Intent or URL built here. The one remote load is an AudioPlayer public URL,
 * after an explicit Play tap ([A2uiAudioUrl]).
 */
internal val mediaRenderers: Map<String, A2uiRenderer> = mapOf(
    "Image" to { n -> ImageView(n) },
    "Icon" to { n -> IconView(n) },
    "Favicon" to { n -> FaviconView(n) },
    "Video" to { n -> LinkMediaCard(n, video = true) },
    "AudioPlayer" to { n -> AudioView(n) },
    "LinkCard" to { n -> LinkCardView(n) },
    "Citation" to { n -> CitationView(n) },
    "EntityCard" to { n -> EntityCardView(n) },
)

// ---- shared helpers (also used by A2uiDyson.kt) ------------------------------------------------------------------------

private val builtinFuncs = listOf("open_url:", "open_plan:", "open_scratch:", "open_file:", "open_folder:")

/** A link prop as a func key for [A2uiNode.openFunc]: a built-in func passes, an http(s) URL becomes `open_url:`, anything else is "" (no button). */
internal fun a2uiMediaFunc(raw: String): String {
    val s = raw.trim()
    return when {
        builtinFuncs.any { s.startsWith(it) } -> s
        s.startsWith("http://", true) || s.startsWith("https://", true) -> "open_url:$s"
        else -> ""
    }
}

/** Host of an http(s) [url] (`open_url:` prefix allowed), else the lower-cased [domain], else null. */
internal fun a2uiMediaHost(url: String, domain: String = ""): String? {
    val u = url.trim().removePrefix("open_url:")
    val host = if (u.startsWith("http://", true) || u.startsWith("https://", true)) runCatching { URI(u).host }.getOrNull() else null
    return (host ?: domain.trim().takeIf { it.isNotEmpty() })?.lowercase()?.takeIf { it.isNotEmpty() }
}

/** First letter or digit, upper-cased; "?" when there is none. */
internal fun a2uiMediaInitial(text: String?): String =
    text?.firstOrNull { it.isLetterOrDigit() }?.uppercaseChar()?.toString() ?: "?"

/** "1.5 MB" style size, locale independent. */
internal fun a2uiMediaSize(bytes: Long): String {
    if (bytes < 1024) return "$bytes B"
    val units = listOf("KB", "MB", "GB", "TB")
    var v = bytes / 1024.0
    var i = 0
    while (v >= 1024 && i < units.lastIndex) { v /= 1024; i++ }
    return String.format(Locale.ROOT, "%.1f %s", v, units[i])
}

internal fun firstNotBlank(vararg s: String?): String = s.firstOrNull { !it.isNullOrBlank() }.orEmpty()

internal fun a2uiFileName(path: String): String = path.substringAfterLast('/').substringAfterLast('\\')

/** A bordered card with only [text], for a media path the phone cannot show. */
@Composable
internal fun A2uiMediaNoteCard(text: String, modifier: Modifier = Modifier) {
    OutlinedCard(modifier.fillMaxWidth()) {
        Text(text, Modifier.padding(12.dp), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

/**
 * Port of the desktop `DysonA2uiAudio.PlayableUrl`: only a public http(s) host may be played from a URL. Returns the URL or null
 * (the component then shows the link card). IPv6 literals and numeric-ish hosts (127.1, 0x7f...) are never accepted.
 * ponytail: no DNS check; a public name that resolves to a LAN address passes (the desktop has the same ceiling).
 */
internal object A2uiAudioUrl {
    private val blockedSuffixes = listOf(".localhost", ".local", ".internal", ".lan", ".home.arpa")

    fun playable(raw: String): String? {
        val s = raw.trim().removePrefix("open_url:")
        val uri = runCatching { URI(s) }.getOrNull() ?: return null
        if (uri.scheme?.lowercase() !in setOf("http", "https") || uri.rawUserInfo != null) return null
        val host = uri.host?.trimEnd('.')?.lowercase() ?: return null
        if (host.isEmpty() || host.any { it.code > 127 } || host.startsWith("[") || !host.contains('.')) return null
        if (host == "localhost" || blockedSuffixes.any { host.endsWith(it) }) return null
        val last = host.substringAfterLast('.')
        if (last.all { it.isDigit() } || last.startsWith("0x")) { // an IP literal: strict dotted quad, public only
            // A leading zero may be read as octal (0177 = 127) by some resolvers: rejected.
            val p = host.split('.').map { o -> o.takeUnless { it.length > 1 && it.startsWith('0') }?.toIntOrNull() ?: return null }
            if (p.size != 4 || p.any { it !in 0..255 } || !publicV4(p)) return null
        }
        return s
    }

    private fun publicV4(p: List<Int>): Boolean {
        val (a, b) = p[0] to p[1]
        return !(a == 0 || a == 10 || a == 127 || a >= 224 || (a == 169 && b == 254) || (a == 172 && b in 16..31) ||
            (a == 192 && b == 168) || (a == 100 && b in 64..127) || (a == 198 && b in 18..19))
    }
}

// ---- Image -------------------------------------------------------------------------------------------------------------

private fun imageHeight(n: A2uiNode): Int =
    n.number("height")?.roundToInt()?.coerceIn(120, 800) ?: when (n.string("variant")) {
        "icon" -> 32; "avatar" -> 48; "small" -> 120; "header" -> 200; "large" -> 400; else -> 240
    }

@Composable
private fun ImageView(n: A2uiNode) {
    val path = n.string("path")
    val alt = firstNotBlank(n.string("alt"), n.string("description"), n.string("fallback"), n.string("title"), a2uiFileName(path), stringResource(R.string.a2ui_image))
    val h = imageHeight(n).dp
    val media = n.props.a2uiMedia()
    if (n.has("path") && media != null) {
        MediaImage(n, path, media, alt, h)
        return
    }
    // A url image is never fetched: a placeholder with the text the model gave (desktop `Placeholder`).
    val caption = n.string("caption")
    val text = n.props.a2uiMediaError() ?: firstNotBlank(n.string("description"), n.string("fallback"), n.string("alt"), caption).ifBlank { stringResource(R.string.a2ui_image_not_loaded) }
    Surface(Modifier.fillMaxWidth().height(h), shape = MaterialTheme.shapes.medium, color = MaterialTheme.colorScheme.surfaceContainerHighest) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.Center, horizontalAlignment = Alignment.CenterHorizontally) {
            Text(text, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 4, overflow = TextOverflow.Ellipsis)
            if (caption.isNotBlank() && caption != text) Text(caption, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@Composable
private fun MediaImage(n: A2uiNode, path: String, media: co.entitysystems.dysonremote.protocol.A2uiMediaDto, alt: String, h: Dp) {
    // Keyed on path + etag, not the whole DTO: each push carries the same token again, and must not re-run the load.
    val load = rememberLoadedImage(path to media.etag) { (n.ctx.media.loadImage(path, media) as? WorkImage.Loaded)?.bitmap }
    var zoom by remember { mutableStateOf(false) }
    val failed = stringResource(R.string.a2ui_image_failed)
    Box(
        Modifier
            .fillMaxWidth()
            .height(h)
            .clip(MaterialTheme.shapes.medium)
            .background(MaterialTheme.colorScheme.surfaceContainerHighest)
            .then(if (load is ImageLoad.Done) Modifier.clickable(role = Role.Button) { zoom = true } else Modifier),
        contentAlignment = Alignment.Center,
    ) {
        when (load) {
            ImageLoad.Loading -> CircularProgressIndicator(Modifier.size(24.dp), strokeWidth = 2.dp)
            ImageLoad.Failed -> Text(failed, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
            is ImageLoad.Done -> Image(load.bitmap.asImageBitmap(), alt, Modifier.fillMaxSize().testTag("a2ui:Image.bitmap"), contentScale = ContentScale.Fit)
        }
    }
    if (zoom) {
        Dialog(onDismissRequest = { zoom = false }, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
            Box(Modifier.fillMaxSize().background(Color.Black)) {
                ZoomableImageContent(load, alt, failed, onTap = { zoom = false }, imageTag = "a2ui:Image.zoom")
                IconButton({ zoom = false }, Modifier.align(Alignment.TopEnd).statusBarsPadding().padding(4.dp)) {
                    Icon(Icons.Rounded.Close, stringResource(R.string.common_close), tint = Color.White)
                }
            }
        }
    }
}

// ---- Icon, Favicon -----------------------------------------------------------------------------------------------------

@Composable
private fun IconView(n: A2uiNode) {
    val name = n.string("name")
    val label = n.string("label")
    if (A2uiIcons.has(name)) {
        Icon(A2uiIcons.get(name), label.ifBlank { null }, Modifier.size(24.dp))
    } else if (label.isNotBlank()) {
        Text(label, style = MaterialTheme.typography.bodyMedium)
    }
}

@Composable
private fun InitialCircle(text: String?, size: Dp = 24.dp, description: String? = null) {
    Box(
        Modifier
            .size(size)
            .clip(CircleShape)
            .background(MaterialTheme.colorScheme.primaryContainer)
            .then(if (description != null) Modifier.semantics { contentDescription = description } else Modifier),
        contentAlignment = Alignment.Center,
    ) {
        Text(a2uiMediaInitial(text), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onPrimaryContainer, fontWeight = FontWeight.SemiBold)
    }
}

@Composable
private fun FaviconView(n: A2uiNode) {
    val host = a2uiMediaHost(n.string("url"), n.string("domain"))
    InitialCircle(host, description = host)
}

// ---- Video, LinkCard ---------------------------------------------------------------------------------------------------

/** Video, and the AudioPlayer fallback: kind label, title, host, Open button. The URL itself is never loaded. */
@Composable
private fun LinkMediaCard(n: A2uiNode, video: Boolean) {
    val url = n.string("url")
    val host = a2uiMediaHost(url)
    val func = a2uiMediaFunc(url)
    OutlinedCard(Modifier.fillMaxWidth()) {
        Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Column(Modifier.weight(1f)) {
                Text(stringResource(if (video) R.string.a2ui_video else R.string.a2ui_audio), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary)
                Text(firstNotBlank(n.string("title"), n.string("caption"), host), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                if (host != null) Text(host, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            OpenButton(n, func)
        }
    }
}

@Composable
private fun OpenButton(n: A2uiNode, func: String, label: String = stringResource(R.string.a2ui_open)) {
    OutlinedButton({ n.openFunc(func) }, enabled = func.isNotEmpty()) { Text(label) }
}

@Composable
private fun LinkCardView(n: A2uiNode) {
    val url = n.string("url")
    val host = a2uiMediaHost(url)
    val site = n.string("siteName")
    OutlinedCard(Modifier.fillMaxWidth()) {
        Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            InitialCircle(host ?: site, 32.dp)
            Column(Modifier.weight(1f)) {
                Text(n.string("title"), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                n.string("description").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall, maxLines = 3, overflow = TextOverflow.Ellipsis) }
                Text(firstNotBlank(site, host), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            OpenButton(n, a2uiMediaFunc(url))
        }
    }
}

// ---- Citation ----------------------------------------------------------------------------------------------------------

@Composable
private fun CitationView(n: A2uiNode) {
    var open by remember { mutableStateOf(false) }
    val label = firstNotBlank(n.string("label"), n.number("index")?.let { "[${it.toLong()}]" }, "[•]")
    Column {
        TextButton({ open = !open }, Modifier.testTag("a2ui:Citation.marker").semantics { stateDescription = if (open) "expanded" else "collapsed" }) { Text(label) }
        if (open) {
            Surface(shape = MaterialTheme.shapes.medium, color = MaterialTheme.colorScheme.surfaceContainerHighest, modifier = Modifier.testTag("a2ui:Citation.panel")) {
                Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                    n.string("title").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium) }
                    n.string("snippet").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall) }
                    n.string("source").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                    a2uiMediaFunc(n.string("url")).takeIf { it.isNotEmpty() }?.let { OpenButton(n, it) }
                }
            }
        }
    }
}

// ---- EntityCard --------------------------------------------------------------------------------------------------------

@Composable
private fun EntityCardView(n: A2uiNode) {
    val title = n.string("title")
    val rating = n.number("rating")?.let { (it.coerceIn(0.0, 5.0) * 2).roundToInt() / 2.0 }
    OutlinedCard(Modifier.fillMaxWidth()) {
        Row(Modifier.padding(12.dp), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Box(Modifier.size(56.dp).clip(MaterialTheme.shapes.medium).background(MaterialTheme.colorScheme.surfaceContainerHighest), contentAlignment = Alignment.Center) {
                Text(a2uiMediaInitial(title), style = MaterialTheme.typography.titleMedium)
            }
            Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                Text(title, style = MaterialTheme.typography.titleSmall)
                n.string("subtitle").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                n.string("badge").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary) }
                if (rating != null) Stars(rating)
                n.string("description").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall) }
                n.string("meta").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                val actions = (n.props["actions"] as? JsonArray)?.filterIsInstance<JsonObject>()?.take(3).orEmpty()
                val href = a2uiMediaFunc(n.string("href"))
                if (href.isNotEmpty() || actions.isNotEmpty()) {
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        if (href.isNotEmpty()) OpenButton(n, href)
                        for (a in actions) OpenButton(n, a2uiMediaFunc(n.str(a["href"])), n.str(a["label"]))
                    }
                }
            }
        }
    }
}

@Composable
private fun Stars(stars: Double) {
    val description = stringResource(R.string.a2ui_rating, String.format(Locale.ROOT, "%.1f", stars).removeSuffix(".0"))
    Row(Modifier.semantics { contentDescription = description }) {
        for (i in 1..5) {
            val on = stars >= i - 0.5
            Icon(
                A2uiIcons.get(if (stars >= i || !on) "star" else "star-half"),
                null,
                Modifier.size(16.dp),
                tint = if (on) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.outlineVariant,
            )
        }
    }
}

private val AUDIO_PLAYER_HEIGHT = 160.dp

// ---- AudioPlayer -------------------------------------------------------------------------------------------------------

@Composable
private fun AudioView(n: A2uiNode) {
    if (n.has("path")) {
        val path = n.string("path")
        val media = n.props.a2uiMedia()
        val error = n.props.a2uiMediaError()
        OutlinedCard(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(firstNotBlank(n.string("title"), a2uiFileName(path), stringResource(R.string.a2ui_audio)), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                when {
                    media != null -> n.ctx.media.Player(path, media, Modifier.fillMaxWidth().height(AUDIO_PLAYER_HEIGHT)) // the player fills its modifier
                    else -> Text(error ?: stringResource(R.string.media_error), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                n.string("caption").takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            }
        }
        return
    }
    val url = A2uiAudioUrl.playable(n.string("url"))
    if (url == null) LinkMediaCard(n, video = false) else UrlAudio(n, url)
}

/** A public audio URL: nothing loads until the user taps Play (the one remote load; plain [MediaPlayer], no WebView). */
@Composable
private fun UrlAudio(n: A2uiNode, url: String) {
    val host = a2uiMediaHost(url).orEmpty()
    val holder = remember { arrayOfNulls<MediaPlayer>(1) }
    var playing by remember { mutableStateOf(false) }
    var failed by remember { mutableStateOf(false) }
    DisposableEffect(Unit) { onDispose { holder[0]?.release(); holder[0] = null } }
    fun stop() { holder[0]?.release(); holder[0] = null; playing = false }
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text("${firstNotBlank(n.string("title"), host, stringResource(R.string.a2ui_audio))} · $host", style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                Button2(
                    if (playing) stringResource(R.string.media_pause) else stringResource(R.string.a2ui_play_from_host, host),
                    Modifier.testTag("a2ui:AudioPlayer.play"),
                ) {
                    if (playing) {
                        stop()
                    } else {
                        failed = false
                        runCatching {
                            holder[0] = MediaPlayer().apply {
                                setAudioAttributes(AudioAttributes.Builder().setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).setUsage(AudioAttributes.USAGE_MEDIA).build())
                                setDataSource(url)
                                setOnPreparedListener { it.start() }
                                setOnCompletionListener { stop() }
                                setOnErrorListener { _, _, _ -> stop(); failed = true; true }
                                prepareAsync()
                            }
                            playing = true
                        }.onFailure { stop(); failed = true }
                    }
                }
                OpenButton(n, "open_url:$url")
            }
            if (failed) Text(stringResource(R.string.media_error), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
        }
    }
}

@Composable
private fun Button2(text: String, modifier: Modifier, onClick: () -> Unit) {
    androidx.compose.material3.Button(onClick, modifier) { Text(text) }
}
