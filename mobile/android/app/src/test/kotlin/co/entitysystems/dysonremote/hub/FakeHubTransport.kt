package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.net.HostEndpoint
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Deferred

/**
 * The script shared by every [FakeHubTransport] one manager creates (plan 491): the manager makes a fresh transport per
 * attempt, so start outcomes and call replies live here. No sockets; the policy tests are fast and deterministic.
 */
internal class FakeHubTransports {
    /** Start outcome of each attempt, in order; [defaultOutcome] once the queue is empty. */
    val outcomes = ConcurrentLinkedQueue<StartOutcome>()
    @Volatile var defaultOutcome: StartOutcome = StartOutcome.Started

    /** Reply per hub method; a method without an entry answers `Ok("")`. GetServerInfo answers api 1. */
    val replies = ConcurrentHashMap<String, HubResult<String>>().apply {
        put("GetServerInfo", HubResult.Ok(SERVER_INFO_API_1))
    }

    /** The first invoke closes the connection and fails with NotConnected (the 4th-connection case). */
    @Volatile var closeOnInvoke = false

    /** The connection closes right after the first invoke answers (a quick close after the handshake). */
    @Volatile var closeAfterInvoke = false

    val created = CopyOnWriteArrayList<FakeHubTransport>()
    val last: FakeHubTransport get() = created.last()

    val factory: HubTransportFactory = { ep, onPush -> FakeHubTransport(this, ep, onPush).also { created += it } }

    companion object {
        const val SERVER_INFO_API_1 = """{"id":"x","name":"n","ver":"1","api":1}"""
        const val SERVER_INFO_API_2 = """{"id":"x","name":"n","ver":"9","api":2}"""
    }
}

internal class FakeHubTransport(
    private val script: FakeHubTransports,
    val endpoint: HostEndpoint,
    private val onPush: (HubEvent) -> Unit,
) : HubTransport {
    private val _closed = CompletableDeferred<Unit>()
    override val closed: Deferred<Unit> get() = _closed

    val startCount = AtomicInteger()
    val stopCount = AtomicInteger()
    val invocations = CopyOnWriteArrayList<String>()
    @Volatile private var started = false

    override suspend fun start(): StartOutcome {
        startCount.incrementAndGet()
        val o = script.outcomes.poll() ?: script.defaultOutcome
        started = o == StartOutcome.Started
        return o
    }

    override suspend fun invoke(method: String, args: Array<Any?>, hasResult: Boolean): HubResult<String> {
        if (!started || _closed.isCompleted) return HubResult.NotConnected
        invocations += method
        if (script.closeOnInvoke) {
            _closed.complete(Unit)
            return HubResult.NotConnected
        }
        val r = script.replies[method] ?: HubResult.Ok("")
        if (script.closeAfterInvoke) _closed.complete(Unit)
        return r
    }

    /** A server push. Like the real transport, a Revoked push reaches [onPush] first and completes [closed] after. */
    fun push(e: HubEvent) {
        onPush(e)
        if (e is HubEvent.Revoked) _closed.complete(Unit)
    }

    /** The server (or the socket) ends the connection. */
    fun close() {
        _closed.complete(Unit)
    }

    override suspend fun stop() {
        stopCount.incrementAndGet()
        _closed.complete(Unit)
    }
}
