package com.entitysystems.dyson.remote.hub

import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import mockwebserver3.Dispatcher
import mockwebserver3.MockResponse
import mockwebserver3.MockWebServer
import mockwebserver3.RecordedRequest
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate

/** One hub invocation the server received (SignalR JSON protocol type 1). [args] is the raw JSON arguments array. */
data class Invocation(val invocationId: String?, val target: String, val args: JsonArray)

/** What the fake answers an invocation with. */
sealed interface Reply {
    data class Result(val json: String?) : Reply // null = completion without a result (void methods)
    data class Error(val message: String) : Reply // a HubException text
}

/**
 * SignalR hub over HTTPS + WebSocket for tests (mockwebserver3 + an in-test HeldCertificate), speaking the JSON hub
 * protocol: handshake `{"protocol":"json","version":1}\u001e` is answered `{}\u001e`, invocations are recorded and
 * completed (type 3) from [replies], and events (type 1), ping (6) and close (7) can be pushed. Self-contained.
 */
class FakeHubServer : AutoCloseable {
    private val held = HeldCertificate.Builder().commonName("localhost").addSubjectAlternativeName("localhost").build()
    private val tls = HandshakeCertificates.Builder().heldCertificate(held).build()
    private val server = MockWebServer().apply { useHttps(tls.sslSocketFactory()) }

    /** Lowercase hex SHA-256 of the leaf DER: the pin. */
    val pin: String = java.security.MessageDigest.getInstance("SHA-256").digest(held.certificate.encoded)
        .joinToString("") { "%02x".format(it) }
    // Bound to IPv4 loopback only: with the name "localhost" OkHttp also tries ::1 (refused) and reports that error, hiding a TLS failure.
    val host = "127.0.0.1"
    val port: Int get() = server.port

    /** Every HTTP request the dispatcher saw (negotiate and upgrade); a failed TLS handshake adds nothing. */
    val requests = CopyOnWriteArrayList<RecordedRequest>()
    val invocations = CopyOnWriteArrayList<Invocation>()
    val negotiateCount = AtomicInteger()
    val upgradeCount = AtomicInteger()

    /** Negotiate answer: null = success, otherwise this response. Set before the client connects. */
    @Volatile var negotiateOverride: MockResponse? = null

    /** Per-method answers; a method without an entry gets [defaultReply]. Called on the server's thread. */
    val replies = java.util.concurrent.ConcurrentHashMap<String, (JsonArray) -> Reply>()
    @Volatile var defaultReply: Reply = Reply.Result(null)

    /** Close the socket right after the handshake reply (what the server does for a 4th connection). */
    @Volatile var closeAfterHandshake = false

    /** Close the socket on the first invocation, leaving it pending (a close while a call is in flight). */
    @Volatile var closeOnInvocation = false

    private val sockets = CopyOnWriteArrayList<WebSocket>()
    val socketCount: Int get() = sockets.size
    private val latest: WebSocket? get() = sockets.lastOrNull()

    init {
        replies["GetServerInfo"] = { Reply.Result("""{"id":"7c1f2a4e-9b3d-4e58-a1c6-2d8f5b0e3a97","name":"Studio PC","ver":"2.14.0","api":1}""") }
        server.dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                requests += request
                val path = request.url.encodedPath
                return when {
                    request.method == "POST" && path == "/hubs/remote/negotiate" -> {
                        negotiateCount.incrementAndGet()
                        negotiateOverride ?: MockResponse.Builder()
                            .addHeader("Content-Type", "application/json")
                            .body(
                                """{"connectionId":"cid","connectionToken":"ctoken","negotiateVersion":1,""" +
                                    """"availableTransports":[{"transport":"WebSockets","transferFormats":["Text","Binary"]}]}""",
                            )
                            .build()
                    }
                    request.method == "GET" && path == "/hubs/remote" -> {
                        upgradeCount.incrementAndGet()
                        MockResponse.Builder().webSocketUpgrade(listener).build()
                    }
                    else -> MockResponse.Builder().code(404).build()
                }
            }
        }
        server.start(java.net.InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), 0)
    }

    private val listener = object : WebSocketListener() {
        private val handshaken: MutableSet<WebSocket> = java.util.Collections.newSetFromMap(ConcurrentHashMap())

        override fun onOpen(webSocket: WebSocket, response: Response) {
            sockets += webSocket
        }

        // The SignalR Java client sends every frame as a binary WebSocket message.
        override fun onMessage(webSocket: WebSocket, bytes: okio.ByteString) = onMessage(webSocket, bytes.utf8())

        override fun onMessage(webSocket: WebSocket, text: String) {
            for (frame in text.split('\u001e').filter { it.isNotBlank() }) {
                if (handshaken.add(webSocket)) { // first frame: {"protocol":"json","version":1}
                    webSocket.send("{}\u001e")
                    if (closeAfterHandshake) webSocket.close(1000, "closed")
                    continue
                }
                val msg = kotlinx.serialization.json.Json.parseToJsonElement(frame).jsonObject
                if (msg["type"]?.jsonPrimitive?.int != 1) continue // pings (6) and the like
                val id = msg["invocationId"]?.jsonPrimitive?.content
                val target = msg["target"]!!.jsonPrimitive.content
                val args = msg["arguments"]?.jsonArray ?: JsonArray(emptyList())
                invocations += Invocation(id, target, args)
                if (closeOnInvocation) { webSocket.close(1000, "closed"); continue }
                if (id == null) continue
                val completion = when (val r = (replies[target]?.invoke(args) ?: defaultReply)) {
                    is Reply.Result -> JsonObject(
                        buildMap {
                            put("type", JsonPrimitive(3))
                            put("invocationId", JsonPrimitive(id))
                            if (r.json != null) put("result", kotlinx.serialization.json.Json.parseToJsonElement(r.json))
                        },
                    )
                    is Reply.Error -> JsonObject(
                        mapOf("type" to JsonPrimitive(3), "invocationId" to JsonPrimitive(id), "error" to JsonPrimitive(r.message)),
                    )
                }
                webSocket.send("$completion\u001e")
            }
        }
    }

    /** Pushes a server-to-client event (type 1, no invocationId). [argsJson] is a JSON array, e.g. a hub-event fixture. */
    fun push(target: String, argsJson: String = "[]") {
        sendFrame(JsonObject(mapOf("type" to JsonPrimitive(1), "target" to JsonPrimitive(target), "arguments" to kotlinx.serialization.json.Json.parseToJsonElement(argsJson))))
    }

    fun ping() = sendFrame(JsonObject(mapOf("type" to JsonPrimitive(6))))

    /** Hub close message (type 7), then a normal socket close. */
    fun closeGracefully() {
        sendFrame(JsonObject(mapOf("type" to JsonPrimitive(7))))
        latest?.close(1000, "bye")
    }

    /** Drops the socket without a close handshake, like the server's Context.Abort(). */
    fun abort() {
        latest?.close(1001, "abort") // a server-side RealWebSocket has no call to cancel()
    }

    private fun sendFrame(obj: JsonElement) {
        checkNotNull(latest) { "no websocket" }.send("$obj\u001e")
    }

    /** Stops the listener: later connects are refused. */
    fun stop() = server.close()

    override fun close() = runCatching { server.close() }.let { }

    companion object {
        fun problem(code: Int, title: String, retryAfter: Int? = null): MockResponse = MockResponse.Builder()
            .code(code)
            .addHeader("Content-Type", "application/problem+json")
            .apply { if (retryAfter != null) addHeader("Retry-After", retryAfter) }
            .body("""{"type":"about:blank","title":"$title","status":$code,"detail":"x"}""")
            .build()
    }
}
