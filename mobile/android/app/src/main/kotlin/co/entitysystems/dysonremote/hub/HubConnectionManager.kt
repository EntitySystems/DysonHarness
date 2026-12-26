package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.events.AppEventBus
import co.entitysystems.dysonremote.events.ConnectionEvent
import co.entitysystems.dysonremote.events.MetaAgentsEvent
import co.entitysystems.dysonremote.events.PlansEvent
import co.entitysystems.dysonremote.events.Topics
import co.entitysystems.dysonremote.net.HostEndpoint
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.ServerInfo
import java.util.concurrent.TimeUnit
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
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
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
 * it: a loop starts a fresh [HubTransport] per attempt (negotiate kept, WebSockets, pinned TLS, Bearer header in
 * [SignalRTransport]; plan 491 moved the wire there and left the policy here), waits
 * for it to close, then backs off. [connectedEpoch] increments after every successful (re)connect; a conversation
 * resyncs (Subscribe, GetConversation(sinceTurnId), id-replace) whenever it changes. The token is never logged.
 *
 * [connectivity] is true while the phone has a network; a false-to-true flip skips the current wait.
 *
 * Pushes go to [bus] through [push] (hub/{hostId}, plus session/{id} for per-session events; C46 DesktopActive goes to
 * [Topics.desktopActive] straight from the transport); state changes are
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
    /** Makes the transport of one connection attempt; tests script it (plan 491). */
    private val transportFactory: HubTransportFactory = { ep, onPush ->
        SignalRTransport(ep, tokenBlocking, tokenStored, userAgent, onPush) { bus.publish(Topics.desktopActive(ep.id), it) }
    },
) {
    private val _state = MutableStateFlow<ConnState>(ConnState.Idle)
    val state: StateFlow<ConnState> = _state.asStateFlow()

    private val _epoch = MutableStateFlow(0)

    /** Increments on every successful (re)connect, after the version double check. */
    val connectedEpoch: StateFlow<Int> = _epoch.asStateFlow()

    private val skip = Channel<Unit>(Channel.CONFLATED)

    @Volatile private var transport: HubTransport? = null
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

    /** Per-attempt policy state the transport cannot own: set from the Revoked push, read after the transport's close. */
    private class Attempt {
        @Volatile var revoked = false
    }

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
            val t = transportFactory(ep) { e ->
                // Mark revoked BEFORE the transport completes closed (and before the server's abort arrives) so the close does not start a reconnect.
                if (e is HubEvent.Revoked) a.revoked = true
                push(ep.id, e)
            }
            transport = t
            try {
                when (t.start()) {
                    StartOutcome.Pin -> return block(gen, ConnState.IdentityChanged)
                    StartOutcome.Unauthorized -> {
                        if (gen == generation) clearToken(ep.id)
                        return block(gen, ConnState.Unauthorized)
                    }
                    StartOutcome.RateLimited -> {
                        wait(timing.rateLimitedMs) { set(gen, ConnState.RateLimited(it)) }
                        continue
                    }
                    StartOutcome.Unreachable, StartOutcome.TransientNoToken -> {
                        val d = backoff(attempt++)
                        wait(d) { set(gen, ConnState.Unreachable(it)) }
                        continue
                    }
                    StartOutcome.Started -> Unit
                }
                val handshakeAt = System.nanoTime()
                var dropped = false
                // A close while the call is pending never completes it in the Java client: race it with the close.
                val info = coroutineScope {
                    val call = async { t.invoke("GetServerInfo", emptyArray<Any?>(), true) }
                    select<HubResult<String>> {
                        call.onAwait { it }
                        t.closed.onAwait { HubResult.NotConnected }
                    }.also { call.cancel() }
                }
                when (info) {
                    is HubResult.Ok -> {
                        val api = runCatching { DysonJson.decodeFromString<ServerInfo>(info.value).api }.getOrNull()
                        if (api != null && api != apiMajor) return block(gen, ConnState.VersionMismatch(api))
                    }
                    HubResult.NotConnected -> dropped = true // closed right after the handshake (4th connection); the close may have fired before start() completed: do not wait for it
                    is HubResult.Failed -> Unit // the double check is harmless when it cannot run
                }
                if (!dropped) {
                    skip.tryReceive() // stale skip signals must not cut the next wait
                    markConnected(gen)
                    t.closed.await()
                }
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
                if (transport === t) transport = null
                withContext(NonCancellable) { t.stop() }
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
            is HubEvent.MetaHudChanged -> bus.publish(Topics.metaHud(e.sessionId), e)
            HubEvent.Revoked -> Unit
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
    internal suspend fun invokeRaw(method: String, args: Array<Any?>, hasResult: Boolean): HubResult<String> =
        transport?.invoke(method, args, hasResult) ?: HubResult.NotConnected
}
