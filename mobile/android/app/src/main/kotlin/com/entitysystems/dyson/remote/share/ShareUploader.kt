package com.entitysystems.dyson.remote.share

import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.pairing.execute
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.storage.HostStore
import com.entitysystems.dyson.remote.storage.PairedHost
import java.io.File
import java.util.concurrent.TimeUnit
import kotlinx.serialization.Serializable
import kotlinx.serialization.decodeFromString
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.Request
import okhttp3.RequestBody
import okio.BufferedSink
import okio.source

/** 201 body of POST /api/remote/uploads (C-SHARE). */
@Serializable
data class UploadedFile(val uploadId: String, val fileName: String? = null, val size: Long = 0)

/** One streaming upload; the seam the ViewModel tests fake. Failures are [ApiResult] values (404 = old desktop, 413, 429, 401). */
interface ShareUpload {
    suspend fun upload(host: PairedHost, file: File, name: String, onProgress: (sent: Long) -> Unit): ApiResult<UploadedFile>
}

/** POST /api/remote/uploads?fileName=...: raw bytes streamed from [file], bearer token, pinned client. */
class ShareUploader(private val clients: HttpClients, private val hostStore: HostStore) : ShareUpload {
    override suspend fun upload(host: PairedHost, file: File, name: String, onProgress: (Long) -> Unit): ApiResult<UploadedFile> {
        val token = hostStore.token(host.id) ?: return ApiResult.Unauthorized(revoked = false)
        // The desktop reads the whole body before it answers: allow a long wait for the response.
        val client = clients.forHost(host.id, host.fingerprint).newBuilder().readTimeout(120, TimeUnit.SECONDS).build()
        return client.execute(
            {
                val url = host.endpoint.url("api", "remote", "uploads").newBuilder().addQueryParameter("fileName", name).build()
                Request.Builder().url(url).header("Authorization", "Bearer $token").post(FileBody(file, onProgress)).build()
            },
        ) { DysonJson.decodeFromString<UploadedFile>(it) }
    }
}

/** Streams [file] with a known length (no chunked encoding). [onProgress] gets the bytes written so far (restarts on an OkHttp retry). */
internal class FileBody(private val file: File, private val onProgress: (Long) -> Unit) : RequestBody() {
    override fun contentType() = "application/octet-stream".toMediaType()
    override fun contentLength() = file.length()
    override fun writeTo(sink: BufferedSink) {
        file.source().use { src ->
            var total = 0L
            while (true) {
                val n = src.read(sink.buffer, 8192)
                if (n < 0) break
                total += n
                sink.emitCompleteSegments()
                onProgress(total)
            }
        }
    }
}
