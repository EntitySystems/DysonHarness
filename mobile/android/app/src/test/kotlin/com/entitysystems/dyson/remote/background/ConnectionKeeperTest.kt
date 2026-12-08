package com.entitysystems.dyson.remote.background

import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.AppVisibility
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.DisconnectReason
import com.entitysystems.dyson.remote.events.KeeperChanged
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.storage.AppSettings
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.launch
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class ConnectionKeeperTest {
    private class FakeStarter(var allowed: Boolean = true) : ServiceStarter {
        var starts = 0
        var stops = 0
        override fun start(): Boolean { if (allowed) starts++; return allowed }
        override fun stop() { stops++ }
    }

    private class FakeScheduler : ReconnectScheduler {
        var armed = 0
        var cancelled = 0
        val arms = mutableListOf<Pair<Int, Int>>()
        override fun arm(intervalMin: Int, failures: Int) { armed++; arms += intervalMin to failures }
        override fun cancel() { cancelled++ }
    }

    private class Rig(scope: CoroutineScope, now: () -> Long, val starter: FakeStarter = FakeStarter()) {
        val bus = AppEventBus()
        val settings = MutableStateFlow(AppSettings())
        val scheduler = FakeScheduler()
        val holds = mutableListOf<Boolean>()
        val persisted = mutableListOf<String?>()
        val keeper = ConnectionKeeper(
            bus = bus,
            scope = scope,
            settings = settings,
            hold = { holds += it },
            persistLastHost = { persisted += it },
            serviceStarter = starter,
            scheduler = scheduler,
            clock = now,
        ).also { it.start() }

        fun visible(v: Boolean) = bus.publish(Topics.App, AppVisibility(v))
        fun source(s: SourceState) = bus.publish(Topics.Connection, ConnectionEvent.SourceChanged("desktop", s))
        fun connected() = source(SourceState.Connected("h1", "Desk"))
    }

    @Test
    fun connectedAndVisibleHoldsStartsTheServiceAndPublishesKeeperChanged() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        val seen = mutableListOf<KeeperChanged>()
        backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) { r.bus.subscribe(Topics.Keeper).toList(seen) }
        r.visible(true)
        r.connected()
        assertEquals(KeeperState.Held, r.keeper.state.value)
        assertEquals(1, r.starter.starts)
        assertEquals(listOf(true), r.holds)
        assertEquals(listOf<String?>("h1"), r.persisted)
        assertEquals(listOf(KeeperChanged(KeeperState.Held, "Desk")), seen)
    }

    @Test
    fun invisibleConnectedDoesNothingUntilVisible() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        r.connected()
        assertEquals(KeeperState.Off, r.keeper.state.value)
        assertEquals(0, r.starter.starts)
        r.visible(true)
        assertEquals(KeeperState.Held, r.keeper.state.value)
        assertEquals(1, r.starter.starts)
    }

    @Test
    fun noConnectionForTwoMinutesEndsTheHoldAndStopsTheService() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        r.visible(true)
        r.connected()
        r.source(SourceState.Connecting)
        advanceTimeBy(GRACE_MS - 1)
        assertEquals(KeeperState.Held, r.keeper.state.value)
        advanceTimeBy(2)
        assertEquals(KeeperState.Waiting, r.keeper.state.value)
        assertEquals(1, r.starter.stops)
        assertEquals(listOf(true, false), r.holds)
        assertEquals(1, r.scheduler.armed) // the B3 hook is called (auto reconnect is on); B2's scheduler is a no-op
    }

    @Test
    fun reconnectingWithinTheGraceKeepsTheHold() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        r.visible(true)
        r.connected()
        r.source(SourceState.Connecting)
        advanceTimeBy(GRACE_MS / 2)
        r.connected()
        advanceTimeBy(GRACE_MS * 2)
        assertEquals(KeeperState.Held, r.keeper.state.value)
        assertEquals(0, r.starter.stops)
    }

    @Test
    fun userDisconnectStopsAndClearsTheLastHost() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        r.visible(true)
        r.connected()
        r.bus.publish(Topics.Connection, ConnectionEvent.UserDisconnect("h1", DisconnectReason.Notification))
        assertEquals(KeeperState.Off, r.keeper.state.value)
        assertEquals(1, r.starter.stops)
        assertEquals(listOf(true, false), r.holds)
        assertEquals(listOf("h1", null), r.persisted)
        assertEquals(0, r.scheduler.armed)
    }

    @Test
    fun revokedStopsWithoutAnAlarmAndClearsTheLastHost() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        r.visible(true)
        r.connected()
        r.source(SourceState.Blocked(revoked = true))
        assertEquals(KeeperState.Off, r.keeper.state.value)
        assertEquals(1, r.starter.stops)
        assertEquals(0, r.scheduler.armed)
        assertEquals(listOf("h1", null), r.persisted)
    }

    @Test
    fun keepConnectedOffEndsTheHold() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime })
        r.visible(true)
        r.connected()
        r.settings.value = AppSettings(keepConnected = false)
        assertEquals(KeeperState.Off, r.keeper.state.value)
        assertEquals(1, r.starter.stops)
    }

    @Test
    fun aRefusedServiceStartLeavesTheKeeperOffAndReleasesNothingElse() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope, { testScheduler.currentTime }, FakeStarter(allowed = false))
        r.visible(true)
        r.connected()
        assertEquals(KeeperState.Off, r.keeper.state.value)
        assertFalse(r.holds.contains(true))
        assertTrue(r.persisted.isEmpty())
    }
}
