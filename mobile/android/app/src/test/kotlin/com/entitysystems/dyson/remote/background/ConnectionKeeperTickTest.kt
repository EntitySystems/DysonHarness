package com.entitysystems.dyson.remote.background

import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.AppVisibility
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.storage.AppSettings
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.advanceUntilIdle
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/** The alarm tick end to end through the keeper with a fake source (no network, no desktop). */
@OptIn(ExperimentalCoroutinesApi::class)
class ConnectionKeeperTickTest {
    private class FakeStarter : ServiceStarter {
        var starts = 0
        var stops = 0
        override fun start(): Boolean { starts++; return true }
        override fun stop() { stops++ }
    }

    private class FakeScheduler : ReconnectScheduler {
        val arms = mutableListOf<Pair<Int, Int>>()
        var cancels = 0
        override fun arm(intervalMin: Int, failures: Int) { arms += intervalMin to failures }
        override fun cancel() { cancels++ }
    }

    private class FakeEnv(var skip: SkipReason? = null) : TickEnvironment {
        val available = mutableListOf<String>()
        override fun skipReason() = skip
        override fun notifyAvailable(label: String) { available += label }
    }

    private class FakeSource(val bus: AppEventBus, var connects: Boolean = true, var nearby: Boolean = true) : ConnectionSource {
        override val id = "fake"
        override val state: StateFlow<SourceState> = MutableStateFlow(SourceState.Idle)
        val probes = mutableListOf<String>()
        override suspend fun tryConnect(hostId: String): Boolean {
            probes += hostId
            if (connects) bus.publish(Topics.Connection, ConnectionEvent.SourceChanged(id, SourceState.Connected(hostId, "Desk")))
            return connects
        }
        override suspend fun isNearby(hostId: String, timeoutMs: Long) = nearby
        override fun release() = Unit
    }

    private class Rig(scope: CoroutineScope, settings: AppSettings = AppSettings(lastActiveHostId = "h1")) {
        val bus = AppEventBus()
        val starter = FakeStarter()
        val scheduler = FakeScheduler()
        val env = FakeEnv()
        val source = FakeSource(bus)
        val holds = mutableListOf<Boolean>()
        val keeper = ConnectionKeeper(
            bus = bus, scope = scope, settings = MutableStateFlow(settings), hold = { holds += it }, persistLastHost = {},
            serviceStarter = starter, scheduler = scheduler, clock = { 0L }, source = source, tickEnv = env, hostLabel = { "Desk" },
        ).also { it.start() }
    }

    @Test
    fun exactTickFromAColdProcessProbesAndHoldsOnSuccess() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope)
        r.keeper.onAlarmTick(exact = true).await()
        advanceUntilIdle()
        assertEquals(listOf("h1"), r.source.probes)
        assertEquals(1, r.starter.starts)
        assertEquals(KeeperState.Held, r.keeper.state.value)
        assertEquals(listOf(true), r.holds)
        assertEquals(0, r.starter.stops)
        assertTrue(r.scheduler.arms.isEmpty())
    }

    @Test
    fun exactTickFailureStopsTheServiceAndRearmsWithBackoffCount() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope)
        r.source.connects = false
        r.keeper.onAlarmTick(exact = true).await()
        advanceUntilIdle()
        assertEquals(KeeperState.Waiting, r.keeper.state.value)
        assertEquals(1, r.starter.stops)
        assertEquals(listOf(5 to 1), r.scheduler.arms)
        r.keeper.onAlarmTick(exact = true).await()
        advanceUntilIdle()
        assertEquals(listOf(5 to 1, 5 to 2), r.scheduler.arms)
    }

    @Test
    fun inexactTickNeverStartsTheServiceAndNotifiesWhenTheHostIsSeen() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope)
        r.keeper.onAlarmTick(exact = false).await()
        advanceUntilIdle()
        assertEquals(0, r.starter.starts)
        assertEquals(listOf("Desk"), r.env.available)
        assertEquals(listOf(5 to 0), r.scheduler.arms)
        r.source.nearby = false
        r.keeper.onAlarmTick(exact = false).await()
        advanceUntilIdle()
        assertEquals(1, r.env.available.size)
        assertEquals(listOf(5 to 0, 5 to 1), r.scheduler.arms)
    }

    @Test
    fun aSkippedTickOnlyRearms() = runTest(UnconfinedTestDispatcher()) {
        val r = Rig(backgroundScope)
        r.env.skip = SkipReason.NotLan
        r.keeper.onAlarmTick(exact = true).await()
        advanceUntilIdle()
        assertTrue(r.source.probes.isEmpty())
        assertEquals(0, r.starter.starts)
        assertEquals(listOf(5 to 0), r.scheduler.arms)
    }

    @Test
    fun noTickWorkWhileTheAppIsVisibleOrWithoutALastHostOrWithAutoReconnectOff() = runTest(UnconfinedTestDispatcher()) {
        val visible = Rig(backgroundScope)
        visible.bus.publish(Topics.App, AppVisibility(true))
        visible.keeper.onAlarmTick(exact = true).await()
        val noHost = Rig(backgroundScope, AppSettings())
        noHost.keeper.onAlarmTick(exact = true).await()
        val off = Rig(backgroundScope, AppSettings(autoReconnect = false, lastActiveHostId = "h1"))
        off.keeper.onAlarmTick(exact = false).await()
        advanceUntilIdle()
        for (r in listOf(visible, noHost, off)) {
            assertEquals(0, r.starter.starts)
            assertTrue(r.source.probes.isEmpty())
            assertTrue(r.scheduler.arms.isEmpty())
        }
    }
}
