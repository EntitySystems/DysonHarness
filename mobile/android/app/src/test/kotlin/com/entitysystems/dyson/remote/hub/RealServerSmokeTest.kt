package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.pairing.OkHttpPairingApi
import java.io.File
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test

/**
 * Gated against a real desktop (plan 398, A5 acceptance). Skipped unless DYSON_REAL_HOST, DYSON_REAL_PORT,
 * DYSON_REAL_FP and DYSON_REAL_TOKEN are set (environment or -D system property). A second test needs
 * DYSON_REAL_REVOKED_TOKEN; the pairing helper needs DYSON_REAL_TOKEN_OUT instead of a token. Tokens are never printed.
 */
class RealServerSmokeTest {
    private fun env(name: String): String? = System.getProperty(name) ?: System.getenv(name)

    private class Rig(val host: String, val port: Int, val fp: String, token: String) {
        val tokens = ConcurrentHashMap<String, String>().apply { put("real", token) }
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val manager = HubConnectionManager(
            scope = scope,
            tokenBlocking = { tokens[it] },
            clearToken = { tokens.remove(it) },
            userAgent = "DysonRemote-Android/smoke",
            apiMajor = 1,
            timing = HubTiming(graceMs = 100),
        )
        val hub = RemoteHub(manager)
        fun start() {
            manager.setEndpoint(HostEndpoint("real", host, port, fp))
            manager.setForeground(true)
        }
    }

    private fun rig(tokenVar: String): Rig? {
        val host = env("DYSON_REAL_HOST")
        val port = env("DYSON_REAL_PORT")?.toIntOrNull()
        val fp = env("DYSON_REAL_FP")
        val token = env(tokenVar)
        assumeTrue("real-server env not set", host != null && port != null && fp != null && token != null)
        return Rig(host!!, port!!, fp!!, token!!)
    }

    @Test
    fun connectsAndListsWorkDirectories() = runBlocking {
        val r = rig("DYSON_REAL_TOKEN") ?: return@runBlocking
        try {
            r.start()
            withTimeout(20_000) { r.manager.state.first { it is ConnState.Connected || it.blockReason() != null } }
            assertEquals(ConnState.Connected, r.manager.state.value)
            val info = r.hub.getServerInfo()
            assertTrue(info.toString(), info is HubResult.Ok)
            assertEquals(1, (info as HubResult.Ok).value.api)
            val dirs = r.hub.listWorkDirectories()
            assertTrue(dirs.toString(), dirs is HubResult.Ok)
        } finally {
            r.scope.cancel()
        }
    }

    @Test
    fun revokedTokenGetsUnauthorizedFromNegotiate() = runBlocking {
        val r = rig("DYSON_REAL_REVOKED_TOKEN") ?: return@runBlocking
        try {
            r.start()
            withTimeout(20_000) { r.manager.state.first { it == ConnState.Unauthorized } }
            assertTrue(r.tokens.isEmpty()) // wiped
        } finally {
            r.scope.cancel()
        }
    }

    /**
     * Full REST pairing against a real desktop so a human can approve it: prints the pairing code, polls until accepted,
     * prints only "token acquired" and writes the token to the file named by DYSON_REAL_TOKEN_OUT. Needs DYSON_REAL_HOST,
     * DYSON_REAL_PORT, DYSON_REAL_FP and DYSON_REAL_TOKEN_OUT.
     */
    @Test
    fun pairingHelper() = runBlocking {
        val host = env("DYSON_REAL_HOST")
        val port = env("DYSON_REAL_PORT")?.toIntOrNull()
        val fp = env("DYSON_REAL_FP")
        val out = env("DYSON_REAL_TOKEN_OUT")
        assumeTrue("pairing env not set", host != null && port != null && fp != null && out != null)
        val api = OkHttpPairingApi(HttpClients("DysonRemote-Android/smoke", debug = false))
        val ep = HostEndpoint("real", host!!, port!!, fp!!)
        val created = api.createRequest(ep, "Dyson smoke test", "smoke")
        assertTrue(created.toString(), created is ApiResult.Ok)
        val ticket = (created as ApiResult.Ok).value
        println("PAIRING CODE: ${ticket.pairingCode} (approve on the desktop within ${ticket.expiresInMs / 1000} s)")
        withTimeout(ticket.expiresInMs + 5_000) {
            while (true) {
                delay(ticket.pollAfterMs.coerceAtLeast(1_000))
                when (val p = api.poll(ep, ticket.ticketId)) {
                    is ApiResult.Ok -> when (p.value.status) {
                        "accepted" -> {
                            File(out!!).writeText(checkNotNull(p.value.token))
                            println("token acquired")
                            return@withTimeout
                        }
                        "pending" -> Unit
                        else -> throw AssertionError("pairing ended: ${p.value.status}")
                    }
                    is ApiResult.RateLimited -> delay(p.retryAfterS * 1000L)
                    else -> throw AssertionError("poll failed: ${p::class.simpleName}")
                }
            }
        }
    }
}
