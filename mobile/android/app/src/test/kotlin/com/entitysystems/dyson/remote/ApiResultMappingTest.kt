package com.entitysystems.dyson.remote

import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.pairing.OkHttpPairingApi
import com.entitysystems.dyson.remote.testing.FakeDysonServer
import com.entitysystems.dyson.remote.testing.FakeDysonServer.Companion.json
import com.entitysystems.dyson.remote.testing.FakeDysonServer.Companion.problem
import kotlinx.coroutines.runBlocking
import mockwebserver3.MockResponse
import okhttp3.Request
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/** ApiResult mapping against the HTTPS fake (pinning is always on). */
class ApiResultMappingTest {
    private val server = FakeDysonServer()
    private val clients = HttpClients("DysonRemote-Android/test", debug = false)
    private val api = OkHttpPairingApi(clients)

    @Before fun start() { server.start() }
    @After fun stop() { server.close() }

    private val ep get() = server.endpoint()

    @Test
    fun okResponsesDecode() = runBlocking {
        assertEquals("Studio PC", (api.info(ep) as ApiResult.Ok).value.name)
        val created = (api.createRequest(ep, "Pixel 9", "1.0.0") as ApiResult.Ok).value
        assertEquals("048213", created.pairingCode)
        assertTrue(server.requests.last().body.contains(""""platform":"android""""))
        assertEquals(ApiResult.Ok(Unit), api.cancel(ep, "t"))
        assertEquals(ApiResult.Ok(Unit), api.deleteMe(ep, FakeDysonServer.TOKEN))
        assertEquals("Bearer ${FakeDysonServer.TOKEN}", server.requests.last().authorization)
        assertEquals("Pixel 9", (api.getMe(ep, FakeDysonServer.TOKEN) as ApiResult.Ok).value.name)
    }

    @Test
    fun badRequestKeepsTheProblem() = runBlocking {
        server.createResponses += problem(400, "invalid_request")
        val r = api.createRequest(ep, "x", "1") as ApiResult.HttpError
        assertEquals(400, r.code)
        assertEquals("invalid_request", r.problem?.title)
    }

    @Test
    fun unauthorizedDistinguishesRevokedFromInvalidToken() = runBlocking {
        server.meResponse = { problem(401, "revoked") }
        assertEquals(ApiResult.Unauthorized(revoked = true), api.getMe(ep, "t"))
        server.meResponse = { problem(401, "invalid_token") }
        assertEquals(ApiResult.Unauthorized(revoked = false), api.getMe(ep, "t"))
    }

    @Test
    fun notFoundOnPoll() = runBlocking {
        assertEquals(ApiResult.NotFound, api.poll(ep, "gone"))
    }

    @Test
    fun rateLimitsNeverMeanUnauthorized() = runBlocking {
        server.createResponses += problem(429, "too_many_pending", retryAfter = 30)
        assertEquals(ApiResult.RateLimited(30, tooManyPending = true), api.createRequest(ep, "x", "1"))
        server.createResponses += problem(429, "rate_limited", retryAfter = 7)
        assertEquals(ApiResult.RateLimited(7, tooManyPending = false), api.createRequest(ep, "x", "1"))
        // Retry-After missing: documented defaults (30 s for too_many_pending, 5 s otherwise).
        server.createResponses += problem(429, "too_many_pending")
        assertEquals(ApiResult.RateLimited(30, true), api.createRequest(ep, "x", "1"))
        server.pollResponses += problem(429, "rate_limited")
        assertEquals(ApiResult.RateLimited(5, false), api.poll(ep, "t"))
        server.meResponse = { problem(429, "rate_limited", retryAfter = 60) }
        assertEquals(ApiResult.RateLimited(60, false), api.getMe(ep, "t"))
    }

    @Test
    fun serverErrorAndMalformedBody() = runBlocking {
        server.createResponses += problem(500, "server_error")
        assertEquals(ApiResult.ServerError, api.createRequest(ep, "x", "1"))
        server.pollResponses += json(200, "not json")
        assertEquals(ApiResult.ServerError, api.poll(ep, "t"))
    }

    @Test
    fun refusedConnectionIsUnreachable() = runBlocking {
        server.stopListener()
        assertEquals(ApiResult.Unreachable, api.info(ep))
    }

    @Test
    fun wrongPinIsPinMismatchAndNothingIsSent() = runBlocking {
        assertEquals(ApiResult.PinMismatch, api.info(server.endpoint(pin = "0".repeat(64))))
        assertTrue(server.requests.isEmpty())
    }

    @Test
    fun probeReturnsTheLeafHashItSaw() = runBlocking {
        val (result, seen) = api.probe("127.0.0.1", server.port)
        assertEquals(server.fingerprint, (result as ApiResult.Ok).value.fingerprint)
        assertEquals(server.fingerprint, seen)
    }

    @Test
    fun otherPathsGoToTheHook() = runBlocking {
        val s = object : FakeDysonServer() {
            override fun dispatchOther(request: mockwebserver3.RecordedRequest): MockResponse? =
                if (request.url.encodedPath == "/hubs/remote/negotiate") problem(401, "invalid_token") else null
        }.start()
        try {
            val ep = s.endpoint()
            val call = clients.forHost(ep.id, ep.fingerprint).newCall(Request.Builder().url(ep.url("hubs", "remote", "negotiate")).build())
            call.execute().use { assertEquals(401, it.code) } // served by the hook
            val unknown = clients.forHost(ep.id, ep.fingerprint).newCall(Request.Builder().url(ep.url("nope")).build())
            unknown.execute().use { assertEquals(404, it.code) } // hook returns null
        } finally {
            s.close()
        }
    }
}
