package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.events.AppEventBus
import co.entitysystems.dysonremote.events.MetaAgentsEvent
import co.entitysystems.dysonremote.events.PlansEvent
import co.entitysystems.dysonremote.events.Topics
import co.entitysystems.dysonremote.net.HostEndpoint
import co.entitysystems.dysonremote.protocol.MetaAgentsDto
import co.entitysystems.dysonremote.protocol.PlanDto
import co.entitysystems.dysonremote.protocol.SessionStatusDto
import co.entitysystems.dysonremote.protocol.TurnDto
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CopyOnWriteArrayList
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.take
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * The manager's policy over a scripted [FakeHubTransport] (plan 491): no sockets, so it is fast and deterministic.
 * [HubConnectionManagerTest] stays the integration proof of [SignalRTransport] over a real SignalR server.
 */
class HubConnectionManagerPolicyTest {
    private class PolicyRig(
        token: String? = "tok-secret",
        timing: HubTiming = HubTiming(graceMs = 100, rateLimitedMs = 5_000),
    ) : AutoCloseable {
        val script = FakeHubTransports()
        val tokens = ConcurrentHashMap<String, String>().apply { if (token != null) put(HOST_ID, token) }
        val cleared = CopyOnWriteArrayList<String>()
        val backoffAttempts = CopyOnWriteArrayList<Int>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val bus = AppEventBus()
        val endpoint = HostEndpoint(HOST_ID, "127.0.0.1", 1, "0".repeat(64))

        val manager = HubConnectionManager(
            scope = scope,
            tokenBlocking = { tokens[it] },
            clearToken = { tokens.remove(it); cleared += it },
            userAgent = "DysonRemote-Android/test",
            apiMajor = 1,
            backoff = { backoffAttempts += it; 20L },
            timing = timing,
            bus = bus,
            transportFactory = script.factory,
        )

        fun start() {
            manager.setEndpoint(endpoint)
            manager.setForeground(true)
        }

        suspend fun await(timeoutMs: Long = 10_000, predicate: (ConnState) -> Boolean): ConnState =
            try {
                withTimeout(timeoutMs) { manager.state.first(predicate) }
            } catch (e: kotlinx.coroutines.TimeoutCancellationException) {
                throw AssertionError("state=${manager.state.value} created=${script.created.size} backoff=$backoffAttempts", e)
            }

        suspend fun connect() = await { it is ConnState.Connected }

        /** Starts collecting before returning (UNDISPATCHED), so events pushed right after cannot be missed. */
        fun <T> collect(block: suspend () -> T): Deferred<T> = scope.async(start = CoroutineStart.UNDISPATCHED) { block() }

        override fun close() {
            scope.cancel()
        }
    }

    private suspend fun until(timeoutMs: Long = 10_000, what: String = "condition", cond: () -> Boolean) {
        withTimeout(timeoutMs) { while (!cond()) delay(10) }
            .also { assertTrue(what, cond()) }
    }

    @Test
    fun pinOutcomeBlocksIdentityChangedWithoutRetry(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.outcomes += StartOutcome.Pin
            r.start()
            r.await { it == ConnState.IdentityChanged }
            delay(200)
            assertTrue(r.backoffAttempts.isEmpty()) // stopped, no retry
            assertEquals(1, r.script.created.size)
            assertEquals("kept until Forget", "tok-secret", r.tokens[HOST_ID])
            assertTrue(r.cleared.isEmpty())
        }
    }

    @Test
    fun unauthorizedWipesTokenAndBlocks(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.outcomes += StartOutcome.Unauthorized
            r.start()
            r.await { it == ConnState.Unauthorized }
            assertEquals(listOf(HOST_ID), r.cleared.toList())
            assertEquals(null, r.tokens[HOST_ID])
            delay(200)
            assertEquals(1, r.script.created.size) // no retry
            assertTrue(r.backoffAttempts.isEmpty())
        }
    }

    @Test
    fun rateLimitedWaitsAndKeepsToken(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.outcomes += StartOutcome.RateLimited
            r.start()
            val s = r.await { it is ConnState.RateLimited } as ConnState.RateLimited
            assertTrue(s.retryInS in 1..5)
            assertEquals("tok-secret", r.tokens[HOST_ID])
            assertTrue(r.cleared.isEmpty())
            assertTrue(r.backoffAttempts.isEmpty()) // its own wait, not the backoff
        }
    }

    @Test
    fun unreachableBacksOffWithGrowingAttempts(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.defaultOutcome = StartOutcome.Unreachable
            r.start()
            until(what = "three backoffs") { r.backoffAttempts.size >= 3 }
            assertEquals(listOf(0, 1, 2), r.backoffAttempts.take(3))
            assertEquals("tok-secret", r.tokens[HOST_ID])
            assertTrue(r.cleared.isEmpty())
        }
    }

    @Test
    fun transientNoTokenRetriesLikeUnreachableAndNeverWipes(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.outcomes += StartOutcome.TransientNoToken
            r.start()
            r.connect() // the second attempt starts
            assertTrue(r.cleared.isEmpty())
            assertEquals(listOf(0), r.backoffAttempts.toList())
        }
    }

    @Test
    fun apiMismatchBlocksUntilRetryNow(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.replies["GetServerInfo"] = HubResult.Ok(FakeHubTransports.SERVER_INFO_API_2)
            r.start()
            assertEquals(ConnState.VersionMismatch(2), r.await { it is ConnState.VersionMismatch })
            assertEquals(0, r.manager.connectedEpoch.value)
            delay(300) // the blocked loop has ended
            assertEquals(1, r.script.created.size)
            assertEquals(1, r.script.last.stopCount.get())
            assertEquals("tok-secret", r.tokens[HOST_ID])
            r.script.replies["GetServerInfo"] = HubResult.Ok(FakeHubTransports.SERVER_INFO_API_1) // the server was updated
            r.manager.retryNow()
            r.connect()
            assertEquals(1, r.manager.connectedEpoch.value)
            assertEquals(2, r.script.created.size)
        }
    }

    @Test
    fun closeRightAfterHandshakeIsNotRevokedAndBacksOff(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.closeOnInvoke = true // the 4th connection: the server closes right after the handshake
            r.start()
            until(what = "two backoffs") { r.backoffAttempts.size >= 2 }
            assertEquals(0, r.manager.connectedEpoch.value) // never reported Connected
            assertTrue(r.cleared.isEmpty()) // not a revoke
            assertEquals("tok-secret", r.tokens[HOST_ID])
            assertTrue(r.script.created.size >= 2)
            assertTrue(r.script.created.all { it.stopCount.get() >= 1 || it === r.script.last })
        }
    }

    @Test
    fun threeQuickClosesStayOnLongStep(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.script.closeAfterInvoke = true
            r.start()
            until(what = "three backoffs") { r.backoffAttempts.size >= 3 }
            // three quick closes jump to the 30 s step (attempt index 5)
            assertEquals(listOf(0, 1, Backoff.STEPS - 1), r.backoffAttempts.take(3))
        }
    }

    @Test
    fun revokedPushWipesTokenAndBlocksWithoutReconnect(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.start()
            r.connect()
            val got = r.collect { r.bus.subscribe(Topics.hub(HOST_ID)).first { it is HubEvent.Revoked } }
            val onSession = r.collect { r.bus.subscribe(Topics.session("s")).take(1).toList() }
            r.script.last.push(HubEvent.Revoked) // sets the revoked flag first, then closes
            r.await { it == ConnState.Unauthorized }
            withTimeout(5_000) { got.await() }
            assertFalse(onSession.isCompleted) // Revoked is hub-topic only
            onSession.cancel()
            assertEquals(listOf(HOST_ID), r.cleared.toList())
            assertEquals(null, r.tokens[HOST_ID])
            delay(300)
            assertEquals(1, r.script.created.size) // no reconnect attempt
            assertTrue(r.backoffAttempts.isEmpty())
        }
    }

    @Test
    fun pushesRouteToHubAndSessionTopics(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.start()
            r.connect()
            val sid = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"
            val wd = "c4d5e6f7-a8b9-4c0d-9e1f-2a3b4c5d6e7f"
            val agents = MetaAgentsDto()
            val plans = listOf(PlanDto(id = 14, title = "p", status = "Draft", updatedUtc = "2026-01-01T00:00:00Z"))
            val turn = HubEvent.TurnUpserted(sid, TurnDto(id = "t1", kind = "User", startedUtc = "2026-01-01T00:00:00Z"))
            val status = HubEvent.SessionStatus(sid, SessionStatusDto("Active", true, 2))
            val onHub = r.collect { r.bus.subscribe(Topics.hub(HOST_ID)).take(4).toList() }
            val onSession = r.collect { r.bus.subscribe(Topics.session(sid)).take(2).toList() }
            val onMeta = r.collect { r.bus.subscribe(Topics.metaAgents(sid)).take(1).toList() }
            val onPlans = r.collect { r.bus.subscribe(Topics.plans(wd)).take(1).toList() }
            val onOther = r.collect { r.bus.subscribe(Topics.session("other")).take(1).toList() }
            val t = r.script.last
            t.push(turn)
            t.push(status)
            t.push(HubEvent.MetaAgentsChanged(sid, agents))
            t.push(HubEvent.PlansChanged(wd, plans))
            assertEquals(
                listOf(turn, status, HubEvent.MetaAgentsChanged(sid, agents), HubEvent.PlansChanged(wd, plans)),
                withTimeout(10_000) { onHub.await() },
            )
            assertEquals(listOf(turn, status), withTimeout(10_000) { onSession.await() })
            assertEquals(listOf<Any>(MetaAgentsEvent.Snapshot(sid, agents)), withTimeout(10_000) { onMeta.await() })
            assertEquals(listOf<Any>(PlansEvent.Snapshot(wd, plans)), withTimeout(10_000) { onPlans.await() })
            assertFalse(onOther.isCompleted)
            onOther.cancel()
        }
    }

    @Test
    fun backgroundAfterGraceStopsTransportUnlessHeld(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.start()
            r.connect()
            r.manager.setForeground(false)
            r.await { it == ConnState.Idle }
            until(what = "transport stopped") { r.script.last.stopCount.get() == 1 }
            r.manager.setForeground(true)
            withTimeout(10_000) { r.manager.connectedEpoch.first { it >= 2 } }
            r.connect()
            // held: the loop outlives ON_STOP and the transport stays up
            r.manager.setHeld(true)
            r.manager.setForeground(false)
            delay(400) // well past the 100 ms grace
            assertEquals(ConnState.Connected, r.manager.state.value)
            assertEquals(2, r.manager.connectedEpoch.value) // never dropped
            assertEquals(0, r.script.last.stopCount.get())
            // releasing the hold stops it
            r.manager.setHeld(false)
            r.await { it == ConnState.Idle }
            until(what = "transport stopped after release") { r.script.last.stopCount.get() == 1 }
        }
    }

    @Test
    fun connectedEpochIncrementsPerReconnect(): Unit = runBlocking {
        PolicyRig().use { r ->
            r.start()
            r.connect()
            assertEquals(1, r.manager.connectedEpoch.value) // already bumped when Connected is visible
            r.script.last.close() // the socket drops
            withTimeout(10_000) { r.manager.connectedEpoch.first { it >= 2 } }
            r.connect()
            assertEquals(2, r.script.created.size)
            assertEquals(listOf(0), r.backoffAttempts.take(1))
        }
    }

    @Test
    fun invokeRawWithoutTransportIsNotConnected(): Unit = runBlocking {
        PolicyRig().use { r ->
            assertEquals(HubResult.NotConnected, r.manager.invokeRaw("GetServerInfo", emptyArray(), hasResult = true))
            // and with a connection it delegates to the transport
            r.script.replies["Ping"] = HubResult.Ok("{}")
            r.start()
            r.connect()
            assertEquals(HubResult.Ok("{}"), r.manager.invokeRaw("Ping", arrayOf("x", null), hasResult = true))
            assertTrue(r.script.last.invocations.contains("Ping"))
        }
    }
}
