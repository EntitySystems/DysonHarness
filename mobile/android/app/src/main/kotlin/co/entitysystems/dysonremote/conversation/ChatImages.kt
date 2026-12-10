package co.entitysystems.dysonremote.conversation

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.util.LruCache
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.calculatePan
import androidx.compose.foundation.gestures.calculateZoom
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.input.pointer.positionChanged
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.layout.onSizeChanged
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.protocol.TurnImageDto
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import java.util.concurrent.TimeUnit

/**
 * Loads one presigned image URL into a bitmap (null = failed). A seam like [LocalMarkdownRenderer]: tests swap in a fake, production
 * uses [ChatImageLoader].
 */
internal val LocalChatImageLoader = staticCompositionLocalOf<suspend (String) -> Bitmap?> { { ChatImageLoader.load(it) } }

/**
 * Minimal loader for the chat's presigned storage URLs (no image library is installed, so OkHttp + BitmapFactory + a small LRU).
 * https only; these URLs are public presigned links, so no auth header and no host pinning. No redirects are followed: the A2UI gallery
 * checks the host of the URL it passes (a redirect to a LAN address would bypass that). ponytail: the blocking call is not
 * cancelled when the tile leaves composition (bounded by the call timeout), concurrent loads of one URL are not merged, a failed tile is not
 * retried, EXIF rotation is ignored, and nothing is cached on disk.
 */
internal object ChatImageLoader {
    private const val MAX_BYTES = 25L * 1024 * 1024
    private const val MAX_EDGE = 1280
    private val client by lazy {
        OkHttpClient.Builder().connectTimeout(10, TimeUnit.SECONDS).readTimeout(30, TimeUnit.SECONDS).callTimeout(60, TimeUnit.SECONDS)
            .followRedirects(false).followSslRedirects(false).build()
    }
    private val cache = object : LruCache<String, Bitmap>((Runtime.getRuntime().maxMemory() / 8).toInt()) {
        override fun sizeOf(key: String, value: Bitmap) = value.byteCount
    }

    suspend fun load(url: String): Bitmap? {
        cache.get(url)?.let { return it }
        if (!url.startsWith("https://", ignoreCase = true)) return null
        val bitmap = withContext(Dispatchers.IO) {
            runCatching {
                client.newCall(Request.Builder().url(url).build()).execute().use { r ->
                    // contentLength() is -1 for chunked bodies, so the cap is enforced on the bytes actually read.
                    val source = r.body.source()
                    source.request(MAX_BYTES + 1)
                    if (!r.isSuccessful || source.buffer.size > MAX_BYTES) null else decode(source.buffer.readByteArray())
                }
            }.getOrNull()
        }
        if (bitmap != null) cache.put(url, bitmap)
        return bitmap
    }

    /** Decodes with a power-of-two sample size so neither edge passes [MAX_EDGE]. */
    internal fun decode(bytes: ByteArray): Bitmap? {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, bounds)
        var sample = 1
        while (maxOf(bounds.outWidth, bounds.outHeight) / sample > MAX_EDGE) sample *= 2
        return BitmapFactory.decodeByteArray(bytes, 0, bytes.size, BitmapFactory.Options().apply { inSampleSize = sample })
    }
}

internal sealed interface ImageLoad {
    data object Loading : ImageLoad
    data object Failed : ImageLoad
    class Done(val bitmap: Bitmap) : ImageLoad
}

@Composable
private fun rememberImage(url: String?): ImageLoad {
    val loader = LocalChatImageLoader.current
    var state by remember(url) { mutableStateOf<ImageLoad>(if (url == null) ImageLoad.Failed else ImageLoad.Loading) }
    LaunchedEffect(url) {
        if (url != null) state = loader(url)?.let { ImageLoad.Done(it) } ?: ImageLoad.Failed
    }
    return state
}

@Composable
private fun imageLabel(image: TurnImageDto) = image.fileName.ifBlank { stringResource(R.string.conv_image_one) }

/**
 * S6.d2b: the attached images of a user message as a compact thumbnail grid; a tap opens the full-screen viewer (S6.d2c) on that image.
 * A tile with no URL (no file storage, or expired) or a failed load shows the "1 image" caption instead of the picture.
 */
@OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)
@Composable
internal fun ChatImages(images: List<TurnImageDto>) {
    var viewing by remember { mutableStateOf<Int?>(null) }
    FlowRow(Modifier.testTag("S6.d2b"), horizontalArrangement = Arrangement.spacedBy(4.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        images.forEachIndexed { index, image ->
            val load = rememberImage(image.url)
            val label = imageLabel(image)
            Box(
                Modifier
                    .size(96.dp)
                    .clip(MaterialTheme.shapes.medium)
                    .background(MaterialTheme.colorScheme.surfaceContainerHighest)
                    .then(if (load is ImageLoad.Done) Modifier.clickable(role = Role.Button) { viewing = index } else Modifier)
                    .semantics { contentDescription = label }
                    .testTag("S6.d2b.thumb"),
                contentAlignment = Alignment.Center,
            ) {
                when (load) {
                    ImageLoad.Loading -> CircularProgressIndicator(Modifier.size(24.dp).clearAndSetSemantics {}, strokeWidth = 2.dp)
                    ImageLoad.Failed -> Text(
                        stringResource(R.string.conv_image_one),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        textAlign = TextAlign.Center,
                        modifier = Modifier.padding(4.dp).testTag("S6.d2b.failed"),
                    )
                    is ImageLoad.Done -> Image(load.bitmap.asImageBitmap(), contentDescription = null, contentScale = ContentScale.Crop, modifier = Modifier.fillMaxSize())
                }
            }
        }
    }
    viewing?.let { start -> ChatImageViewer(images, start) { viewing = null } }
}

/**
 * S6.d2c: full-screen viewer. Pages between the images; pinch zooms (up to 5x) and pans while zoomed; Back, the close button or a tap on
 * the picture dismisses. double-tap toggles zoom. ponytail: no swipe-down dismiss.
 */
@Composable
private fun ChatImageViewer(images: List<TurnImageDto>, start: Int, onDismiss: () -> Unit) {
    val pager = rememberPagerState(initialPage = start.coerceIn(0, images.lastIndex)) { images.size }
    Dialog(onDismissRequest = onDismiss, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        Box(Modifier.fillMaxSize().background(Color.Black).testTag("S6.d2c")) {
            HorizontalPager(pager, Modifier.fillMaxSize()) { page ->
                ZoomableImage(images[page], onTap = onDismiss)
            }
            if (images.size > 1) {
                Text(
                    "${pager.currentPage + 1} / ${images.size}",
                    color = Color.White,
                    style = MaterialTheme.typography.labelLarge,
                    modifier = Modifier.align(Alignment.TopStart).statusBarsPadding().padding(16.dp).testTag("S6.d2c.page"),
                )
            }
            IconButton(onClick = onDismiss, modifier = Modifier.align(Alignment.TopEnd).statusBarsPadding().padding(4.dp).testTag("S6.d2c.close")) {
                Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.common_close), tint = Color.White)
            }
        }
    }
}

@Composable
private fun ZoomableImage(image: TurnImageDto, onTap: () -> Unit) {
    ZoomableImageContent(rememberImage(image.url), imageLabel(image), stringResource(R.string.conv_image_one), onTap)
}

/** Loads [load] once per [key] (null = failed) for [ZoomableImageContent]; the file viewer (S13) passes its WorkImageCache call. */
@Composable
internal fun rememberLoadedImage(key: Any?, load: suspend () -> Bitmap?): ImageLoad {
    var state by remember(key) { mutableStateOf<ImageLoad>(ImageLoad.Loading) }
    LaunchedEffect(key) { state = load()?.let { ImageLoad.Done(it) } ?: ImageLoad.Failed }
    return state
}

/**
 * The zoomable picture shared by the chat viewer (S6.d2c), the file viewer (S13) and the A2UI gallery viewer: pinch zoom up to 5x, double-tap
 * toggles 2.5x / 1x, pan while zoomed, a tap at 1x calls [onTap]. [failedText] is shown when the load failed.
 */
@Composable
internal fun ZoomableImageContent(load: ImageLoad, label: String, failedText: String, onTap: () -> Unit, imageTag: String = "S6.d2c.image") {
    var scale by remember { mutableFloatStateOf(1f) }
    var offset by remember { mutableStateOf(Offset.Zero) }
    var size by remember { mutableStateOf(androidx.compose.ui.unit.IntSize.Zero) }
    Box(
        Modifier
            .fillMaxSize()
            .onSizeChanged { size = it }
            .pointerZoom(
                zoomed = { scale > 1f },
                onChange = { zoom, pan ->
                    scale = (scale * zoom).coerceIn(1f, 5f)
                    // Keep the picture on screen: at most half of the extra scaled size either way.
                    val maxX = size.width * (scale - 1f) / 2f
                    val maxY = size.height * (scale - 1f) / 2f
                    offset = if (scale > 1f) Offset((offset.x + pan.x).coerceIn(-maxX, maxX), (offset.y + pan.y).coerceIn(-maxY, maxY)) else Offset.Zero
                },
            )
            .combinedClickable(
                interactionSource = null,
                indication = null,
                onDoubleClick = { if (scale > 1f) { scale = 1f; offset = Offset.Zero } else scale = 2.5f },
            ) { if (scale <= 1f) onTap() },
        contentAlignment = Alignment.Center,
    ) {
        when (load) {
            ImageLoad.Loading -> CircularProgressIndicator(color = Color.White)
            ImageLoad.Failed -> Text(failedText, color = Color.White)
            is ImageLoad.Done -> Image(
                load.bitmap.asImageBitmap(),
                contentDescription = label,
                contentScale = ContentScale.Fit,
                modifier = Modifier.fillMaxSize().graphicsLayer { scaleX = scale; scaleY = scale; translationX = offset.x; translationY = offset.y }.testTag(imageTag),
            )
        }
    }
}

/**
 * Pinch (two fingers) always zooms; a one-finger drag pans only while already zoomed, so at 1x it falls through to the pager's swipe.
 */
private fun Modifier.pointerZoom(zoomed: () -> Boolean, onChange: (zoom: Float, pan: Offset) -> Unit): Modifier =
    pointerInput(Unit) {
        awaitEachGesture {
            awaitFirstDown(requireUnconsumed = false)
            do {
                val event = awaitPointerEvent()
                if (zoomed() || event.changes.size > 1) {
                    onChange(event.calculateZoom(), event.calculatePan())
                    event.changes.forEach { if (it.positionChanged()) it.consume() }
                }
            } while (event.changes.any { it.pressed })
        }
    }
