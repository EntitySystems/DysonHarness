package co.entitysystems.dysonremote.events

import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleOwner
import co.entitysystems.dysonremote.hub.ConnState
import co.entitysystems.dysonremote.hub.HubConnectionManager
import co.entitysystems.dysonremote.hub.HubEvent
import co.entitysystems.dysonremote.hub.HubLifecycle
import co.entitysystems.dysonremote.protocol.SessionStatusDto
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.toList
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class AppEventBusTest {
    private fun status(busy: Boolean) = HubEvent.SessionStatus("s", SessionStatusDto("Active", busy, 0))

    /** Collects [topic] into a list from a started-at-once (unconfined) job, so the subscriber exists before the test publishes. */
    private fun <T : Any> kotlinx.coroutines.CoroutineScope.collect(bus: AppEventBus, topic: Topic<T>): Pair<MutableList<T>, Job> {
        val got = mutableListOf<T>()
        val job = launch(start = CoroutineStart.UNDISPATCHED) { bus.subscribe(topic).collect { got += it } }
        return got to job
    }

    @Test
    fun aSubscriberNeverSeesAnotherTopic() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val (a, ja) = collect(bus, Topics.session("A"))
        val (hub, jh) = collect(bus, Topics.hub("H"))
        bus.publish(Topics.session("B"), status(true))
        bus.publish(Topics.hub("H"), status(false))
        bus.publish(Topics.session("A"), status(true))
        assertEquals(listOf<HubEvent>(status(true)), a)
        assertEquals(listOf<HubEvent>(status(false)), hub)
        ja.cancel(); jh.cancel()
    }

    @Test
    fun theFlowIsCreatedOnFirstSubscriberAndRemovedAfterTheLast() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val t = Topics.session("x")
        assertEquals(0, bus.subscriberCount(t))
        val (_, j1) = collect(bus, t)
        val (b, j2) = collect(bus, t)
        assertEquals(2, bus.subscriberCount(t))
        j1.cancel()
        assertEquals(1, bus.subscriberCount(t)) // one of two cancelled: the topic stays
        bus.publish(t, status(true))
        assertEquals(1, b.size)
        j2.cancel()
        assertEquals(0, bus.subscriberCount(t))
        // A new collector afterwards gets a fresh flow and new events, but no replay.
        val (c, j3) = collect(bus, t)
        assertTrue(c.isEmpty())
        bus.publish(t, status(false))
        assertEquals(listOf<HubEvent>(status(false)), c)
        j3.cancel()
        assertEquals(0, bus.subscriberCount(t))
    }

    @Test
    fun twoCollectorsBothGetEveryEvent() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val (a, ja) = collect(bus, Topics.App)
        val (b, jb) = collect(bus, Topics.App)
        bus.publish(Topics.App, AppVisibility(true))
        bus.publish(Topics.App, AppVisibility(false))
        assertEquals(listOf(AppVisibility(true), AppVisibility(false)), a)
        assertEquals(a, b)
        ja.cancel(); jb.cancel()
    }

    @Test
    fun publishingWithNoSubscriberIsADroppedNoOp() {
        val bus = AppEventBus()
        bus.publish(Topics.App, AppVisibility(true))
        assertEquals(0, bus.subscriberCount(Topics.App)) // nothing allocated
        runTest(UnconfinedTestDispatcher()) {
            val (got, j) = collect(bus, Topics.App) // and no replay for a late subscriber
            assertTrue(got.isEmpty())
            j.cancel()
        }
    }

    @Test
    fun aStalledCollectorLosesTheOldestAndKeepsTheNewest() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val gate = Job()
        val got = mutableListOf<AppVisibility>()
        // Collector parks on its first event, so the 8-slot topic buffer fills behind it.
        val job = launch(start = CoroutineStart.UNDISPATCHED) {
            bus.subscribe(Topics.App).collect { if (got.isEmpty()) gate.join(); got += it }
        }
        // 1 is taken by the parked collector, then 2..30 overflow the buffer of 8: only the newest 8 survive.
        (1..30).forEach { bus.publish(Topics.App, AppVisibility(it % 2 == 0)) }
        gate.complete()
        assertEquals(1 + Topics.App.buffer, got.size) // the held one plus the newest 8
        job.cancel()
    }

    @Test
    fun overflowKeepsTheNewestEventsInOrder() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val t = Topics.Connection // buffer 64
        val gate = Job()
        val got = mutableListOf<Int>()
        val job = launch(start = CoroutineStart.UNDISPATCHED) {
            bus.on<ConnectionEvent.HubConnection>(t).collect { if (got.isEmpty()) gate.join(); got += it.epoch }
        }
        (1..200).forEach { bus.publish(t, ConnectionEvent.HubConnection("h", ConnState.Connected, it)) }
        gate.complete()
        assertEquals(1, got.first()) // the one the collector already held
        assertEquals((200 - t.buffer + 1..200).toList(), got.drop(1)) // newest 64, oldest dropped, order kept
        job.cancel()
    }

    @Test
    fun onNarrowsATopicToOneSubtype() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val turns = mutableListOf<HubEvent.SessionStatus>()
        val job = launch(start = CoroutineStart.UNDISPATCHED) {
            bus.on<HubEvent.SessionStatus>(Topics.hub("h")).collect { turns += it }
        }
        bus.publish(Topics.hub("h"), HubEvent.Revoked)
        bus.publish(Topics.hub("h"), status(true))
        assertEquals(listOf(status(true)), turns)
        job.cancel()
    }

    @Test
    fun topicsAreValuesNamedByTheirBuilder() {
        assertEquals(Topics.session("x"), Topics.session("x"))
        assertEquals("hub/h", Topics.hub("h").name)
        assertEquals("session/s", Topics.session("s").name)
        assertEquals("connection", Topics.Connection.name)
        assertEquals("app", Topics.App.name)
        assertEquals(listOf(256, 256, 64, 8), listOf(Topics.hub("h"), Topics.session("s"), Topics.Connection, Topics.App).map { it.buffer })
    }

    @Test
    fun metaPanelTopicsAreNamedAndSizedForSnapshots() {
        assertEquals("meta/s/agents", Topics.metaAgents("s").name)
        assertEquals("plans/wd", Topics.plans("wd").name)
        assertEquals(listOf(16, 16), listOf(Topics.metaAgents("s"), Topics.plans("wd")).map { it.buffer })
        assertEquals("meta/s/hud", Topics.metaHud("s").name)
        assertEquals(16, Topics.metaHud("s").buffer)
        assertEquals("hub/h/desktop-active", Topics.desktopActive("h").name)
    }

    @Test
    fun hubLifecyclePublishesVisibilityBeforeTouchingTheManager() = runTest(UnconfinedTestDispatcher()) {
        val bus = AppEventBus()
        val scope = kotlinx.coroutines.CoroutineScope(Job())
        val manager = HubConnectionManager(scope, { null }, {}, userAgent = "t", apiMajor = 1, bus = bus)
        val (got, j) = collect(bus, Topics.App)
        val owner = object : LifecycleOwner { override val lifecycle: Lifecycle get() = error("unused") }
        val life = HubLifecycle(manager, bus)
        life.onStart(owner)
        life.onStop(owner)
        assertEquals(listOf(AppVisibility(true), AppVisibility(false)), got)
        j.cancel(); scope.cancel()
    }
}
