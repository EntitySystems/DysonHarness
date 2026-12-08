package com.entitysystems.dyson.remote.files

import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.net.redactMediaToken
import com.entitysystems.dyson.remote.testing.FakeDysonServer
import java.io.IOException
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import mockwebserver3.MockResponse
import mockwebserver3.RecordedRequest
import okio.Buffer
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** Serves `/api/remote/media/{token}` with HTTP Range like ASP.NET's `PhysicalFile(enableRangeProcessing)`: 200, 206, 416. */
private class RangedMediaServer : FakeDysonServer() {
    val size = 1_500_000
    val content = ByteArray(size) { (it % 251).toByte() }
    @Volatile var validTokens = setOf("tok")
    val ranges = CopyOnWriteArrayList<String?>()
    val authorizations = CopyOnWriteArrayList<String?>()
    val bytesServed = AtomicInteger()

    override fun dispatchOther(request: RecordedRequest): MockResponse? {
        val path = request.url.encodedPath
        if (!path.startsWith("/api/remote/media/")) return null
        ranges += request.headers["Range"]
        authorizations += request.headers["Authorization"]
        if (path.removePrefix("/api/remote/media/") !in validTokens) return MockResponse.Builder().code(404).build()
        val range = request.headers["Range"]?.let { Regex("""bytes=(\d+)-(\d*)""").matchEntire(it) }
            ?: return MockResponse.Builder().code(200).addHeader("Accept-Ranges", "bytes").body(Buffer().write(content)).build()
        val start = range.groupValues[1].toLong()
        if (start >= size) return MockResponse.Builder().code(416).addHeader("Content-Range", "bytes */$size").build()
        val end = minOf(range.groupValues[2].toLongOrNull() ?: (size - 1L), size - 1L)
        val slice = content.copyOfRange(start.toInt(), end.toInt() + 1)
        bytesServed.addAndGet(slice.size)
        return MockResponse.Builder().code(206).addHeader("Accept-Ranges", "bytes").addHeader("Content-Range", "bytes $start-$end/$size")
            .body(Buffer().write(slice)).build()
    }
}

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class RangeDataSourceTest {
    private lateinit var server: RangedMediaServer

    @Before
    fun setUp() {
        server = RangedMediaServer().also { it.start() }
    }

    @After
    fun tearDown() = server.close()

    private fun fetcher(bearer: String = FakeDysonServer.TOKEN): RangeFetch {
        val ep = server.endpoint()
        return HttpRangeFetch(HttpClients("test", false).forHost(ep.id, ep.fingerprint), ep, bearer)
    }

    private fun source(token: String = "tok", windowBytes: Int = RangeDataSource.WINDOW_BYTES, readAhead: Int = 0, refresh: suspend () -> String? = { null }) =
        RangeDataSource(fetcher(), token, refresh, windowBytes, readAhead = readAhead)

    private fun RangeDataSource.read(position: Long, n: Int): ByteArray {
        val buf = ByteArray(n)
        val got = readAt(position, buf, 0, n)
        return buf.copyOf(maxOf(got, 0))
    }

    private fun expect(position: Int, n: Int) = server.content.copyOfRange(position, position + n)

    @Test
    fun theRequestIsRangedAndCarriesTheBearerToken() {
        val s = source()
        assertArrayEquals(expect(0, 100), s.read(0, 100))
        assertEquals(listOf<String?>("bytes=0-${RangeDataSource.WINDOW_BYTES - 1}"), server.ranges.toList())
        assertEquals("Bearer ${FakeDysonServer.TOKEN}", server.authorizations.single())
        assertEquals("/api/remote/media/tok", server.requests.single().path)
    }

    @Test
    fun theSizeComesFromTheContentRangeTotal() {
        assertEquals(server.size.toLong(), source().getSize())
    }

    @Test
    fun theLogRedactsTheMediaTokenPath() {
        assertEquals("--> GET https://h:1/api/remote/media/<redacted> (0-byte body)", redactMediaToken("--> GET https://h:1/api/remote/media/abc_-DEF123?x=1 (0-byte body)").replace("?x=1", ""))
        assertEquals("GET /api/remote/info", redactMediaToken("GET /api/remote/info"))
    }

    @Test
    fun sequentialReadsInsideOneWindowFetchOnce() {
        val s = source()
        s.read(0, 1000)
        assertArrayEquals(expect(1000, 5000), s.read(1000, 5000))
        s.read(300_000, 1000)
        assertEquals(1, server.ranges.size)
    }

    @Test
    fun readingAWindowPrefetchesTheNextOnesInTheBackground() {
        val s = source(windowBytes = 1024, readAhead = 3)
        s.read(0, 10)
        val deadline = System.currentTimeMillis() + 5000
        while (server.ranges.size < 4 && System.currentTimeMillis() < deadline) Thread.sleep(10)
        assertEquals(setOf("bytes=0-1023", "bytes=1024-2047", "bytes=2048-3071", "bytes=3072-4095"), server.ranges.toSet())
        // The prefetched windows are served from the ring, in order, without another request for the same window.
        assertArrayEquals(expect(2048, 100), s.read(2048, 100))
        assertEquals(1, server.ranges.count { it == "bytes=2048-3071" })
        s.close()
    }

    @Test
    fun closeWakesAReaderWaitingOnAQueuedPrefetch() {
        val release = java.util.concurrent.CountDownLatch(1)
        val started = AtomicInteger()
        val slow = RangeFetch { _, start, end ->
            if (start > 0) { started.incrementAndGet(); release.await() } // both prefetch threads block here, window 3 stays queued
            RangeResult.Bytes(ByteArray((end - start + 1).toInt()), 10_000)
        }
        val s = RangeDataSource(slow, "tok", { null }, windowBytes = 1000, readAhead = 3)
        s.readAt(0, ByteArray(10), 0, 10)
        while (started.get() < 2) Thread.sleep(5)
        val reader = Thread { runCatching { s.readAt(3000, ByteArray(10), 0, 10) } }.apply { start() }
        Thread.sleep(100)
        s.close()
        reader.join(2000)
        release.countDown()
        assertTrue("reader still blocked after close", !reader.isAlive)
    }

    @Test
    fun aReadCrossingAWindowBoundaryStitchesBothWindows() {
        val s = source(windowBytes = 1024)
        assertArrayEquals(expect(1000, 100), s.read(1000, 100))
        assertEquals(2, server.ranges.size)
        assertEquals("bytes=1024-2047", server.ranges[1])
    }

    @Test
    fun aRepeatedWindowIsNotFetchedAgainWithinTheRing() {
        val s = source(windowBytes = 1024)
        for (w in 0 until 4) s.read(w * 1024L, 10)
        assertEquals(4, server.ranges.size)
        for (w in 0 until 4) s.read(w * 1024L + 5, 10)
        assertEquals(4, server.ranges.size) // all four still in the ring
        s.read(4 * 1024L, 10) // evicts the least recently used one
        assertEquals(5, server.ranges.size)
    }

    @Test
    fun aFarSeekFetchesOnlyTheWindowAtThePosition() {
        val s = source()
        val at = (server.size * 9L / 10)
        assertArrayEquals(expect(at.toInt(), 2000), s.read(at, 2000))
        assertEquals(1, server.ranges.size)
        assertTrue(server.ranges.single()!!.startsWith("bytes=${at / RangeDataSource.WINDOW_BYTES * RangeDataSource.WINDOW_BYTES}-"))
        assertTrue(server.bytesServed.get() <= RangeDataSource.WINDOW_BYTES)
        assertTrue(server.bytesServed.get() < server.size / 2)
    }

    @Test
    fun theLastWindowIsShortAndTheEndIsMinusOne() {
        val s = source()
        val last = server.size - 10
        assertArrayEquals(expect(last, 10), s.read(last.toLong(), 100)) // asked for 100, 10 left
        assertEquals(-1, s.readAt(server.size.toLong(), ByteArray(10), 0, 10))
    }

    @Test
    fun aRangeNotSatisfiableIsMinusOne() {
        val s = source()
        assertEquals(-1, s.readAt(2_000_000L, ByteArray(10), 0, 10)) // total still unknown: one 416 request
        assertEquals(1, server.ranges.size)
        assertEquals(server.size.toLong(), s.getSize()) // the 416's Content-Range total is remembered: no more requests
        assertEquals(1, server.ranges.size)
    }

    @Test
    fun a404RefreshesTheTokenOnceAndRetries() {
        server.validTokens = setOf("fresh")
        val refreshes = AtomicInteger()
        val s = source(token = "stale") { refreshes.incrementAndGet(); "fresh" }
        assertArrayEquals(expect(0, 50), s.read(0, 50))
        assertEquals(1, refreshes.get())
        s.read(600_000, 10) // the next window already uses the new token
        assertEquals(1, refreshes.get())
        assertEquals("/api/remote/media/fresh", server.requests.last().path)
    }

    @Test
    fun aSecond404IsAnError() {
        val refreshes = AtomicInteger()
        val s = source(token = "stale") { refreshes.incrementAndGet(); "also-stale" }
        assertIoError { s.read(0, 10) }
        assertEquals(1, refreshes.get())
    }

    @Test
    fun aFailedRefreshIsAnError() {
        assertIoError { source(token = "stale") { null }.read(0, 10) }
        assertIoError { source(token = "stale") { error("hub down") }.read(0, 10) }
    }

    @Test
    fun aClosedSourceThrows() {
        val s = source()
        s.close()
        assertIoError { s.read(0, 10) }
    }

    @Test
    fun anUnexpectedStatusIsAnIoError() {
        val failing = RangeDataSource({ _, _, _ -> throw IOException("HTTP 500") }, "tok", { null })
        assertIoError { failing.read(0, 10) }
    }

    private fun assertIoError(block: () -> Unit) {
        try {
            block()
            fail("expected IOException")
        } catch (_: IOException) {
        }
    }
}
