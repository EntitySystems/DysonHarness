package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.net.HostEndpoint
import co.entitysystems.dysonremote.net.applyPinning
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.MetaAgentsDto
import co.entitysystems.dysonremote.protocol.MetaHudDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.protocol.SessionStatusDto
import co.entitysystems.dysonremote.protocol.TurnDto
import com.google.gson.JsonElement
import com.google.gson.JsonNull
import com.google.gson.JsonPrimitive
import com.microsoft.signalr.Action
import com.microsoft.signalr.Action1
import com.microsoft.signalr.Action2
import com.microsoft.signalr.HttpRequestException
import com.microsoft.signalr.HubConnection
import com.microsoft.signalr.HubConnectionBuilder
import com.microsoft.signalr.HubConnectionState
import com.microsoft.signalr.HubException
import com.microsoft.signalr.TransportEnum
import io.reactivex.rxjava3.core.Single
import java.security.cert.CertificateException
import java.util.concurrent.TimeUnit
import kotlin.coroutines.cancellation.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.rx3.await
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.SerializationException
import kotlinx.serialization.decodeFromString

/**
 * The SignalR Java client behind [HubTransport] (plan 491): negotiate kept, WebSockets, pinned TLS, Bearer header.
 * One instance is one connection attempt; the Java client has no reconnect, so [HubConnectionManager] makes a fresh one per try.
 * Decoded pushes go to [onPush]; the token is never logged.
 */
class SignalRTransport(
    private val ep: HostEndpoint,
    private val tokenBlocking: (hostId: String) -> String?,
    private val tokenStored: (hostId: String) -> Boolean,
    private val userAgent: String,
    private val onPush: (HubEvent) -> Unit,
    /** C46 `DesktopActive(bool)`: host-wide presence, not a [HubEvent] (no session, never routed to the hub topic). */
    private val onDesktopActive: (Boolean) -> Unit = {},
) : HubTransport {
    private val _closed = CompletableDeferred<Unit>()
    override val closed: Deferred<Unit> get() = _closed

    private class NoTokenException(val transient: Boolean) : RuntimeException("no token")

    private val conn: HubConnection = build()

    override suspend fun start(): StartOutcome = try {
        conn.start().await()
        StartOutcome.Started
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        classify(e)
    }

    /**
     * One hub call, arguments positionally (null stays a JSON null in its slot). Expected failures are values:
     * a HubException is [HubResult.Failed], a missing or dying connection is [HubResult.NotConnected].
     * [HubResult.Ok] carries the raw JSON of the result ("" for void methods).
     */
    override suspend fun invoke(method: String, args: Array<Any?>, hasResult: Boolean): HubResult<String> {
        if (conn.connectionState != HubConnectionState.CONNECTED) return HubResult.NotConnected
        return try {
            if (hasResult) {
                HubResult.Ok(conn.invoke(JsonElement::class.java, method, *args).await().toString())
            } else {
                conn.invoke(method, *args).await()
                HubResult.Ok("")
            }
        } catch (e: CancellationException) {
            // SignalR cancels a pending call with its own CancellationException when the connection closes cleanly:
            // that is a dying connection, not our cancellation. Only a cancelled caller rethrows.
            currentCoroutineContext().ensureActive()
            HubResult.NotConnected
        } catch (e: HubException) {
            HubResult.Failed(e.message ?: "hub_error")
        } catch (_: Exception) {
            HubResult.NotConnected // not connected, or the socket died mid-call
        }
    }

    override suspend fun stop() {
        withTimeoutOrNull(2_000) { runCatching { conn.stop().await() } }
    }

    private fun build(): HubConnection {
        val conn = HubConnectionBuilder.create(ep.url("hubs", "remote").toString())
            .withTransport(TransportEnum.WEBSOCKETS)
            .withAccessTokenProvider(
                Single.defer<String> { tokenBlocking(ep.id)?.let { Single.just(it) } ?: Single.error(NoTokenException(tokenStored(ep.id))) },
            )
            .withHeaders(mapOf("User-Agent" to userAgent))
            .setHttpClientBuilderCallback { b ->
                b.connectTimeout(3, TimeUnit.SECONDS)
                applyPinning(b, ep.fingerprint)
            }
            .build()
        conn.on(
            "TurnUpserted",
            Action2<JsonElement, JsonElement> { sid, turn ->
                val id = (sid as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<TurnDto>(turn) ?: return@Action2
                onPush(HubEvent.TurnUpserted(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "SessionStatus",
            Action2<JsonElement, JsonElement> { sid, status ->
                val id = (sid as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<SessionStatusDto>(status) ?: return@Action2
                onPush(HubEvent.SessionStatus(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "MetaAgentsChanged",
            Action2<JsonElement, JsonElement> { sid, agents ->
                val id = (sid as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<MetaAgentsDto>(agents) ?: return@Action2
                onPush(HubEvent.MetaAgentsChanged(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "PlansChanged",
            Action2<JsonElement, JsonElement> { wd, plans ->
                val id = (wd as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<List<PlanDto>>(plans) ?: return@Action2
                onPush(HubEvent.PlansChanged(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "MetaHudChanged",
            Action2<JsonElement, JsonElement> { sid, hud ->
                val id = (sid as? JsonPrimitive)?.asString ?: return@Action2
                // A null payload is the cleared HUD (C45); a malformed one is dropped like any other push.
                val dto = if (hud == null || hud is JsonNull) null else decode<MetaHudDto>(hud) ?: return@Action2
                onPush(HubEvent.MetaHudChanged(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "DesktopActive",
            Action1<JsonElement> { a -> (a as? JsonPrimitive)?.takeIf { it.isBoolean }?.let { onDesktopActive(it.asBoolean) } },
            JsonElement::class.java,
        )
        conn.on(
            "Revoked",
            Action {
                // onPush first (the manager marks the attempt revoked), THEN closed: BEFORE the server's abort arrives,
                // so the close does not start a reconnect.
                onPush(HubEvent.Revoked)
                _closed.complete(Unit)
            },
        )
        conn.onClosed { _closed.complete(Unit) }
        return conn
    }

    private inline fun <reified T> decode(e: JsonElement?): T? = try {
        DysonJson.decodeFromString<T>(e?.toString() ?: "")
    } catch (_: SerializationException) {
        null
    } catch (_: IllegalArgumentException) {
        null
    }

    private fun classify(t: Throwable): StartOutcome {
        val chain = generateSequence(t) { it.cause }.toList()
        return when {
            chain.any { it is CertificateException } -> StartOutcome.Pin // pin mismatch: TLS failed, nothing was sent
            chain.any { it is NoTokenException } ->
                if (chain.filterIsInstance<NoTokenException>().first().transient) StartOutcome.TransientNoToken else StartOutcome.Unauthorized
            else -> when (chain.filterIsInstance<HttpRequestException>().firstOrNull()?.statusCode) {
                401 -> StartOutcome.Unauthorized // revoked or invalid_token: both wipe the token
                429 -> StartOutcome.RateLimited // never revoked; the token stays
                else -> StartOutcome.Unreachable // refused, timeout, 5xx: remote access may be off (C20)
            }
        }
    }
}
