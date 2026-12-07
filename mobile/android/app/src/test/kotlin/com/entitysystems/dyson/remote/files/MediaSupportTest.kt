package com.entitysystems.dyson.remote.files

import android.media.MediaDataSource
import android.media.MediaFormat
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import java.io.IOException
import java.util.concurrent.atomic.AtomicBoolean
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class MediaSupportTest {
    private fun file(name: String, kind: String = "video", type: String? = null) =
        WorkFileDto(relativePath = "media/$name", fileName = name, kind = kind, contentType = type)

    private class FakeSource : MediaDataSource() {
        val closed = AtomicBoolean()
        override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int) = -1
        override fun getSize() = -1L
        override fun close() = closed.set(true)
    }

    private fun format(mime: String) = MediaFormat().apply { setString(MediaFormat.KEY_MIME, mime) }

    @Test
    fun theAllowListedExtensionsArePlayable() {
        for (n in listOf("a.mp4", "a.m4v", "a.3gp", "a.webm", "a.mkv", "a.mp3", "a.m4a", "a.aac", "a.wav", "a.ogg", "a.oga", "a.opus", "a.flac", "a.amr", "CLIP.MP4")) {
            assertEquals(n, MediaVerdict.Playable, MediaSupport.verdict(file(n)))
        }
    }

    @Test
    fun theKnownUnplayableTypesAreUnplayableWithoutAnyProbe() {
        for (n in listOf("a.avi", "a.wmv", "a.flv", "a.mpg", "a.mpeg", "a.wma", "a.AVI")) {
            val f = file(n, type = "video/x-msvideo")
            assertEquals(n, MediaVerdict.Unplayable, MediaSupport.verdict(f))
        }
    }

    @Test
    fun movIsTriedAndTheProbeDecides() {
        val f = file("a.mov", type = "video/quicktime")
        assertEquals(MediaVerdict.Unknown, MediaSupport.verdict(f))
        assertTrue(MediaSupport.needsProbe(f))
    }

    @Test
    fun withoutAnExtensionTheContentTypeDecides() {
        assertEquals(MediaVerdict.Playable, MediaSupport.verdict(file("clip", type = "video/mp4")))
        assertEquals(MediaVerdict.Playable, MediaSupport.verdict(file("song", kind = "audio", type = "audio/mpeg; charset=x")))
        assertEquals(MediaVerdict.Unplayable, MediaSupport.verdict(file("clip", type = "video/x-msvideo")))
        assertEquals(MediaVerdict.Unknown, MediaSupport.verdict(file("clip", type = null)))
    }

    @Test
    fun onlyVideoAndUnknownTypesAreProbed() {
        assertTrue(MediaSupport.needsProbe(file("a.mp4")))
        assertFalse(MediaSupport.needsProbe(file("a.mp3", kind = "audio")))
    }

    @Test
    fun aTrackWithoutADecoderIsUnplayable() = runBlocking {
        val tracks = { _: MediaDataSource -> listOf(format("video/hevc"), format("audio/ac3")) }
        assertEquals(MediaVerdict.Unplayable, MediaSupport.probe(FakeSource(), tracks = tracks, hasDecoder = { it.getString(MediaFormat.KEY_MIME) != "audio/ac3" }))
        assertEquals(MediaVerdict.Playable, MediaSupport.probe(FakeSource(), tracks = tracks, hasDecoder = { true }))
    }

    @Test
    fun aContainerWithoutAudioOrVideoTracksIsUnplayable() = runBlocking {
        val none = { _: MediaDataSource -> listOf(format("text/vtt")) }
        assertEquals(MediaVerdict.Unplayable, MediaSupport.probe(FakeSource(), tracks = none, hasDecoder = { true }))
    }

    @Test
    fun aProbeFailureOrTimeoutIsPlayableSoThePlayerDecides() = runBlocking {
        val broken = FakeSource()
        assertEquals(MediaVerdict.Playable, MediaSupport.probe(broken, tracks = { throw IOException("bad header") }))
        assertTrue(broken.closed.get())
        val slow = FakeSource()
        assertEquals(MediaVerdict.Playable, MediaSupport.probe(slow, timeoutMs = 50, tracks = { Thread.sleep(500); emptyList() }))
        assertTrue(slow.closed.get())
    }
}
