package com.entitysystems.dyson.remote.background

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import com.entitysystems.dyson.remote.DysonApp
import com.entitysystems.dyson.remote.storage.AppSettings
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

/** Boot, package replaced and a changed exact-alarm permission: re-arm only when the settings and a last host allow it. Never starts the service. */
internal suspend fun rearmFromSettings(settings: Flow<AppSettings>, scheduler: ReconnectScheduler) {
    val s = settings.first()
    if (s.keepConnected && s.autoReconnect && s.lastActiveHostId != null) scheduler.arm(s.intervalMin, 0)
}

/**
 * The system broadcasts that re-arm the reconnect alarm. Exported because they need it (all three are protected broadcasts other
 * apps cannot send); any other action is ignored. The tick itself goes to the non-exported [ReconnectTickReceiver].
 */
class ReconnectReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val container = (context.applicationContext as? DysonApp)?.container ?: return
        val work: suspend () -> Unit = when (intent.action) {
            Intent.ACTION_BOOT_COMPLETED, Intent.ACTION_MY_PACKAGE_REPLACED, ACTION_EXACT_ALARM_PERMISSION_CHANGED -> suspend {
                // A held or probing keeper has no alarm to re-arm; the permission change must not add one.
                val state = container.keeper.state.value
                if (state != KeeperState.Held && state != KeeperState.Probing) rearmFromSettings(container.settingsStore.data, container.scheduler)
            }
            else -> return
        }
        val pending = goAsync()
        container.appScope.launch { try { work() } finally { pending?.finish() } }
    }

    companion object {
        /** Private action of the alarm's explicit PendingIntent ([ReconnectTickReceiver]). */
        const val ACTION_TICK = "com.entitysystems.dyson.remote.action.RECONNECT_TICK"

        // AlarmManager.ACTION_SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED (API 31); a literal keeps minSdk 29 lint-clean.
        const val ACTION_EXACT_ALARM_PERMISSION_CHANGED = "android.app.action.SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED"
    }
}

/** The reconnect alarm tick. Not exported: only the alarm's PendingIntent (sent as this app) reaches it, so no app can forge a tick. */
class ReconnectTickReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != ReconnectReceiver.ACTION_TICK) return
        val container = (context.applicationContext as? DysonApp)?.container ?: return
        val exact = intent.getBooleanExtra(AlarmReconnectScheduler.EXTRA_EXACT, false)
        val pending = goAsync()
        // Exact: done once the service runs (the probe goes on in the process the service keeps alive). Inexact: done after the short scan.
        container.appScope.launch { try { withTimeoutOrNull(TICK_WAIT_MS) { container.keeper.onAlarmTick(exact).await() } } finally { pending?.finish() } }
    }

    private companion object {
        const val TICK_WAIT_MS = 20_000L
    }
}
