package com.entitysystems.dyson.remote.files

import android.media.MediaDataSource
import android.util.LruCache
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.storage.HostStore
import java.io.IOException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.util.concurrent.RejectedExecutionException
import kotlinx.coroutines.runBlocking
import okhttp3.OkHttpClient
import okhttp3.Request

/** One answer to a ranged `GET /api/remote/media/{token}` (C32). */
sealed interface RangeResult {
    /** [data] starts at the requested offset; [total] is the whole-file size (Content-Range, or the Content-Length of a 200), null if unknown. */
    class Bytes(val data: ByteArray, val total: Long?) : RangeResult

    /** 416: the offset is at or past the end; [total] from `Content-Range: bytes * /N` when sent. */
    class PastEnd(val total: Long?) : RangeResult

    /** 404: the media token expired (or the desktop restarted), or the file is gone. */
    data object NotFound : RangeResult
}

/** The injectable HTTP part of [RangeDataSource]. */
fun interface RangeFetch {
    /** Blocking GET of bytes [start]..[endInclusive]; throws [IOException] for network errors and unexpected HTTP statuses. */
    @Throws(IOException::class)
    fun fetch(token: String, start: Long, endInclusive: Long): RangeResult
}

/**
 * Ranged media GET through the pinned client with `Authorization: Bearer` (plan 464 §5.1). Never hand the media URL to a platform player:
 * it would do its own TLS without our pin.
 */
class HttpRangeFetch(
    private val client: OkHttpClient,
    private val endpoint: HostEndpoint,
    private val bearer: String,
) : RangeFetch {
    override fun fetch(token: String, start: Long, endInclusive: Long): RangeResult {
        val want = endInclusive - start + 1
        val request = try {
            Request.Builder()
                .url(endpoint.url("api", "remote", "media", token))
                .header("Authorization", "Bearer $bearer")
                .header("Range", "bytes=$start-$endInclusive")
                .build()
        } catch (e: IllegalArgumentException) {
            throw IOException("bad media url", e)
        }
        return client.newCall(request).execute().use { r ->
            when (r.code) {
                206 -> {
                    val range = CONTENT_RANGE.matchEntire(r.header("Content-Range").orEmpty().trim())
                        ?: throw IOException("206 without a usable Content-Range")
                    if (range.groupValues[1].toLong() != start) throw IOException("server answered a different range")
                    val data = r.body.bytes()
                    if (data.size > want) throw IOException("body larger than the requested range")
                    RangeResult.Bytes(data, range.groupValues[3].toLongOrNull())
                }
                200 -> {
                    // The server ignored Range (ours never does). Only a read from the start can use it; take one window, drop the rest.
                    if (start != 0L) throw IOException("server ignored Range")
                    val source = r.body.source()
                    source.request(want)
                    val data = source.buffer.readByteArray(minOf(source.buffer.size, want))
                    RangeResult.Bytes(data, r.body.contentLength().takeIf { it >= 0 })
                }
                416 -> RangeResult.PastEnd(UNSATISFIED.matchEntire(r.header("Content-Range").orEmpty().trim())?.groupValues?.get(1)?.toLongOrNull())
                404 -> RangeResult.NotFound
                else -> throw IOException("HTTP ${r.code}")
            }
        }
    }

    private companion object {
        val CONTENT_RANGE = Regex("""bytes (\d+)-(\d+)/(\d+|\*)""")
        val UNSATISFIED = Regex("""bytes \*/(\d+)""")
    }
}

/**
 * A seekable [MediaDataSource] over the PC's media endpoint. `readAt` is served from aligned [windowBytes] windows (1 MiB) kept in a
 * small LRU ring ([windowCount], 8 = 8 MiB), so sequential reads cost one request per window and a seek far ahead fetches only the
 * window at the new position, never the file up to it. Root cause of the buffering: `MediaPlayer` calls `readAt` synchronously and
 * buffers little itself, so every window used to be a full blocking HTTP round trip on the player's own thread. After each window
 * [readAhead] following windows are fetched in the background (two workers, so requests overlap on the pinned client's kept-alive
 * connections); a read that reaches a window already in flight waits for it instead of fetching twice. A failed prefetch is
 * dropped silently: the foreground read retries it and owns the 404 token refresh. [getSize] comes from the first response (Content-Range total, or the
 * Content-Length of a 200). 416 / past the end is -1; network errors throw [IOException] (the player's error path).
 * A 404 calls [refreshToken] (GetWorkFile for a fresh media token) and retries that window once; a second 404 is an error.
 * The calls block the player's own thread, as [MediaDataSource] expects; [refreshToken] runs under `runBlocking` on that thread.
 * ponytail: read-ahead is a fixed window count, not adaptive to bitrate or link speed; make it time-based if slow links stutter.
 */
class RangeDataSource(
    private val fetcher: RangeFetch,
    mediaToken: String,
    private val refreshToken: suspend () -> String?,
    private val windowBytes: Int = WINDOW_BYTES,
    windowCount: Int = WINDOW_COUNT,
    private val readAhead: Int = READ_AHEAD,
) : MediaDataSource() {
    @Volatile private var token = mediaToken
    @Volatile private var total = -1L
    @Volatile private var closed = false
    /** After a failed prefetch (network error, expired token) read-ahead pauses briefly instead of re-requesting on every readAt. */
    @Volatile private var prefetchPausedUntil = 0L
    private val windows = LruCache<Long, ByteArray>(windowCount)
    private val inFlight = ConcurrentHashMap<Long, Future<*>>()
    private val pool: ExecutorService? = if (readAhead > 0) Executors.newFixedThreadPool(PREFETCH_THREADS) { r -> Thread(r, "media-readahead").apply { isDaemon = true } } else null

    override fun readAt(position: Long, buffer: ByteArray, offset: Int, size: Int): Int {
        if (closed) throw IOException("closed")
        if (size == 0) return 0
        if (position < 0) return -1
        var copied = 0
        var pos = position
        while (copied < size) {
            val index = pos / windowBytes
            val window = window(index) ?: break
            val inside = (pos - index * windowBytes).toInt()
            if (inside >= window.size) break
            val n = minOf(size - copied, window.size - inside)
            System.arraycopy(window, inside, buffer, offset + copied, n)
            copied += n
            pos += n
        }
        return if (copied == 0) -1 else copied
    }

    override fun getSize(): Long {
        if (closed) throw IOException("closed")
        if (total < 0) window(0)
        return total
    }

    override fun close() {
        closed = true
        // shutdownNow drops queued tasks without completing their futures: cancel them so a reader blocked in awaitInFlight wakes up.
        inFlight.values.forEach { it.cancel(true) }
        pool?.shutdownNow()
        windows.evictAll()
    }

    /** The window [index] from the ring or the PC, then the next [readAhead] windows are queued; null = at or past the end of the file. */
    private fun window(index: Long): ByteArray? {
        val w = windows.get(index) ?: awaitInFlight(index) ?: load(index)
        if (w != null) prefetchAhead(index)
        return w
    }

    private fun awaitInFlight(index: Long): ByteArray? {
        inFlight[index]?.let { runCatching { it.get() } } // its failure is the foreground's to retry
        return windows.get(index) // also covers a prefetch that landed between the ring miss and here
    }

    private fun prefetchAhead(index: Long) {
        val pool = pool ?: return
        if (System.currentTimeMillis() < prefetchPausedUntil) return
        for (next in index + 1..index + readAhead) {
            val known = total
            if (known >= 0 && next * windowBytes >= known) return
            if (windows.get(next) != null || closed) continue
            try {
                inFlight.computeIfAbsent(next) {
                    pool.submit {
                        try {
                            val r = fetcher.fetch(token, next * windowBytes, next * windowBytes + windowBytes - 1)
                            if (r is RangeResult.Bytes && !closed) {
                                r.total?.let { total = it }
                                if (r.data.isNotEmpty()) windows.put(next, r.data)
                            } else if (r is RangeResult.NotFound) {
                                prefetchPausedUntil = System.currentTimeMillis() + PREFETCH_PAUSE_MS
                            }
                        } catch (_: IOException) {
                            prefetchPausedUntil = System.currentTimeMillis() + PREFETCH_PAUSE_MS
                        } finally {
                            inFlight.remove(next)
                        }
                    }
                }
            } catch (_: RejectedExecutionException) {
                return // closed meanwhile; the next readAt throws "closed"
            }
        }
    }

    private fun load(index: Long): ByteArray? {
        val start = index * windowBytes
        val known = total
        if (known >= 0 && start >= known) return null
        var refreshed = false
        while (true) {
            if (closed) throw IOException("closed")
            when (val r = fetcher.fetch(token, start, start + windowBytes - 1)) {
                is RangeResult.Bytes -> {
                    r.total?.let { total = it }
                    if (r.data.isEmpty()) return null
                    windows.put(index, r.data)
                    return r.data
                }
                is RangeResult.PastEnd -> {
                    r.total?.let { total = it }
                    return null
                }
                RangeResult.NotFound -> {
                    if (refreshed) throw IOException("media token rejected")
                    refreshed = true
                    token = runBlocking { runCatching { refreshToken() }.getOrNull() } ?: throw IOException("media token refresh failed")
                }
            }
        }
    }

    companion object {
        const val WINDOW_BYTES = 1024 * 1024
        const val WINDOW_COUNT = 8
        const val READ_AHEAD = 4
        private const val PREFETCH_THREADS = 2
        private const val PREFETCH_PAUSE_MS = 2000L

        /** The app's source for one file: pinned client, current address and bearer token from the [hostStore]. Null = host or token unknown. */
        suspend fun create(
            clients: HttpClients,
            hostStore: HostStore,
            hostId: String,
            mediaToken: String,
            refreshToken: suspend () -> String?,
        ): RangeDataSource? {
            val endpoint = hostStore.host(hostId)?.endpoint ?: return null
            val bearer = hostStore.token(hostId) ?: return null
            return RangeDataSource(HttpRangeFetch(clients.forHost(endpoint.id, endpoint.fingerprint), endpoint, bearer), mediaToken, refreshToken)
        }
    }
}
