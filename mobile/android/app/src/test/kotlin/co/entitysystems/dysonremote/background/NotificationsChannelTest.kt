package co.entitysystems.dysonremote.background

import android.app.Application
import android.app.NotificationChannel
import android.app.NotificationManager
import android.media.AudioAttributes
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.R
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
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
    fun theSilentAttentionChannelHasNoSoundAndNoVibration() {
        Notifications.createChannels(app)

        val silent = manager.getNotificationChannel(Notifications.CHANNEL_ATTENTION_SILENT)
        assertEquals("attention_silent_v1", silent.id)
        assertEquals(NotificationManager.IMPORTANCE_DEFAULT, silent.importance)
        assertNull(silent.sound)
        assertFalse(silent.shouldVibrate())
        assertEquals(app.getString(R.string.notif_channel_attention_silent), silent.name)
        assertEquals(Notifications.CHANNEL_ATTENTION_SILENT, Notifications.attentionChannelId(silent = true))
        assertEquals(Notifications.CHANNEL_ATTENTION, Notifications.attentionChannelId(silent = false))
        assertEquals(Notifications.CHANNEL_ATTENTION_SILENT, Notifications.attentionChannelId(true, NotificationManager.IMPORTANCE_HIGH))
        // A user-lowered attention channel is already quiet and less prominent than the silent twin: keep it.
        assertEquals(Notifications.CHANNEL_ATTENTION, Notifications.attentionChannelId(true, NotificationManager.IMPORTANCE_LOW))
    }

    @Test
    fun aBlockedAttentionChannelAlsoBlocksSilentPosts() {
        legacy(NotificationManager.IMPORTANCE_NONE) // migrates to a blocked attention_v2
        Notifications.createChannels(app)
        val spec = NotificationSpec(AttentionKind.Question, "s1", "s1", null)

        Notifications.attention(app, "h1", spec, "x", silent = true)

        assertTrue(shadowOf(manager).allNotifications.isEmpty())
    }

    @Test
    fun createChannelsIsIdempotent() {
        Notifications.createChannels(app)
        Notifications.createChannels(app)

        assertEquals(1, manager.notificationChannels.count { it.id == Notifications.CHANNEL_ATTENTION })
        assertEquals(1, manager.notificationChannels.count { it.id == Notifications.CHANNEL_CONNECTION })
        assertEquals(1, manager.notificationChannels.count { it.id == Notifications.CHANNEL_ATTENTION_SILENT })
        assertNull(manager.getNotificationChannel("attention"))
    }
}
