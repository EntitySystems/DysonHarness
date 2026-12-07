package com.entitysystems.dyson.remote.files

import android.content.Context
import android.graphics.Bitmap
import android.util.LruCache
import com.entitysystems.dyson.remote.conversation.ChatImageLoader
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.net.sha256Hex
import com.entitysystems.dyson.remote.storage.HostStore
import java.io.File
import java.io.IOException
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import okhttp3.Request

/** Outcome of [WorkImageCache.load]. [Expired] = the media token was answered with 404 (refresh it once with GetWorkFile and retry). */
sealed interface WorkImage {
    class Loaded(val bitmap: Bitmap) : WorkImage
    data object Expired : WorkImage
    data object Failed : WorkImage
}

/**
 * Phone cache of the PC's 1080 px image renditions (plan 464 §5.3), in `cacheDir/work-images`. The file name is
 * sha256(hostId|workDirectoryId|relativePath|etag) + `.jpg` / `.webp`, so a changed file (new etag) never hits an old entry; it only
 * orphans it until LRU eviction. A hit reads the file and touches its lastModified, with no request. A miss GETs
 * `/api/remote/media/{token}` through the pinned client with a bearer header (never the unpinned [ChatImageLoader] client),
 * reads at most 8 MiB, writes `.tmp` and renames atomically. A `.tmp` is never served.
 * ponytail: the blocking call is not cancelled with the coroutine (bounded by the client timeouts); eviction lists the directory on every write
 * (O(files), ceiling about 1,000 files at 64 MiB; upgrade path: an in-memory index).
 */
class WorkImageCache(
    private val dir: File,
    private val hostId: String,
    private val clients: HttpClients,
    private val endpoint: suspend () -> HostEndpoint?,
    private val token: suspend () -> String?,
    private val capBytes: Long = DEFAULT_CAP_BYTES,
    private val clock: () -> Long = System::currentTimeMillis,
    private val decode: (ByteArray) -> Bitmap? = ChatImageLoader::decode,
) {
    /** File name without extension. */
    internal fun name(workDirectoryId: String, relativePath: String, etag: String): String =
        sha256Hex("$hostId|$workDirectoryId|$relativePath|$etag".toByteArray(Charsets.UTF_8))

    suspend fun load(workDirectoryId: String, relativePath: String, etag: String, mediaToken: String): WorkImage = withContext(Dispatchers.IO) {
        val name = name(workDirectoryId, relativePath, etag)
        mem.get(name)?.let { bitmap ->
            existing(name)?.setLastModified(clock())
            return@withContext WorkImage.Loaded(bitmap)
        }
        existing(name)?.let { file ->
            val bitmap = runCatching { decode(file.readBytes()) }.getOrNull()
            if (bitmap != null) {
                file.setLastModified(clock())
                mem.put(name, bitmap)
                return@withContext WorkImage.Loaded(bitmap)
            }
            file.delete() // unreadable or corrupt: fetch again
        }
        fetch(name, mediaToken)
    }

    private suspend fun fetch(name: String, mediaToken: String): WorkImage {
        val ep = endpoint() ?: return WorkImage.Failed
        val bearer = token() ?: return WorkImage.Failed
        val request = try {
            Request.Builder().url(ep.url("api", "remote", "media", mediaToken)).header("Authorization", "Bearer $bearer").build()
        } catch (_: IllegalArgumentException) {
            return WorkImage.Failed
        }
        // The desktop may queue (10 s) and then render (20 s) a rendition: the default 10 s read timeout would fire first.
        val client = clients.forHost(ep.id, ep.fingerprint).newBuilder().readTimeout(RENDITION_TIMEOUT_S, TimeUnit.SECONDS).build()
        return try {
            val first = client.newCall(request).execute()
            // 503 + Retry-After: busy or timed out; one retry after the advertised delay (capped).
            val response = if (first.code == 503) {
                val wait = first.header("Retry-After")?.toLongOrNull()?.coerceIn(1, 5) ?: 2
                first.close()
                delay(wait * 1000)
                client.newCall(request).execute()
            } else first
            response.use { r ->
                when {
                    r.code == 404 -> WorkImage.Expired
                    !r.isSuccessful -> WorkImage.Failed
                    else -> {
                        val source = r.body.source()
                        source.request(MAX_BYTES + 1) // chunked bodies have no length: the cap is enforced on the bytes read
                        if (source.buffer.size > MAX_BYTES) {
                            WorkImage.Failed
                        } else {
                            val bytes = source.buffer.readByteArray()
                            val ext = if (r.header("Content-Type").orEmpty().contains("webp", ignoreCase = true)) "webp" else "jpg"
                            val bitmap = decode(bytes)
                            if (bitmap == null) {
                                WorkImage.Failed
                            } else {
                                store(name, ext, bytes)
                                mem.put(name, bitmap)
                                WorkImage.Loaded(bitmap)
                            }
                        }
                    }
                }
            }
        } catch (_: IOException) {
            WorkImage.Failed
        }
    }

    /** Best effort: a failed write still shows the picture, it is just not cached. */
    private fun store(name: String, ext: String, bytes: ByteArray) {
        runCatching {
            dir.mkdirs()
            val tmp = File(dir, "$name.tmp")
            tmp.writeBytes(bytes)
            val dest = File(dir, "$name.$ext")
            if (!tmp.renameTo(dest)) {
                tmp.delete()
                return@runCatching
            }
            dest.setLastModified(clock())
            evict(keep = dest)
        }
    }

    /** Deletes the least recently used files until the total fits [capBytes]; the file just written stays. */
    private fun evict(keep: File) {
        val files = dir.listFiles { f -> f.isFile && !f.name.endsWith(".tmp") }.orEmpty().sortedBy { it.lastModified() }
        var total = files.sumOf { it.length() }
        for (f in files) {
            if (total <= capBytes) break
            if (f == keep) continue
            total -= f.length()
            f.delete()
        }
    }

    private fun existing(name: String): File? = listOf("jpg", "webp").map { File(dir, "$name.$it") }.firstOrNull { it.isFile }

    /** Deletes every cached file (and the decoded bitmaps). */
    fun wipe() {
        runCatching { dir.deleteRecursively() }
        mem.evictAll()
    }

    companion object {
        const val DIR_NAME = "work-images"
        const val DEFAULT_CAP_BYTES = 64L * 1024 * 1024
        private const val MAX_BYTES = 8L * 1024 * 1024
        private const val RENDITION_TIMEOUT_S = 35L

        private val mem = object : LruCache<String, Bitmap>(maxOf(1, (Runtime.getRuntime().maxMemory() / 16).toInt())) {
            override fun sizeOf(key: String, value: Bitmap) = value.byteCount
        }

        /** Host forget / token revoke: wipes the cache directory (called from HostStore). */
        fun wipe(context: Context) {
            runCatching { File(context.cacheDir, DIR_NAME).deleteRecursively() }
            mem.evictAll()
        }

        internal fun clearMemory() = mem.evictAll()

        /** The app's cache for [hostId]: pinned client, current address and token from the [hostStore]. */
        fun create(context: Context, hostId: String, clients: HttpClients, hostStore: HostStore) =
            WorkImageCache(File(context.cacheDir, DIR_NAME), hostId, clients, { hostStore.host(hostId)?.endpoint }, { hostStore.token(hostId) })
    }
}
