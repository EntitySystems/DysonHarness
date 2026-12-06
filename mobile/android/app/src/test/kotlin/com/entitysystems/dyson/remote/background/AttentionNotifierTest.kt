package com.entitysystems.dyson.remote.background

import android.app.Application
import android.app.NotificationManager
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.AppVisibility
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubEvent
import com.entitysystems.dyson.remote.protocol.QuestionDto
import com.entitysystems.dyson.remote.protocol.SessionStatusDto
import com.entitysystems.dyson.remote.protocol.TurnDto
import com.entitysystems.dyson.remote.storage.AppSettings
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.runTest
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

/** Driven by bus events only: no hub connection exists anywhere in this test. */
@OptIn(ExperimentalCoroutinesApi::class)
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class AttentionNotifierTest {
    private val app: Application get() = ApplicationProvider.getApplicationContext()
    private val manager get() = app.getSystemService(NotificationManager::class.java)
    private val posted get() = shadowOf(manager).allNotifications

    private fun question(id: String) = HubEvent.TurnUpserted(
        "s1", TurnDto("t-$id", "Question", startedUtc = "2026-01-01T00:00:00Z", question = QuestionDto(id, "Which?")),
    )

    private class Rig(val bus: AppEventBus, val settings: MutableStateFlow<AppSettings>, val refs: SessionRefs) {
        fun conn(host: String?, state: ConnState = ConnState.Connecting, epoch: Int = 0) =
            bus.publish(Topics.Connection, ConnectionEvent.HubConnection(host, state, epoch))
        fun visible(v: Boolean) = bus.publish(Topics.App, AppVisibility(v))
        fun push(host: String, e: HubEvent) = bus.publish(Topics.hub(host), e)
    }

    private fun rig(scope: kotlinx.coroutines.CoroutineScope): Rig {
        val bus = AppEventBus()
        val settings = MutableStateFlow(AppSettings())
        val refs = SessionRefs().also { it["s1"] = SessionRef("w1", "Fix the build") }
        Notifications.createChannels(app)
        AttentionNotifier(app, bus, scope, settings, refs).start()
        return Rig(bus, settings, refs)
    }

    @Test
    fun anUnansweredQuestionPostsOneNotificationOnTheAttentionChannelWithATapTarget() = runTest(UnconfinedTestDispatcher()) {
        val r = rig(backgroundScope)
        r.conn("h1")
        r.push("h1", question("q1"))
        r.push("h1", question("q1")) // same question id: not again
        val n = posted.single()
        assertEquals(Notifications.CHANNEL_ATTENTION, n.channelId)
        assertEquals("Fix the build asks a question", n.extras.getString("android.text"))
        assertNotNull(n.contentIntent)
        val intent = shadowOf(n.contentIntent).savedIntent
        assertEquals("h1", intent.getStringExtra(Notifications.EXTRA_HOST_ID))
        assertEquals("w1", intent.getStringExtra(Notifications.EXTRA_WORK_DIR_ID))
        assertEquals("s1", intent.getStringExtra(Notifications.EXTRA_SESSION_ID))
    }

    @Test
    fun busyToIdlePostsRunFinished() = runTest(UnconfinedTestDispatcher()) {
        val r = rig(backgroundScope)
        r.conn("h1")
        r.push("h1", HubEvent.SessionStatus("s1", SessionStatusDto("Active", isBusy = true)))
        r.push("h1", HubEvent.SessionStatus("s1", SessionStatusDto("Completed", isBusy = false)))
        assertEquals("Fix the build finished", posted.single().extras.getString("android.text"))
    }

    @Test
    fun nothingWhileVisibleAndNothingWhenTheSettingIsOff() = runTest(UnconfinedTestDispatcher()) {
        val r = rig(backgroundScope)
        r.conn("h1")
        r.visible(true)
        r.push("h1", question("q1"))
        assertEquals(0, posted.size)
        r.visible(false)
        r.settings.value = AppSettings(notifyAttention = false)
        r.push("h1", question("q2"))
        assertEquals(0, posted.size)
        r.settings.value = AppSettings()
        r.push("h1", question("q3"))
        assertEquals(1, posted.size)
    }

    @Test
    fun onlyTheActiveHostsTopicIsHeardAndARepublishedStateDoesNotResubscribe() = runTest(UnconfinedTestDispatcher()) {
        val r = rig(backgroundScope)
        r.push("h1", question("q0")) // before any connection: nobody listens
        assertEquals(0, posted.size)
        r.conn("h1")
        repeat(3) { r.conn("h1", ConnState.Reconnecting(it, 1)) } // backoff re-publishes: same host, no churn
        r.push("h2", question("q1")) // another host
        assertEquals(0, posted.size)
        r.conn("h2") // host switch: h1 is dropped
        r.push("h1", question("q2"))
        assertEquals(0, posted.size)
        r.push("h2", question("q3"))
        assertEquals(1, posted.size)
    }

    @Test
    fun theFirstAgentSnapshotAfterEachConnectIsABaseline() = runTest(UnconfinedTestDispatcher()) {
        val r = rig(backgroundScope)
        fun snap(status: String) = HubEvent.MetaAgentsChanged(
            "m1", com.entitysystems.dyson.remote.protocol.MetaAgentsDto(listOf(com.entitysystems.dyson.remote.protocol.AgentNodeDto("a", 4, "Drone", status = status))),
        )
        r.conn("h1")
        r.conn("h1", ConnState.Connected, 1)
        r.push("h1", snap("Active"))
        r.push("h1", snap("Completed"))
        assertEquals("Agent #4 finished", posted.single().extras.getString("android.text"))
        // Reconnect: the resync snapshot is a baseline again, whatever it says.
        r.conn("h1", ConnState.Connected, 2)
        r.push("h1", snap("Failed"))
        assertEquals(1, posted.size)
    }
}
