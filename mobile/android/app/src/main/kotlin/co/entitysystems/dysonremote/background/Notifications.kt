package co.entitysystems.dysonremote.background

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.media.AudioAttributes
import android.net.Uri
import androidx.core.app.NotificationCompat
import androidx.core.app.NotificationManagerCompat
import co.entitysystems.dysonremote.MainActivity
import co.entitysystems.dysonremote.R

/**
 * ponytail: standard notification templates only, no custom layouts.
 *
 * Channel sounds are immutable once created; bump the suffix of [CHANNEL_ATTENTION] to change the sound (F41). The system plays it, so
 * Do Not Disturb and silent mode apply; there is no in-app player.
 */
object Notifications {
    const val CHANNEL_CONNECTION = "connection"
    const val CHANNEL_ATTENTION = "attention_v2"

    /** F63: same posts while the host's desktop window is in use, no sound and no vibration. */
    const val CHANNEL_ATTENTION_SILENT = "attention_silent_v1"
    private const val LEGACY_ATTENTION = "attention"
    const val CONNECTION_ID = 1

    /** MainActivity reads these from a tapped attention notification (published as NotificationEvent.Opened). */
    const val EXTRA_HOST_ID = "hostId"
    const val EXTRA_WORK_DIR_ID = "workDirId"
    const val EXTRA_SESSION_ID = "sessionId"

    /** Stable per-key notification id: 2000 + hash, so the same session or agent replaces its own notification. */
    fun attentionId(key: String): Int = 2000 + (key.hashCode() and 0x7fff_ffff) % 10_000

    /** Needs a real permission check on API 33+ (areNotificationsEnabled covers the runtime permission and the app-level switch). */
    fun canPost(context: Context): Boolean = NotificationManagerCompat.from(context).areNotificationsEnabled()

    /**
     * F63: the silent twin while the desktop is in use (C46 DesktopActive true), else the sounding channel. A user who lowered
     * [CHANNEL_ATTENTION] below DEFAULT already gets no sound there, so it keeps that (less prominent) channel; null = unknown/default.
     */
    fun attentionChannelId(silent: Boolean, attentionImportance: Int? = null): String =
        if (silent && (attentionImportance == null || attentionImportance >= NotificationManager.IMPORTANCE_DEFAULT)) CHANNEL_ATTENTION_SILENT
        else CHANNEL_ATTENTION

    /**
     * One attention notification (DEFAULT channel), grouped per host. [text] is the finished sentence; the tap opens MainActivity with the
     * host / work directory / session extras. The request code is the notification id, so each key keeps its own immutable PendingIntent.
     * No-op without notification permission. [silent] (F63) posts on [CHANNEL_ATTENTION_SILENT], but never when the user blocked
     * [CHANNEL_ATTENTION]: the silent channel must not bypass that.
     */
    fun attention(context: Context, hostId: String, spec: NotificationSpec, text: String, silent: Boolean = false) {
        if (!canPost(context)) return
        val manager = context.getSystemService(NotificationManager::class.java)
        val importance = manager.getNotificationChannel(CHANNEL_ATTENTION)?.importance
        if (silent && importance == NotificationManager.IMPORTANCE_NONE) return
        val id = attentionId(spec.key)
        val open = PendingIntent.getActivity(
            context, id,
            Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                .putExtra(EXTRA_HOST_ID, hostId).putExtra(EXTRA_WORK_DIR_ID, spec.workDirId).putExtra(EXTRA_SESSION_ID, spec.sessionId),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val n = NotificationCompat.Builder(context, attentionChannelId(silent, importance))
            .setSmallIcon(R.drawable.ic_stat_dyson)
            .setContentTitle(context.getString(R.string.app_name))
            .setContentText(text)
            .setContentIntent(open)
            .setGroup("host:$hostId")
            .setCategory(NotificationCompat.CATEGORY_MESSAGE)
            .setAutoCancel(true)
            .build()
        manager.notify(id, n)
    }

    /**
     * The bundled Dyson notify sound (`res/raw/meta_notify.mp3`, same bytes as the desktop chime). Name-based, not the numeric
     * R id: the channel freezes this URI and resource ids can shift between builds.
     */
    fun soundUri(context: Context): Uri = Uri.parse("android.resource://${context.packageName}/raw/meta_notify")

    /**
     * The silent connection channel (LOW, no badge), the attention channel (DEFAULT, [soundUri]) and its silent twin
     * [CHANNEL_ATTENTION_SILENT] (DEFAULT, no sound, no vibration; F63). Idempotent; call from Application.onCreate.
     * Migration: a legacy `attention` channel (system default sound) is deleted once [CHANNEL_ATTENTION] exists; if the user had blocked it
     * (IMPORTANCE_NONE) the new channel starts blocked. Later launches find no legacy channel, so the user's own edits to the new one stay.
     */
    fun createChannels(context: Context) {
        val channel = NotificationChannel(CHANNEL_CONNECTION, context.getString(R.string.notif_channel_connection), NotificationManager.IMPORTANCE_LOW)
            .apply { setShowBadge(false) }
        val manager = context.getSystemService(NotificationManager::class.java)
        manager.createNotificationChannel(channel)
        val legacy = manager.getNotificationChannel(LEGACY_ATTENTION)
        val importance = if (legacy?.importance == NotificationManager.IMPORTANCE_NONE) NotificationManager.IMPORTANCE_NONE else NotificationManager.IMPORTANCE_DEFAULT
        val attention = NotificationChannel(CHANNEL_ATTENTION, context.getString(R.string.notif_channel_attention), importance).apply {
            setSound(
                soundUri(context),
                AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_NOTIFICATION).setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION).build(),
            )
        }
        manager.createNotificationChannel(attention)
        manager.createNotificationChannel(
            NotificationChannel(CHANNEL_ATTENTION_SILENT, context.getString(R.string.notif_channel_attention_silent), NotificationManager.IMPORTANCE_DEFAULT)
                .apply { setSound(null, null); enableVibration(false) },
        )
        if (legacy != null) manager.deleteNotificationChannel(LEGACY_ATTENTION)
    }

    /**
     * Inexact reconnect tick saw the desktop: "{host} is available. Tap to reconnect." Same silent channel and id as the service
     * notification (it never coexists with it). The tap opens MainActivity; a visible app reconnects itself (S4). No-op without the
     * notification permission.
     */
    fun available(context: Context, host: String) {
        val open = PendingIntent.getActivity(
            context, 0, Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val n = NotificationCompat.Builder(context, CHANNEL_CONNECTION)
            .setSmallIcon(R.drawable.ic_stat_dyson)
            .setContentTitle(context.getString(R.string.app_name))
            .setContentText(context.getString(R.string.notif_available, host))
            .setContentIntent(open)
            .setAutoCancel(true)
            .setOnlyAlertOnce(true)
            .build()
        context.getSystemService(NotificationManager::class.java).notify(CONNECTION_ID, n)
    }

    /** The foreground service notification: tap opens the app, Disconnect goes to [ConnectionService]. */
    fun connection(context: Context, text: String): Notification {
        val open = PendingIntent.getActivity(
            context, 0, Intent(context, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val disconnect = PendingIntent.getService(
            context, 1, Intent(context, ConnectionService::class.java).setAction(ConnectionService.ACTION_DISCONNECT),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        return NotificationCompat.Builder(context, CHANNEL_CONNECTION)
            .setSmallIcon(R.drawable.ic_stat_dyson)
            .setContentTitle(context.getString(R.string.app_name))
            .setContentText(text)
            .setContentIntent(open)
            .addAction(0, context.getString(R.string.notif_action_disconnect), disconnect)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .build()
    }
}
