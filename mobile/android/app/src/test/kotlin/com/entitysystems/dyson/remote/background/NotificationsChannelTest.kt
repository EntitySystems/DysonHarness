package com.entitysystems.dyson.remote.background

import android.app.Application
import android.app.NotificationChannel
import android.app.NotificationManager
import android.media.AudioAttributes
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.R
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** F41: the attention channel carries the Dyson notify sound and replaces the legacy `attention` channel. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class NotificationsChannelTest {
    private val app: Application get() = ApplicationProvider.getApplicationContext()
    private val manager get() = app.getSystemService(NotificationManager::class.java)

    private fun legacy(importance: Int) = manager.createNotificationChannel(NotificationChannel("attention", "Questions and updates", importance))

    @Test
    fun freshInstallCreatesTheAttentionChannelWithTheBundledSoundAndNoLegacyChannel() {
        Notifications.createChannels(app)

        val attention = manager.getNotificationChannel(Notifications.CHANNEL_ATTENTION)
        assertEquals("attention_v2", Notifications.CHANNEL_ATTENTION)
        assertNotNull(attention)
        assertEquals(NotificationManager.IMPORTANCE_DEFAULT, attention.importance)
        assertEquals(Notifications.soundUri(app), attention.sound)
        assertEquals("android.resource://${app.packageName}/raw/meta_notify", attention.sound.toString())
        assertEquals(R.raw.meta_notify, app.resources.getIdentifier("meta_notify", "raw", app.packageName))
        assertEquals(AudioAttributes.USAGE_NOTIFICATION, attention.audioAttributes.usage)
        assertNull(manager.getNotificationChannel("attention"))

        val connection = manager.getNotificationChannel(Notifications.CHANNEL_CONNECTION)
        assertEquals(NotificationManager.IMPORTANCE_LOW, connection.importance)
        assertNotEquals(Notifications.soundUri(app), connection.sound)
    }

    @Test
    fun upgradeDeletesTheLegacyChannelAndCreatesTheNewOne() {
        legacy(NotificationManager.IMPORTANCE_DEFAULT)

        Notifications.createChannels(app)

        assertNull(manager.getNotificationChannel("attention"))
        val attention = manager.getNotificationChannel(Notifications.CHANNEL_ATTENTION)
        assertNotNull(attention)
        assertEquals(NotificationManager.IMPORTANCE_DEFAULT, attention.importance)
        assertEquals(Notifications.soundUri(app), attention.sound)
    }

    @Test
    fun aBlockedLegacyChannelStaysBlockedOnTheNewOne() {
        legacy(NotificationManager.IMPORTANCE_NONE)

        Notifications.createChannels(app)

        assertNull(manager.getNotificationChannel("attention"))
        assertEquals(NotificationManager.IMPORTANCE_NONE, manager.getNotificationChannel(Notifications.CHANNEL_ATTENTION).importance)
    }

    @Test
    fun createChannelsIsIdempotent() {
        Notifications.createChannels(app)
        Notifications.createChannels(app)

        assertEquals(1, manager.notificationChannels.count { it.id == Notifications.CHANNEL_ATTENTION })
        assertEquals(1, manager.notificationChannels.count { it.id == Notifications.CHANNEL_CONNECTION })
        assertNull(manager.getNotificationChannel("attention"))
    }
}
