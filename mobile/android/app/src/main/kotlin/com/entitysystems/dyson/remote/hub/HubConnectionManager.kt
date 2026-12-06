package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.MetaAgentsEvent
import com.entitysystems.dyson.remote.events.PlansEvent
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.net.applyPinning
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.protocol.MetaAgentsDto
import com.entitysystems.dyson.remote.protocol.PlanDto
import com.entitysystems.dyson.remote.protocol.ServerInfo
import com.entitysystems.dyson.remote.protocol.SessionStatusDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.google.gson.JsonElement
import com.google.gson.JsonPrimitive
import com.microsoft.signalr.Action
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
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.rx3.await
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.SerializationException
import kotlinx.serialization.decodeFromString

/** Hub connection state (plan 398, Networking). The last three before Offline block the host (S8) instead of showing a banner. */
sealed interface ConnState {
    data object Idle : ConnState
    data object Connecting : ConnState
    data object Connected : ConnState
    data class Reconnecting(val attempt: Int, val nextInS: Int) : ConnState
    data class Unreachable(val nextInS: Int) : ConnState
    data class RateLimited(val retryInS: Int) : ConnState
    data object Unauthorized : ConnState
    data object IdentityChanged : ConnState
    data class VersionMismatch(val serverApi: Int) : ConnState
    data object Offline : ConnState
}

/** Delays and thresholds; tests shrink them. */
data class HubTiming(
    val stableMs: Long = 60_000, // connected this long resets the backoff
    val quickCloseMs: Long = 1_000, // a close sooner than this after the handshake counts as "quick"
    val graceMs: Long = 5_000, // ON_STOP to stop()
    val rateLimitedMs: Long = 60_000, // used when the 429 carries no readable Retry-After
)

/**
 * The one hub connection for the active host, while the app is in the foreground or held by the connection foreground
 * service ([setHeld], plan 443 B2). The SignalR Java client has no reconnect, so this owns
 * it: a loop starts a fresh HubConnection per attempt (negotiate kept, WebSockets, pinned TLS, Bearer header), waits
 * for it to close, then backs off. [connectedEpoch] increments after every successful (re)connect; a conversation
 * resyncs (Subscribe, GetConversation(sinceTurnId), id-replace) whenever it changes. The token is never logged.
 *
 * [connectivity] is true while the phone has a network; a false-to-true flip skips the current wait.
 *
 * Pushes go to [bus] through [push] (hub/{hostId}, plus session/{id} for per-session events); state changes are
 * published on [Topics.Connection]. There is no callback or SharedFlow for consumers: subscribe to a topic.
 */
class HubConnectionManager(
    private val scope: CoroutineScope,
    private val tokenBlocking: (hostId: String) -> String?,
    private val clearToken: suspend (hostId: String) -> Unit,
    /** True while a ciphertext is stored: a null token then means a transient keystore failure, not "pair again". */
    private val tokenStored: (hostId: String) -> Boolean = { false },
    private val userAgent: String,
    private val apiMajor: Int,
    private val connectivity: StateFlow<Boolean> = MutableStateFlow(true),
    private val backoff: (attempt: Int) -> Long = { Backoff.delayFor(it) },
    private val timing: HubTiming = HubTiming(),
    private val bus: AppEventBus = AppEventBus(),
) {
    private val _state = MutableStateFlow<ConnState>(ConnState.Idle)
    val state: StateFlow<ConnState> = _state.asStateFlow()

    private val _epoch = MutableStateFlow(0)

    /** Increments on every successful (re)connect, after the version double check. */
    val connectedEpoch: StateFlow<Int> = _epoch.asStateFlow()

    private val skip = Channel<Unit>(Channel.CONFLATED)

    @Volatile private var connection: HubConnection? = null
    private var endpoint: HostEndpoint? = null
    private var foreground = false

    /** True while the connection foreground service holds the hub: the loop then outlives ON_STOP. */
    @Volatile private var held = false
    private var blocked = false
    private var loop: Job? = null
    private var graceJob: Job? = null

    /** Bumped whenever the running loop is cancelled; a stale loop must not write state, block or wipe the token. */
    @Volatile private var generation = 0

    init {
        // A network coming back skips the current wait.
        scope.launch { connectivity.drop(1).collect { if (it) skip.trySend(Unit) } }
    }

    /** Sets the active host (null = none). A new or changed endpoint, or a re-pair after a block, restarts the loop. */
    @Synchronized
    fun setEndpoint(ep: HostEndpoint?) {
        if (ep == endpoint && !blocked) return
        generation++
        loop?.cancel()
        loop = null
        endpoint = ep
        blocked = false
        setState(ConnState.Idle)
        reconcile()
    }

    /** ProcessLifecycleOwner ON_START (true) / ON_STOP (false, applied after the grace period). */
    @Synchronized
    fun setForeground(fg: Boolean) {
        graceJob?.cancel()
        graceJob = null
        if (fg) {
            foreground = true
            reconcile()
        } else {
            graceJob = scope.launch {
                delay(timing.graceMs)
                synchronized(this@HubConnectionManager) { foreground = false; reconcile() }
            }
        }
    }

    /** The keeper's hold (D3): keeps the loop running in the background; false lets it stop once the app is not foreground. */
    @Synchronized
    fun setHeld(h: Boolean) {
        if (held == h) return
        held = h
        reconcile()
    }

    /** "Retry now": skips the current wait; also lifts a version block so the next try can succeed after an update. */
    @Synchronized
    fun retryNow() {
        skip.trySend(Unit)
        if (_state.value is ConnState.VersionMismatch) {
            blocked = false
            setState(ConnState.Idle)
            reconcile()
        }
    }

    /** The only writer of [_state]; publishes [ConnectionEvent.HubConnection] when the value changes. Callers hold the lock. */
    private fun setState(s: ConnState) {
        if (_state.value == s) return
        _state.value = s
        bus.publish(Topics.Connection, ConnectionEvent.HubConnection(endpoint?.id, s, _epoch.value))
    }

    private fun reconcile() {
        val ep = endpoint
        if (ep != null && (foreground || held)) {
            if (!blocked && loop?.isActive != true) {
                val gen = generation
                loop = scope.launch { run(ep, gen) }
            }
        } else {
            generation++
            loop?.cancel()
            loop = null
            if (!blocked) setState(ConnState.Idle)
        }
    }

    private fun block(gen: Int, s: ConnState) {
        synchronized(this) {
            if (gen != generation) return
            blocked = true
            setState(s)
        }
    }

    private fun set(gen: Int, s: ConnState) {
        synchronized(this) { if (gen == generation) setState(s) }
    }

    /** Epoch first: a collector that sees Connected must already see the new epoch. */
    private fun markConnected(gen: Int) {
        synchronized(this) {
            if (gen != generation) return
            _epoch.value += 1
            setState(ConnState.Connected)
        }
    }

    private class Attempt {
        val closed = CompletableDeferred<Unit>()
        @Volatile var revoked = false
    }

    private sealed interface Outcome {
        data object Started : Outcome
        data object Pin : Outcome
        data object Unauthorized : Outcome
        data object RateLimited : Outcome
        data object Unreachable : Outcome
    }

    private class NoTokenException(val transient: Boolean) : RuntimeException("no token")

    private suspend fun run(ep: HostEndpoint, gen: Int) {
        var attempt = 0
        var quick = 0
        while (true) {
            if (!connectivity.value) {
                set(gen, ConnState.Offline)
                connectivity.first { it }
                continue
            }
            if (tokenBlocking(ep.id) == null) {
                if (!tokenStored(ep.id)) return block(gen, ConnState.Unauthorized)
                // Ciphertext is still there: the keystore failed transiently. Retry like an unreachable host, never wipe.
                wait(backoff(attempt++)) { set(gen, ConnState.Unreachable(it)) }
                continue
            }
            set(gen, ConnState.Connecting)
            val a = Attempt()
            val conn = build(ep, a)
            connection = conn
            try {
                when (start(conn)) {
                    Outcome.Pin -> return block(gen, ConnState.IdentityChanged)
                    Outcome.Unauthorized -> {
                        if (gen == generation) clearToken(ep.id)
                        return block(gen, ConnState.Unauthorized)
                    }
                    Outcome.RateLimited -> {
                        wait(timing.rateLimitedMs) { set(gen, ConnState.RateLimited(it)) }
                        continue
                    }
                    Outcome.Unreachable -> {
                        val d = backoff(attempt++)
                        wait(d) { set(gen, ConnState.Unreachable(it)) }
                        continue
                    }
                    Outcome.Started -> Unit
                }
                val handshakeAt = System.nanoTime()
                var dropped = false
                // A close while the call is pending never completes it in the Java client: race it with the close.
                val info = coroutineScope {
                    val call = async { invokeRaw("GetServerInfo", emptyArray(), hasResult = true) }
                    select<HubResult<String>> {
                        call.onAwait { it }
                        a.closed.onAwait { HubResult.NotConnected }
                    }.also { call.cancel() }
                }
                when (info) {
                    is HubResult.Ok -> {
                        val api = runCatching { DysonJson.decodeFromString<ServerInfo>(info.value).api }.getOrNull()
                        if (api != null && api != apiMajor) return block(gen, ConnState.VersionMismatch(api))
                    }
                    HubResult.NotConnected -> { // closed right after the handshake (4th connection)
                        dropped = true
                        a.closed.complete(Unit) // the close may have fired before start() completed; do not wait for it
                    }
                    is HubResult.Failed -> Unit // the double check is harmless when it cannot run
                }
                if (!dropped) {
                    skip.tryReceive() // stale skip signals must not cut the next wait
                    markConnected(gen)
                }
                a.closed.await()
                skip.tryReceive()
                if (a.revoked) {
                    if (gen == generation) clearToken(ep.id)
                    return block(gen, ConnState.Unauthorized)
                }
                val livedMs = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - handshakeAt)
                if (livedMs >= timing.stableMs) { attempt = 0; quick = 0 }
                quick = if (livedMs < timing.quickCloseMs) quick + 1 else 0
                if (quick >= 3) attempt = maxOf(attempt, Backoff.STEPS - 1) // stay on the 30 s step
                val d = backoff(attempt++)
                wait(d) { set(gen, ConnState.Reconnecting(attempt, it)) }
            } finally {
                if (connection === conn) connection = null
                withContext(NonCancellable) { withTimeoutOrNull(2_000) { runCatching { conn.stop().await() } } }
            }
        }
    }

    /** Routes one push: the host topic gets everything, the per-session topic gets that session's events. */
    private fun push(hostId: String, e: HubEvent) {
        bus.publish(Topics.hub(hostId), e)
        when (e) {
            is HubEvent.TurnUpserted -> bus.publish(Topics.session(e.sessionId), e)
            is HubEvent.SessionStatus -> bus.publish(Topics.session(e.sessionId), e)
            is HubEvent.MetaAgentsChanged -> bus.publish(Topics.metaAgents(e.sessionId), MetaAgentsEvent.Snapshot(e.sessionId, e.agents))
            is HubEvent.PlansChanged -> bus.publish(Topics.plans(e.workDirectoryId), PlansEvent.Snapshot(e.workDirectoryId, e.plans))
            HubEvent.Revoked -> Unit
        }
    }

    private fun build(ep: HostEndpoint, a: Attempt): HubConnection {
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
                push(ep.id, HubEvent.TurnUpserted(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "SessionStatus",
            Action2<JsonElement, JsonElement> { sid, status ->
                val id = (sid as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<SessionStatusDto>(status) ?: return@Action2
                push(ep.id, HubEvent.SessionStatus(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "MetaAgentsChanged",
            Action2<JsonElement, JsonElement> { sid, agents ->
                val id = (sid as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<MetaAgentsDto>(agents) ?: return@Action2
                push(ep.id, HubEvent.MetaAgentsChanged(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "PlansChanged",
            Action2<JsonElement, JsonElement> { wd, plans ->
                val id = (wd as? JsonPrimitive)?.asString ?: return@Action2
                val dto = decode<List<PlanDto>>(plans) ?: return@Action2
                push(ep.id, HubEvent.PlansChanged(id, dto))
            },
            JsonElement::class.java,
            JsonElement::class.java,
        )
        conn.on(
            "Revoked",
            Action {
                // Mark revoked BEFORE the server's abort arrives so the close does not start a reconnect.
                a.revoked = true
                a.closed.complete(Unit)
                push(ep.id, HubEvent.Revoked)
            },
        )
        conn.onClosed { a.closed.complete(Unit) }
        return conn
    }

    private inline fun <reified T> decode(e: JsonElement?): T? = try {
        DysonJson.decodeFromString<T>(e?.toString() ?: "")
    } catch (_: SerializationException) {
        null
    } catch (_: IllegalArgumentException) {
        null
    }

    private suspend fun start(conn: HubConnection): Outcome = try {
        conn.start().await()
        Outcome.Started
    } catch (e: CancellationException) {
        throw e
    } catch (e: Exception) {
        classify(e)
    }

    private fun classify(t: Throwable): Outcome {
        val chain = generateSequence(t) { it.cause }.toList()
        return when {
            chain.any { it is CertificateException } -> Outcome.Pin // pin mismatch: TLS failed, nothing was sent
            chain.any { it is NoTokenException } ->
                if (chain.filterIsInstance<NoTokenException>().first().transient) Outcome.Unreachable else Outcome.Unauthorized
            else -> when (chain.filterIsInstance<HttpRequestException>().firstOrNull()?.statusCode) {
                401 -> Outcome.Unauthorized // revoked or invalid_token: both wipe the token
                429 -> Outcome.RateLimited // never revoked; the token stays
                else -> Outcome.Unreachable // refused, timeout, 5xx: remote access may be off (C20)
            }
        }
    }

    /** Waits [ms], publishing the remaining whole seconds; "retry now" or a returning network ends it early. */
    private suspend fun wait(ms: Long, publish: (Int) -> Unit) {
        var left = ms
        while (true) {
            publish(((left + 999) / 1000).toInt())
            if (left <= 0) return
            val step = minOf(left, 1_000L)
            if (withTimeoutOrNull(step) { skip.receive() } != null) return
            left -= step
        }
    }

    /**
     * One hub call, arguments positionally (null stays a JSON null in its slot). Expected failures are values:
     * a HubException is [HubResult.Failed], a missing or dying connection is [HubResult.NotConnected].
     * [HubResult.Ok] carries the raw JSON of the result ("" for void methods).
     */
    internal suspend fun invokeRaw(method: String, args: Array<Any?>, hasResult: Boolean): HubResult<String> {
        val conn = connection?.takeIf { it.connectionState == HubConnectionState.CONNECTED } ?: return HubResult.NotConnected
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
}
