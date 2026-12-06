package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.net.HostEndpoint
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.take
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeout

internal const val HOST_ID = "host-1"

/** Starts collecting before returning (UNDISPATCHED), so events pushed right after cannot be missed. */
internal fun <T> collectAsync(r: HubRig, block: suspend () -> T): Deferred<T> =
    r.scope.async(start = CoroutineStart.UNDISPATCHED) { block() }

internal suspend fun Flow<HubEvent>.take2(): List<HubEvent> = take(2).toList()

internal fun fixture(name: String): String =
    checkNotNull(HubRig::class.java.classLoader.getResourceAsStream("v1/$name.json")) { "missing fixture $name" }
        .readBytes().decodeToString()

/** A manager wired to a [FakeHubServer] with an in-memory token store and short timings. */
internal class HubRig(
    val server: FakeHubServer,
    pin: String = server.pin,
    token: String? = "tok-secret",
    timing: HubTiming = HubTiming(graceMs = 100),
    val connectivity: MutableStateFlow<Boolean> = MutableStateFlow(true),
    tokenStored: (String) -> Boolean = { false },
) : AutoCloseable {
    val tokens = ConcurrentHashMap<String, String>().apply { if (token != null) put(HOST_ID, token) }
    val cleared = CopyOnWriteArrayList<String>()
    val backoffAttempts = CopyOnWriteArrayList<Int>()
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    val bus = AppEventBus()
    val endpoint = HostEndpoint(HOST_ID, server.host, server.port, pin)

    val manager = HubConnectionManager(
        scope = scope,
        tokenBlocking = { tokens[it] },
        clearToken = { tokens.remove(it); cleared += it },
        tokenStored = tokenStored,
        userAgent = "DysonRemote-Android/test",
        apiMajor = 1,
        connectivity = connectivity,
        backoff = { backoffAttempts += it; 50L },
        timing = timing,
        bus = bus,
    )
    val hub = RemoteHub(manager)

    fun start() {
        manager.setEndpoint(endpoint)
        manager.setForeground(true)
    }

    suspend fun await(timeoutMs: Long = 15_000, predicate: (ConnState) -> Boolean): ConnState =
        try {
            withTimeout(timeoutMs) { manager.state.first(predicate) }
        } catch (e: kotlinx.coroutines.TimeoutCancellationException) {
            throw AssertionError(
                "state=${manager.state.value} negotiates=${server.negotiateCount.get()} upgrades=${server.upgradeCount.get()} " +
                    "invocations=${server.invocations.map { it.target }} backoff=$backoffAttempts",
                e,
            )
        }

    suspend fun connect() = await { it is ConnState.Connected }

    override fun close() {
        scope.cancel()
        server.close()
    }
}
