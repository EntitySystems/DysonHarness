package com.entitysystems.dyson.remote.background

import android.app.AlarmManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.Build
import android.os.PowerManager
import android.os.SystemClock
import com.entitysystems.dyson.remote.storage.clampInterval
import kotlin.random.Random

/** Why a tick only re-arms and does nothing else. */
enum class SkipReason { Offline, NotLan, PowerSave }

/** Pure timing and skip rules of the periodic reconnect (plan 443 section 5, "Avoiding reconnect storms"). */
object ReconnectPolicy {
    const val FAILURES_PER_DOUBLING = 6
    const val MAX_INTERVAL_MIN = 60
    const val JITTER = 0.1

    /** The interval after backoff: doubles at every 6 consecutive failures, capped at 60 min; clamped to the allowed choices. */
    fun effectiveMin(intervalMin: Int, failures: Int): Int {
        val doublings = (failures / FAILURES_PER_DOUBLING).coerceIn(0, 4)
        return minOf(clampInterval(intervalMin) shl doublings, MAX_INTERVAL_MIN)
    }

    /** Delay to the next alarm with +-10% jitter ([rnd] injected for tests). */
    fun nextDelayMs(intervalMin: Int, failures: Int, rnd: Random): Long {
        val base = effectiveMin(intervalMin, failures) * 60_000L
        return (base * (1.0 + JITTER * (rnd.nextDouble() * 2 - 1))).toLong()
    }

    /** NSD is LAN-only and the last address is usually a LAN IP, so cellular ticks are pointless; battery saver skips too. */
    fun skipReason(online: Boolean, wifiOrEthernet: Boolean, powerSave: Boolean): SkipReason? = when {
        !online -> SkipReason.Offline
        !wifiOrEthernet -> SkipReason.NotLan
        powerSave -> SkipReason.PowerSave
        else -> null
    }
}

/**
 * The reconnect alarm: one single-shot alarm that the keeper re-arms after every tick. Exact
 * (setExactAndAllowWhileIdle: may start the foreground service) when allowed, otherwise inexact (setAndAllowWhileIdle).
 * The path is in the intent extra [EXTRA_EXACT], so the receiver knows which one fired.
 */
class AlarmReconnectScheduler(
    private val context: Context,
    private val clock: () -> Long = SystemClock::elapsedRealtime,
    private val rnd: Random = Random.Default,
) : ReconnectScheduler {
    private val alarms = context.getSystemService(AlarmManager::class.java)

    fun canScheduleExact(): Boolean = Build.VERSION.SDK_INT < 31 || alarms.canScheduleExactAlarms()

    override fun arm(intervalMin: Int, failures: Int) {
        val at = clock() + ReconnectPolicy.nextDelayMs(intervalMin, failures, rnd)
        if (canScheduleExact()) {
            try {
                alarms.setExactAndAllowWhileIdle(AlarmManager.ELAPSED_REALTIME_WAKEUP, at, pending(exact = true))
                return
            } catch (_: SecurityException) {
                // revoked between the check and the call: fall through to the inexact alarm
            }
        }
        alarms.setAndAllowWhileIdle(AlarmManager.ELAPSED_REALTIME_WAKEUP, at, pending(exact = false))
    }

    // Extras do not take part in PendingIntent identity, so the exact and inexact variants are the same alarm.
    override fun cancel() = alarms.cancel(pending(exact = false))

    private fun pending(exact: Boolean): PendingIntent = PendingIntent.getBroadcast(
        context,
        REQUEST_CODE,
        Intent(context, ReconnectTickReceiver::class.java).setAction(ReconnectReceiver.ACTION_TICK).putExtra(EXTRA_EXACT, exact),
        PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
    )

    companion object {
        const val REQUEST_CODE = 4430
        const val EXTRA_EXACT = "exact"
    }
}

/** What a tick needs from the device: whether to skip it, and how to tell the user the desktop is nearby. */
interface TickEnvironment {
    fun skipReason(): SkipReason?
    fun notifyAvailable(label: String)
}

object NoTickEnvironment : TickEnvironment {
    override fun skipReason(): SkipReason? = null
    override fun notifyAvailable(label: String) = Unit
}

class AndroidTickEnvironment(private val context: Context) : TickEnvironment {
    override fun skipReason(): SkipReason? {
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val caps = cm.activeNetwork?.let(cm::getNetworkCapabilities)
        val lan = caps != null && (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
        val powerSave = context.getSystemService(PowerManager::class.java).isPowerSaveMode
        return ReconnectPolicy.skipReason(online = caps != null, wifiOrEthernet = lan, powerSave = powerSave)
    }

    override fun notifyAvailable(label: String) = Notifications.available(context, label)
}
