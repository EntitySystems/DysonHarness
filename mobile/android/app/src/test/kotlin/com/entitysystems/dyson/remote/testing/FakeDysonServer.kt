package com.entitysystems.dyson.remote.testing

import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.net.sha256Hex
import java.net.InetAddress
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.CopyOnWriteArrayList
import mockwebserver3.Dispatcher
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import mockwebserver3.RecordedRequest
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate

/** One request the fake saw (path without query). */
data class SeenRequest(val method: String, val path: String, val authorization: String?, val body: String)

/**
 * Fake Dyson desktop over HTTPS with an in-test self-signed certificate, so pinning is always exercised.
 * REST sequences are programmable queues; every body omits null fields like the real server.
 * Extension point for the hub (plan 398, A5): override [dispatchOther] to serve /hubs/remote (negotiate, WebSocket
 * upgrade via MockResponse.Builder.webSocketUpgrade) and any other path; return null for 404.
 */
open class FakeDysonServer : AutoCloseable {
    val certificate: HeldCertificate = HeldCertificate.Builder().commonName("dyson-test").ecdsa256().build()

    /** The pin a client must hold for this server (lowercase hex SHA-256 of the leaf DER). */
    val fingerprint: String = sha256Hex(certificate.certificate.encoded)

    private val server = MockWebServer()
    val requests = CopyOnWriteArrayList<SeenRequest>()

    var infoBody: String = """{"id":"$HOST_ID","name":"Studio PC","ver":"2.14.0","api":1,"fingerprint":"$fingerprint"}"""
    var infoResponse: () -> MockResponse = { json(200, infoBody) }

    /** Responses for POST /auth/requests, consumed in order; when empty the default 201 is served. */
    val createResponses = ConcurrentLinkedQueue<MockResponse>()

    /** Responses for GET /auth/requests/{id}, consumed in order; when empty the server answers 404 (ended). */
    val pollResponses = ConcurrentLinkedQueue<MockResponse>()
    var cancelResponse: () -> MockResponse = { MockResponse.Builder().code(204).build() }
    var meResponse: () -> MockResponse = {
        json(200, """{"deviceId":"5e0b6a1c-3f42-4d7a-8c19-b2e4f7a96d03","name":"Pixel 9","platform":"android","createdUtc":"2026-11-29T09:41:07.3185264Z"}""")
    }
    var deleteMeResponse: () -> MockResponse = { MockResponse.Builder().code(204).build() }

    /** Captured at start so it stays valid after [stopListener]. */
    var port: Int = 0
        private set

    /** Pinned endpoint for this server. */
    fun endpoint(id: String = HOST_ID, pin: String = fingerprint) = HostEndpoint(id, "127.0.0.1", port, pin)

    fun start(): FakeDysonServer {
        val tls = HandshakeCertificates.Builder().heldCertificate(certificate).build()
        server.useHttps(tls.sslSocketFactory())
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse = handle(request)
        }
        server.start(InetAddress.getByName("127.0.0.1"), 0)
        port = server.port
        return this
    }

    /** Stops listening but keeps [port], so the next connection is refused (remote access off, C20). */
    fun stopListener() = server.close()

    override fun close() = runCatching { server.close() }.let { }

    /** Hook for everything the REST part does not serve. */
    open fun dispatchOther(request: RecordedRequest): MockResponse? = null

    private fun handle(request: RecordedRequest): MockResponse {
        val path = request.url.encodedPath
        val method = "${request.method}"
        requests += SeenRequest(method, path, request.headers["Authorization"], request.body?.utf8().orEmpty())
        return when {
            path == "/api/remote/info" && method == "GET" -> infoResponse()
            path == "/api/remote/auth/requests" && method == "POST" -> createResponses.poll() ?: json(201, CREATED_BODY)
            path.startsWith("/api/remote/auth/requests/") && method == "GET" -> pollResponses.poll() ?: problem(404, "not_found")
            path.startsWith("/api/remote/auth/requests/") && method == "DELETE" -> cancelResponse()
            path == "/api/remote/me" && method == "GET" -> meResponse()
            path == "/api/remote/me" && method == "DELETE" -> deleteMeResponse()
            else -> dispatchOther(request) ?: problem(404, "not_found")
        }
    }

    companion object {
        const val HOST_ID = "7c1f2a4e-9b3d-4e58-a1c6-2d8f5b0e3a97"
        const val TICKET_ID = "q7Zk3vR1xT9mW2pL5cN8bH4dJ6fG0sA_yU-eIoXtVrE"
        const val CREATED_BODY = """{"ticketId":"$TICKET_ID","pairingCode":"048213","pollAfterMs":2000,"expiresInMs":300000}"""
        const val TOKEN = "dyson1.AAAAAAAAAAAAAAAAAAAAAA.BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"

        fun json(code: Int, body: String, vararg headers: Pair<String, String>): MockResponse =
            MockResponse.Builder().code(code).addHeader("Content-Type", "application/json").apply {
                headers.forEach { (k, v) -> addHeader(k, v) }
            }.body(body).build()

        fun problem(code: Int, title: String, retryAfter: Int? = null): MockResponse =
            MockResponse.Builder().code(code).addHeader("Content-Type", "application/problem+json").apply {
                retryAfter?.let { addHeader("Retry-After", it.toString()) }
            }.body("""{"title":"$title","status":$code}""").build()

        fun poll(status: String, token: String? = null, deviceId: String? = null, retryAfterMs: Long? = null): MockResponse {
            val fields = listOfNotNull(
                """"status":"$status"""",
                retryAfterMs?.let { """"retryAfterMs":$it""" },
                token?.let { """"token":"$it"""" },
                deviceId?.let { """"deviceId":"$it"""" },
            )
            return json(200, "{" + fields.joinToString(",") + "}")
        }
    }
}
