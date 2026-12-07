package com.entitysystems.dyson.remote.files

import android.graphics.Bitmap
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.testing.FakeDysonServer
import java.io.File
import java.nio.file.Files
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.runBlocking
import mockwebserver3.MockResponse
import mockwebserver3.RecordedRequest
import okio.Buffer
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** Serves `/api/remote/media/{token}`: [status] with [size] bytes of [contentType]. */
private class MediaServer : FakeDysonServer() {
    @Volatile var status = 200
    @Volatile var size = 1000
    @Volatile var contentType = "image/jpeg"

    override fun dispatchOther(request: RecordedRequest): MockResponse? {
        if (!request.url.encodedPath.startsWith("/api/remote/media/")) return null
        if (status == 503) return MockResponse.Builder().code(503).addHeader("Retry-After", "1").build()
        if (status != 200) return MockResponse.Builder().code(status).build()
        return MockResponse.Builder().code(200).addHeader("Content-Type", contentType).body(Buffer().write(ByteArray(size) { 7 })).build()
    }

    fun mediaRequests() = requests.filter { it.path.startsWith("/api/remote/media/") }
}

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class WorkImageCacheTest {
    private lateinit var server: MediaServer
    private lateinit var dir: File
    private val ticks = AtomicInteger()

    @Before
    fun setUp() {
        server = MediaServer().also { it.start() }
        dir = Files.createTempDirectory("work-images").toFile().resolve("work-images")
        WorkImageCache.clearMemory()
    }

    @After
    fun tearDown() {
        server.close()
        dir.parentFile?.deleteRecursively()
    }

    private fun cache(cap: Long = 64L * 1024 * 1024) = WorkImageCache(
        dir = dir,
        hostId = FakeDysonServer.HOST_ID,
        clients = HttpClients("test", false),
        endpoint = { server.endpoint() },
        token = { FakeDysonServer.TOKEN },
        capBytes = cap,
        // A strictly increasing clock: file timestamps have coarse resolution on some file systems.
        clock = { 1_700_000_000_000L + ticks.incrementAndGet() * 10_000L },
        decode = { Bitmap.createBitmap(2, 2, Bitmap.Config.ARGB_8888) },
    )

    private fun files() = dir.listFiles().orEmpty().filter { it.isFile }

    @Test
    fun aSecondOpenWithTheSameEtagMakesNoMediaRequest() = runBlocking {
        val c = cache()
        assertTrue(c.load("wd", "a/b.jpg", "r1-aaa", "tok") is WorkImage.Loaded)
        assertEquals(1, server.mediaRequests().size)
        WorkImageCache.clearMemory() // force the disk path
        assertTrue(c.load("wd", "a/b.jpg", "r1-aaa", "tok") is WorkImage.Loaded)
        assertEquals(1, server.mediaRequests().size)
        assertEquals(1, files().size)
    }

    @Test
    fun theRequestIsPinnedAndCarriesTheBearerToken() = runBlocking {
        cache().load("wd", "a.jpg", "e1", "tok-1")
        val r = server.mediaRequests().single()
        assertEquals("/api/remote/media/tok-1", r.path)
        assertEquals("Bearer ${FakeDysonServer.TOKEN}", r.authorization)
    }

    @Test
    fun aNewEtagRefetchesAndTheOldFileIsEvictedLater() = runBlocking {
        val c = cache(cap = 1500) // room for one 1000-byte file
        c.load("wd", "a.jpg", "e1", "tok")
        val old = files().single()
        c.load("wd", "a.jpg", "e2", "tok")
        assertEquals(2, server.mediaRequests().size)
        val left = files()
        assertEquals(1, left.size)
        assertFalse(left.single() == old)
    }

    @Test
    fun theTotalStaysUnderTheCapAndTheLeastRecentlyUsedGoFirst() = runBlocking {
        val c = cache(cap = 2500)
        for (i in 1..5) c.load("wd", "f$i.jpg", "e", "tok")
        assertTrue(files().sumOf { it.length() } <= 2500)
        assertEquals(2, files().size)
        // f4 and f5 are the newest; f5 stays a disk hit.
        WorkImageCache.clearMemory()
        val before = server.mediaRequests().size
        c.load("wd", "f5.jpg", "e", "tok")
        assertEquals(before, server.mediaRequests().size)
    }

    @Test
    fun aHitTouchesTheFileSoItSurvivesEviction() = runBlocking {
        val c = cache(cap = 2500)
        c.load("wd", "a.jpg", "e", "tok")
        c.load("wd", "b.jpg", "e", "tok")
        WorkImageCache.clearMemory()
        c.load("wd", "a.jpg", "e", "tok") // a is now newer than b
        c.load("wd", "c.jpg", "e", "tok") // evicts b
        WorkImageCache.clearMemory()
        val before = server.mediaRequests().size
        c.load("wd", "a.jpg", "e", "tok")
        assertEquals(before, server.mediaRequests().size)
        c.load("wd", "b.jpg", "e", "tok")
        assertEquals(before + 1, server.mediaRequests().size)
    }

    @Test
    fun aTmpFileIsNeverServed() = runBlocking {
        val c = cache()
        dir.mkdirs()
        val name = c.name("wd", "a.jpg", "e")
        File(dir, "$name.tmp").writeBytes(ByteArray(10))
        assertTrue(c.load("wd", "a.jpg", "e", "tok") is WorkImage.Loaded)
        assertEquals(1, server.mediaRequests().size) // the .tmp did not count as a hit
        assertFalse(files().any { it.name.endsWith(".tmp") && it.name != "$name.tmp" })
    }

    @Test
    fun aWebpResponseIsStoredAsWebp() = runBlocking {
        server.contentType = "image/webp"
        cache().load("wd", "a.png", "e", "tok")
        assertTrue(files().single().name.endsWith(".webp"))
    }

    @Test
    fun a404MeansTheTokenExpiredAndOtherErrorsFail() = runBlocking {
        val c = cache()
        server.status = 404
        assertEquals(WorkImage.Expired, c.load("wd", "a.jpg", "e", "tok"))
        server.status = 500
        assertEquals(WorkImage.Failed, c.load("wd", "a.jpg", "e", "tok"))
        assertTrue(files().isEmpty())
    }

    @Test
    fun a503IsRetriedOnceAfterRetryAfter() = runBlocking {
        val c = cache()
        server.status = 503
        assertEquals(WorkImage.Failed, c.load("wd", "a.jpg", "e", "tok"))
        assertEquals(2, server.mediaRequests().size) // one retry, then give up
    }

    @Test
    fun aBodyOverTheCapFails() = runBlocking {
        server.size = 8 * 1024 * 1024 + 10
        assertEquals(WorkImage.Failed, cache().load("wd", "big.jpg", "e", "tok"))
        assertTrue(files().isEmpty())
    }

    @Test
    fun wipeEmptiesTheDirectory() = runBlocking {
        val c = cache()
        c.load("wd", "a.jpg", "e", "tok")
        assertEquals(1, files().size)
        c.wipe()
        assertTrue(files().isEmpty())
    }
}
