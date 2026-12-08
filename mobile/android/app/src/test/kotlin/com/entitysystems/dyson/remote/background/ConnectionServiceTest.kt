package com.entitysystems.dyson.remote.background

import android.app.Application
import android.app.Notification
import android.content.Intent
import android.content.pm.ServiceInfo
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.DisconnectReason
import com.entitysystems.dyson.remote.events.Topics
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.GlobalScope
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.DelicateCoroutinesApi
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35], application = com.entitysystems.dyson.remote.DysonApp::class)
class ConnectionServiceTest {
    private val app get() = ApplicationProvider.getApplicationContext<Application>() as com.entitysystems.dyson.remote.DysonApp

    @Test
    fun startForegroundOnTheConnectionChannelWithADisconnectAction() {
        val controller = Robolectric.buildService(ConnectionService::class.java, Intent(app, ConnectionService::class.java))
        controller.create().startCommand(0, 1)
        val shadow = shadowOf(controller.get())
        val n: Notification = checkNotNull(shadow.lastForegroundNotification)
        assertEquals(Notifications.CHANNEL_CONNECTION, n.channelId)
        assertEquals(Notifications.CONNECTION_ID, shadow.lastForegroundNotificationId)
        assertEquals(1, n.actions.size)
        assertEquals(app.getString(R.string.notif_action_disconnect), n.actions[0].title.toString())
        assertNotNull(n.contentIntent)
        // The type constant is passed in code and declared in the manifest; Robolectric's ShadowService does not record it.
        controller.destroy()
    }

    @Test
    fun disconnectActionPublishesUserDisconnectAndStops() = runBlocking {
        val bus = app.container.bus
        val got = async(start = CoroutineStart.UNDISPATCHED) { withTimeout(5_000) { bus.subscribe(Topics.Connection).first { it is ConnectionEvent.UserDisconnect } } }
        val controller = Robolectric.buildService(ConnectionService::class.java, Intent(app, ConnectionService::class.java).setAction(ConnectionService.ACTION_DISCONNECT))
        controller.create().startCommand(0, 1)
        val e = got.await() as ConnectionEvent.UserDisconnect
        assertEquals(DisconnectReason.Notification, e.reason)
        assertEquals(true, shadowOf(controller.get()).isStoppedBySelf)
    }
}
