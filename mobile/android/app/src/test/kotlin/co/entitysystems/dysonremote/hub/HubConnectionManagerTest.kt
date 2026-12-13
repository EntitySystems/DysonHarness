package co.entitysystems.dysonremote.hub

import co.entitysystems.dysonremote.events.ConnectionEvent
import co.entitysystems.dysonremote.events.MetaAgentsEvent
import co.entitysystems.dysonremote.events.PlansEvent
import co.entitysystems.dysonremote.events.Topics
import co.entitysystems.dysonremote.protocol.SessionStatusDto
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.take
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import kotlinx.coroutines.delay
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class HubConnectionManagerTest {
    private fun rig(
        server: FakeHubServer = FakeHubServer(),
        pin: String = server.pin,
        token: String? = "tok-secret",
        timing: HubTiming = HubTiming(graceMs = 100),
    ) = HubRig(server, pin, token, timing)

    @Test
    fun connectsOverPinnedTlsWithBearerOnNegotiateAndUpgrade(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            assertEquals(1, r.manager.connectedEpoch.value)
            assertEquals(1, r.server.negotiateCount.get())
            assertEquals(1, r.server.upgradeCount.get())
            // Every request carries the header; it is the only auth channel (no access_token query).
            assertEquals(2, r.server.requests.size)
            r.server.requests.forEach {
                assertEquals("Bearer tok-secret", it.headers["Authorization"])
                assertEquals("DysonRemote-Android/test", it.headers["User-Agent"])
                assertFalse(it.url.toString().contains("access_token"))
            }
            // The double check ran: GetServerInfo with no arguments.
            assertEquals(listOf("GetServerInfo"), r.server.invocations.map { it.target })
            assertEquals(0, r.server.invocations.single().args.size)
        }
    }

    @Test
    fun aTransientKeystoreFailureRetriesAndNeverWipesOrBlocks(): Unit = runBlocking {
        // No readable token but the ciphertext is stored: Unreachable + backoff, then it connects once the keystore recovers.
        HubRig(FakeHubServer(), token = null, tokenStored = { true }).use { r ->
            r.start()
            r.await { it is ConnState.Unreachable }
            assertTrue(r.cleared.isEmpty())
            r.tokens[HOST_ID] = "tok-secret"
            r.connect()
            assertEquals(1, r.manager.connectedEpoch.value) // epoch is already bumped when Connected is visible
            assertTrue(r.cleared.isEmpty())
        }
    }

    @Test
    fun wrongPinIsIdentityChangedAndNothingIsSent(): Unit = runBlocking {
        rig(pin = "0".repeat(64)).use { r ->
            r.start()
            assertEquals(ConnState.IdentityChanged, r.await { it is ConnState.IdentityChanged })
            delay(300)
            assertEquals(0, r.server.requests.size) // TLS failed: no HTTP request reached the server
            assertEquals(0, r.server.invocations.size)
            assertEquals("kept until Forget", "tok-secret", r.tokens[HOST_ID])
            assertTrue(r.backoffAttempts.isEmpty()) // stopped, no retry
        }
    }

    @Test
    fun negotiate401IsUnauthorizedAndWipesTheToken(): Unit = runBlocking {
        val server = FakeHubServer().apply { negotiateOverride = FakeHubServer.problem(401, "invalid_token") }
        rig(server).use { r ->
            r.start()
            r.await { it is ConnState.Unauthorized }
            assertEquals(listOf(HOST_ID), r.cleared)
            assertEquals(null, r.tokens[HOST_ID])
            delay(300)
            assertEquals(1, server.negotiateCount.get()) // no retry
        }
    }

    @Test
    fun revokedEventThenAbortDoesNotReconnectAndWipesTheToken(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            val got = collectAsync(r) { r.bus.subscribe(Topics.hub(HOST_ID)).first { it is HubEvent.Revoked } }
            val onSession = collectAsync(r) { r.bus.subscribe(Topics.session("s")).take(1).toList() }
            r.server.push("Revoked")
            delay(100) // the server aborts about 100 ms later
            r.server.abort()
            r.await { it is ConnState.Unauthorized }
            assertNotNull(withTimeout(5_000) { got.await() })
            assertFalse(onSession.isCompleted) // Revoked is hub-topic only
            onSession.cancel()
            assertEquals(listOf(HOST_ID), r.cleared)
            assertEquals(null, r.tokens[HOST_ID])
            delay(500)
            assertEquals(1, r.server.negotiateCount.get()) // no reconnect attempt
            assertTrue(r.backoffAttempts.isEmpty())
        }
    }

    @Test
    fun negotiate429IsRateLimitedAndKeepsTheToken(): Unit = runBlocking {
        val server = FakeHubServer().apply { negotiateOverride = FakeHubServer.problem(429, "rate_limited", retryAfter = 60) }
        rig(server).use { r ->
            r.start()
            val s = r.await { it is ConnState.RateLimited } as ConnState.RateLimited
            assertTrue(s.retryInS in 1..60)
            assertEquals("tok-secret", r.tokens[HOST_ID])
            assertTrue(r.cleared.isEmpty())
        }
    }

    @Test
    fun refusedConnectionIsUnreachableAndKeepsTheToken(): Unit = runBlocking {
        val server = FakeHubServer()
        rig(server).use { r ->
            server.stop() // remote access off: nothing listens
            r.start()
            r.await { it is ConnState.Unreachable }
            assertEquals("tok-secret", r.tokens[HOST_ID])
            assertTrue(r.cleared.isEmpty())
            // it keeps trying with backoff
            withTimeout(10_000) { while (r.backoffAttempts.size < 2) delay(20) }
        }
    }

    @Test
    fun serverCloseReconnectsWithBackoffAndBumpsTheEpoch(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            assertEquals(1, r.manager.connectedEpoch.value)
            r.server.closeGracefully()
            withTimeout(15_000) { r.manager.connectedEpoch.first { it >= 2 } }
            r.connect()
            assertEquals(listOf(0), r.backoffAttempts.toList())
            assertEquals(2, r.server.negotiateCount.get())
        }
    }

    @Test
    fun closesRightAfterTheHandshakeStayOnTheLongStep(): Unit = runBlocking {
        val server = FakeHubServer().apply { closeAfterHandshake = true }
        rig(server).use { r ->
            r.start()
            withTimeout(20_000) { while (r.backoffAttempts.size < 3) delay(20) }
            // three quick closes jump to the 30 s step (attempt index 5)
            assertTrue(r.backoffAttempts.toString(), r.backoffAttempts.contains(Backoff.STEPS - 1))
        }
    }

    @Test
    fun closeWhileTheVersionCheckIsPendingStillReconnects(): Unit = runBlocking {
        // SignalR cancels the pending GetServerInfo with its own CancellationException; the loop must survive it.
        val server = FakeHubServer().apply { closeOnInvocation = true }
        rig(server).use { r ->
            r.start()
            withTimeout(15_000) { while (r.backoffAttempts.size < 2) delay(20) }
            assertTrue(server.negotiateCount.get() >= 2)
            assertEquals(0, r.manager.connectedEpoch.value)
        }
    }

    @Test
    fun backgroundingStopsAfterTheGraceAndForegroundReconnects(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            r.manager.setForeground(false)
            r.await { it == ConnState.Idle }
            r.manager.setForeground(true)
            withTimeout(15_000) { r.manager.connectedEpoch.first { it >= 2 } }
        }
    }

    @Test
    fun heldKeepsTheLoopAfterOnStop(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            r.manager.setHeld(true)
            r.manager.setForeground(false)
            delay(500) // well past the 100 ms grace
            assertEquals(ConnState.Connected, r.manager.state.value)
            assertEquals(1, r.manager.connectedEpoch.value) // never dropped
        }
    }

    @Test
    fun releasingHoldStopsAfterBackground(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            r.manager.setHeld(true)
            r.manager.setForeground(false)
            delay(300)
            assertEquals(ConnState.Connected, r.manager.state.value)
            r.manager.setHeld(false)
            r.await { it == ConnState.Idle }
        }
    }

    @Test
    fun turnUpsertedAndSessionStatusDecodeFromFixtureShapes(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            val sid = "b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e"
            val got = collectAsync(r) { r.bus.subscribe(Topics.hub(HOST_ID)).take2() }
            val onSession = collectAsync(r) { r.bus.subscribe(Topics.session(sid)).take2() }
            val onOther = collectAsync(r) { r.bus.subscribe(Topics.session("other")).take(1).toList() }
            r.server.push("Nope", """["x",{"a":1}]""") // unknown event: ignored
            r.server.push("TurnUpserted", fixture("hub-event-turn-upserted"))
            r.server.push("SessionStatus", fixture("hub-event-session-status"))
            val (a, b) = withTimeout(10_000) { got.await() }
            assertEquals(listOf(a, b), withTimeout(10_000) { onSession.await() }) // routed to its session topic too
            assertFalse(onOther.isCompleted) // and to no other session
            onOther.cancel()
            a as HubEvent.TurnUpserted
            assertEquals("b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e", a.sessionId)
            assertEquals("e5f6a7b8-c9d0-4e1f-8a3b-4c5d6e7f8091", a.turn.id)
            assertEquals(1, a.turn.toolCallCount)
            assertEquals(HubEvent.SessionStatus("b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e", SessionStatusDto("Active", true, 2)), b)
        }
    }

    @Test
    fun metaPanelPushesAreRoutedToTheirOwnTopicsAndNoOther(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            val sid = "a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"
            val wd = "c4d5e6f7-a8b9-4c0d-9e1f-2a3b4c5d6e7f"
            val agents = collectAsync(r) { r.bus.subscribe(Topics.metaAgents(sid)).take(1).toList() }
            val plans = collectAsync(r) { r.bus.subscribe(Topics.plans(wd)).take(1).toList() }
            val otherAgents = collectAsync(r) { r.bus.subscribe(Topics.metaAgents("other")).take(1).toList() }
            val onHub = collectAsync(r) { r.bus.subscribe(Topics.hub(HOST_ID)).take2() }
            r.server.push("MetaAgentsChanged", fixture("hub-event-meta-agents-changed"))
            r.server.push("PlansChanged", fixture("hub-event-plans-changed"))
            val a = withTimeout(10_000) { agents.await() }.single() as MetaAgentsEvent.Snapshot
            val p = withTimeout(10_000) { plans.await() }.single() as PlansEvent.Snapshot
            assertEquals(sid, a.sessionId)
            assertTrue(a.agents.agents.isNotEmpty())
            assertEquals(wd, p.workDirectoryId)
            assertEquals(listOf(14L, 13L), p.plans.map { it.id })
            assertEquals(2, withTimeout(10_000) { onHub.await() }.size) // still on the host topic
            assertFalse(otherAgents.isCompleted)
            otherAgents.cancel()
        }
    }

    @Test
    fun metaHudPushesReachTheirTopicAndANullPayloadClears(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            val sid = "d4e5f6a7-b8c9-4d0e-9f1a-2b3c4d5e6f70"
            val got = collectAsync(r) { r.bus.subscribe(Topics.metaHud(sid)).take(2).toList() }
            r.server.push("MetaHudChanged", fixture("hub-event-meta-hud-changed"))
            r.server.push("MetaHudChanged", """["$sid",null]""")
            val (set, cleared) = withTimeout(10_000) { got.await() }
            assertEquals(sid, set.sessionId)
            assertEquals(3, set.hud!!.revision)
            assertEquals("c3d4e5f6-a7b8-4c9d-8e0f-1a2b3c4d5e6f", set.hud?.turnId)
            assertEquals(HubEvent.MetaHudChanged(sid, null), cleared)
        }
    }

    @Test
    fun desktopActivePushesReachTheHostsDesktopTopicOnly(): Unit = runBlocking {
        rig().use { r ->
            r.start()
            r.connect()
            val got = collectAsync(r) { r.bus.subscribe(Topics.desktopActive(HOST_ID)).take(2).toList() }
            val onHub = collectAsync(r) { r.bus.subscribe(Topics.hub(HOST_ID)).take(1).toList() }
            r.server.push("DesktopActive", fixture("hub-event-desktop-active"))
            r.server.push("DesktopActive", "[false]")
            assertEquals(listOf(true, false), withTimeout(10_000) { got.await() })
            assertFalse(onHub.isCompleted) // not a HubEvent: AttentionRules never sees it
            onHub.cancel()
        }
    }

    @Test
    fun getMetaHudDecodesTheFixtureAndANull(): Unit = runBlocking {
        rig().use { r ->
            r.server.replies["GetMetaHud"] = { Reply.Result(fixture("hub-meta-hud")) }
            r.start()
            r.connect()
            assertEquals(3, (r.hub.getMetaHud("s") as HubResult.Ok).value!!.revision)
            r.server.replies["GetMetaHud"] = { Reply.Result("null") }
            assertEquals(HubResult.Ok(null), r.hub.getMetaHud("s"))
        }
    }

    @Test
    fun connectionChangesArePublishedOnceEachWithTheEpoch(): Unit = runBlocking {
        rig().use { r ->
            val got = collectAsync(r) { r.bus.subscribe(Topics.Connection).take(2).toList() }
            r.start() // Idle -> Idle on setEndpoint publishes nothing
            r.connect()
            assertEquals(
                listOf(
                    ConnectionEvent.HubConnection(HOST_ID, ConnState.Connecting, 0),
                    ConnectionEvent.HubConnection(HOST_ID, ConnState.Connected, 1),
                ),
                withTimeout(10_000) { got.await() },
            )
        }
    }

    @Test
    fun versionMismatchIsABlockingStateWithTheServerApi(): Unit = runBlocking {
        val server = FakeHubServer().apply {
            replies["GetServerInfo"] = { Reply.Result("""{"id":"x","name":"n","ver":"9","api":2}""") }
        }
        rig(server).use { r ->
            r.start()
            assertEquals(ConnState.VersionMismatch(2), r.await { it is ConnState.VersionMismatch })
            assertEquals("tok-secret", r.tokens[HOST_ID])
        }
    }
}
