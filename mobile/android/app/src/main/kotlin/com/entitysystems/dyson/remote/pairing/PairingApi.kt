package com.entitysystems.dyson.remote.pairing

import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.net.mapFailure
import com.entitysystems.dyson.remote.net.mapResponse
import com.entitysystems.dyson.remote.protocol.AuthPoll
import com.entitysystems.dyson.remote.protocol.AuthRequestBody
import com.entitysystems.dyson.remote.protocol.AuthRequestCreated
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.protocol.InfoDto
import com.entitysystems.dyson.remote.protocol.MeDto
import java.io.IOException
import kotlin.coroutines.resume
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.encodeToString
import okhttp3.Call
import okhttp3.Callback
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response

/** The six REST calls (C3-C7, C17). All through pinned clients; failures are [ApiResult] values. */
interface PairingApi {
    /** GET /info through the pinned client of [ep]. */
    suspend fun info(ep: HostEndpoint): ApiResult<InfoDto>

    /** GET /info through a capture-only client; also returns the leaf DER hash the server presented (manual entry, TOFU). */
    suspend fun probe(address: String, port: Int): Pair<ApiResult<InfoDto>, String?>

    suspend fun createRequest(ep: HostEndpoint, deviceName: String, appVersion: String): ApiResult<AuthRequestCreated>
    suspend fun poll(ep: HostEndpoint, ticketId: String): ApiResult<AuthPoll>
    suspend fun cancel(ep: HostEndpoint, ticketId: String): ApiResult<Unit>
    suspend fun getMe(ep: HostEndpoint, token: String): ApiResult<MeDto>
    suspend fun deleteMe(ep: HostEndpoint, token: String): ApiResult<Unit>
}

class OkHttpPairingApi(private val clients: HttpClients) : PairingApi {
    private fun client(ep: HostEndpoint) = clients.forHost(ep.id, ep.fingerprint)
    private val json = "application/json".toMediaType()

    override suspend fun info(ep: HostEndpoint) =
        client(ep).execute({ Request.Builder().url(ep.url("api", "remote", "info")).build() }) { DysonJson.decodeFromString<InfoDto>(it) }

    override suspend fun probe(address: String, port: Int): Pair<ApiResult<InfoDto>, String?> {
        val (client, capture) = clients.capturing()
        val ep = HostEndpoint("", address, port, "")
        val result = client.execute({ Request.Builder().url(ep.url("api", "remote", "info")).build() }) { DysonJson.decodeFromString<InfoDto>(it) }
        return result to capture.leafHash
    }

    override suspend fun createRequest(ep: HostEndpoint, deviceName: String, appVersion: String) =
        client(ep).execute(
            {
                Request.Builder().url(ep.url("api", "remote", "auth", "requests"))
                    .post(DysonJson.encodeToString(AuthRequestBody(deviceName = deviceName, appVersion = appVersion)).toRequestBody(json))
                    .build()
            },
        ) { DysonJson.decodeFromString<AuthRequestCreated>(it) }

    override suspend fun poll(ep: HostEndpoint, ticketId: String) =
        client(ep).execute({ Request.Builder().url(ep.url("api", "remote", "auth", "requests", ticketId)).build() }) { DysonJson.decodeFromString<AuthPoll>(it) }

    override suspend fun cancel(ep: HostEndpoint, ticketId: String) =
        client(ep).execute({ Request.Builder().url(ep.url("api", "remote", "auth", "requests", ticketId)).delete().build() }) { }

    override suspend fun getMe(ep: HostEndpoint, token: String) =
        client(ep).execute({ Request.Builder().url(ep.url("api", "remote", "me")).header("Authorization", "Bearer $token").build() }) {
            DysonJson.decodeFromString<MeDto>(it)
        }

    override suspend fun deleteMe(ep: HostEndpoint, token: String) =
        client(ep).execute({ Request.Builder().url(ep.url("api", "remote", "me")).header("Authorization", "Bearer $token").delete().build() }) { }
}

/**
 * Runs the request built by [request] and maps the outcome; cancels the call when the coroutine is cancelled.
 * Building throws IllegalArgumentException for a host or header OkHttp rejects: that is Unreachable, not a crash.
 */
internal suspend fun <T> OkHttpClient.execute(request: () -> Request, decode: (String) -> T): ApiResult<T> {
    val built = try {
        request()
    } catch (_: IllegalArgumentException) {
        return ApiResult.Unreachable
    }
    return suspendCancellableCoroutine { cont ->
        val call = newCall(built)
        cont.invokeOnCancellation { call.cancel() }
        call.enqueue(object : Callback {
            override fun onFailure(call: Call, e: IOException) {
                if (cont.isActive) cont.resume(mapFailure(e))
            }

            override fun onResponse(call: Call, response: Response) {
                val result = try {
                    response.use { mapResponse(it.code, it.header("Retry-After"), it.body.string(), decode) }
                } catch (e: IOException) {
                    mapFailure(e)
                }
                if (cont.isActive) cont.resume(result)
            }
        })
    }
}
