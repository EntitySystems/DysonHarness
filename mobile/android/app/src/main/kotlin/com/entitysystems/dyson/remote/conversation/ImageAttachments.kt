package com.entitysystems.dyson.remote.conversation

import android.content.ContentResolver
import android.graphics.Bitmap
import android.graphics.ImageDecoder
import android.net.Uri
import android.util.Base64
import java.io.ByteArrayOutputStream
import java.util.UUID
import kotlin.math.roundToInt

/** C23: at most this many images per prompt. */
const val MAX_IMAGES = 4
internal const val IMAGE_MAX_EDGE = 1600
internal const val IMAGE_JPEG_QUALITY = 85
private const val THUMB_EDGE = 192

/** The hub drops a message over 8 MB (C23), so the base64 of one prompt's images stays under this, with room for the envelope. */
internal const val MAX_TOTAL_BASE64_CHARS = 7 * 1024 * 1024

/** [current] plus the longest prefix of [picked] that keeps the total base64 within [budget] and [MAX_IMAGES]. */
internal fun fitImages(current: List<PreparedImage>, picked: List<PreparedImage>, budget: Int = MAX_TOTAL_BASE64_CHARS): List<PreparedImage> {
    val out = current.toMutableList()
    var total = current.sumOf { it.dataBase64.length }
    for (img in picked) {
        if (out.size >= MAX_IMAGES || total + img.dataBase64.length > budget) break
        out += img
        total += img.dataBase64.length
    }
    return out
}

/** An attached image, already downscaled and JPEG-encoded; [thumb] is for the composer strip only. */
data class PreparedImage(val id: String, val fileName: String, val dataBase64: String, val thumb: Bitmap?)

class PreparedBatch(val images: List<PreparedImage>, val failed: Int)

/** Size with the longest edge capped at [maxEdge]; never upscales. Pure so it is testable on the JVM. */
internal fun scaledSize(width: Int, height: Int, maxEdge: Int = IMAGE_MAX_EDGE): Pair<Int, Int> {
    val longest = maxOf(width, height)
    if (longest <= maxEdge || longest <= 0) return width to height
    val f = maxEdge.toDouble() / longest
    return maxOf(1, (width * f).roundToInt()) to maxOf(1, (height * f).roundToInt())
}

/**
 * Decodes each picked [uris] entry, downscales it to [IMAGE_MAX_EDGE] and JPEG-encodes it ([IMAGE_JPEG_QUALITY]).
 * Blocking: call on a background dispatcher. ImageDecoder applies the EXIF rotation. An unreadable image counts in `failed`.
 */
fun prepareImages(resolver: ContentResolver, uris: List<Uri>): PreparedBatch {
    var failed = 0
    val out = ArrayList<PreparedImage>()
    uris.forEachIndexed { i, uri ->
        val bmp = runCatching {
            ImageDecoder.decodeBitmap(ImageDecoder.createSource(resolver, uri)) { decoder, info, _ ->
                val (w, h) = scaledSize(info.size.width, info.size.height)
                decoder.setTargetSize(w, h)
                decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
            }
        }.getOrNull()
        if (bmp == null) {
            failed++
            return@forEachIndexed
        }
        val bytes = ByteArrayOutputStream().also { bmp.compress(Bitmap.CompressFormat.JPEG, IMAGE_JPEG_QUALITY, it) }.toByteArray()
        val (tw, th) = scaledSize(bmp.width, bmp.height, THUMB_EDGE)
        val thumb = runCatching { Bitmap.createScaledBitmap(bmp, tw, th, true) }.getOrNull()
        out += PreparedImage(UUID.randomUUID().toString(), "photo-${i + 1}.jpg", Base64.encodeToString(bytes, Base64.NO_WRAP), thumb)
    }
    return PreparedBatch(out, failed)
}
