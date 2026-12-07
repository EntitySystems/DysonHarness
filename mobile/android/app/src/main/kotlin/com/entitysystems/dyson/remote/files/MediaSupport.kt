package com.entitysystems.dyson.remote.files

import android.media.MediaCodecList
import android.media.MediaDataSource
import android.media.MediaExtractor
import android.media.MediaFormat
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.withTimeoutOrNull

/** [Unknown] = try it: the codec probe and then the player decide. */
enum class MediaVerdict { Playable, Unplayable, Unknown }

/**
 * Can the phone play it? (plan 464 §5.2, no transcoding.) Step 1 is the lexical [verdict] (extension, else MIME); step 2 is [probe],
 * a cheap streamed codec check for video and unknown types; step 3 is the player's runtime error, handled by the player view.
 */
object MediaSupport {
    const val PROBE_TIMEOUT_MS = 5_000L

    private val VIDEO_EXT = setOf("mp4", "m4v", "3gp", "webm", "mkv")
    private val AUDIO_EXT = setOf("mp3", "m4a", "aac", "wav", "ogg", "oga", "opus", "flac", "amr", "weba")

    private val PLAYABLE_MIME = setOf(
        "video/mp4", "video/3gpp", "video/webm", "video/x-matroska",
        "audio/mpeg", "audio/mp3", "audio/mp4", "audio/x-m4a", "audio/aac", "audio/x-aac", "audio/wav", "audio/x-wav", "audio/wave",
        "audio/ogg", "audio/opus", "audio/flac", "audio/x-flac", "audio/amr",
    )

    /** mov is allowed to try: QuickTime holds anything, so the probe / runtime error decides. */
    private val TRY_MIME = setOf("video/quicktime")

    /** Allow-list by extension (case-insensitive), falling back to the content type when the name has no extension. */
    fun verdict(file: WorkFileDto): MediaVerdict {
        val name = file.fileName.ifBlank { file.relativePath }.substringAfterLast('/')
        val ext = if (name.contains('.')) name.substringAfterLast('.').lowercase() else ""
        if (ext in VIDEO_EXT || ext in AUDIO_EXT) return MediaVerdict.Playable
        if (ext == "mov") return MediaVerdict.Unknown
        if (ext.isNotEmpty()) return MediaVerdict.Unplayable // avi, wmv, flv, mpg, mpeg, wma, ...
        val mime = file.contentType.orEmpty().substringBefore(';').trim().lowercase()
        return when {
            mime in PLAYABLE_MIME -> MediaVerdict.Playable
            mime in TRY_MIME -> MediaVerdict.Unknown
            mime.startsWith("video/") || mime.startsWith("audio/") -> MediaVerdict.Unplayable
            else -> MediaVerdict.Unknown
        }
    }

    /** Video and unknown types get the codec probe; plain audio on the allow-list goes straight to the player. */
    fun needsProbe(file: WorkFileDto, verdict: MediaVerdict = verdict(file)): Boolean = verdict == MediaVerdict.Unknown || file.kind == "video"

    /**
     * Reads the container header through [source] (range windows, so only the first window or two cross the wire) and checks that every
     * audio/video track has a decoder. Playable or Unplayable only: a timeout ([timeoutMs]) or a probe failure is Playable, because the
     * player's runtime error decides then. [source] is closed when this returns (also on timeout, which aborts the extractor's reads).
     */
    suspend fun probe(
        source: MediaDataSource,
        timeoutMs: Long = PROBE_TIMEOUT_MS,
        tracks: (MediaDataSource) -> List<MediaFormat> = { extractTracks(it) },
        hasDecoder: (MediaFormat) -> Boolean = { decoderAvailable(it) },
    ): MediaVerdict {
        // The extractor blocks and cannot be cancelled, so it runs detached and the timeout only stops the wait; closing the source ends it.
        val work = CoroutineScope(Dispatchers.IO + SupervisorJob()).async { runCatching { tracks(source) } }
        val result = try {
            withTimeoutOrNull(timeoutMs) { work.await() }
        } finally {
            runCatching { source.close() }
        }
        val formats = result?.getOrNull() ?: return MediaVerdict.Playable
        val needed = formats.filter { f -> f.getString(MediaFormat.KEY_MIME).orEmpty().let { it.startsWith("video/") || it.startsWith("audio/") } }
        if (needed.isEmpty()) return MediaVerdict.Unplayable
        return if (needed.all(hasDecoder)) MediaVerdict.Playable else MediaVerdict.Unplayable
    }

    internal fun extractTracks(source: MediaDataSource): List<MediaFormat> {
        val extractor = MediaExtractor()
        try {
            extractor.setDataSource(source)
            return List(extractor.trackCount) { extractor.getTrackFormat(it) }
        } finally {
            extractor.release()
        }
    }

    /** True when a decoder exists (or the lookup itself failed: do not block playback on a probe problem). */
    internal fun decoderAvailable(format: MediaFormat): Boolean = try {
        format.removeKey(MediaFormat.KEY_FRAME_RATE) // findDecoderForFormat must not see a frame rate
        MediaCodecList(MediaCodecList.REGULAR_CODECS).findDecoderForFormat(format) != null
    } catch (_: RuntimeException) {
        true
    }
}
