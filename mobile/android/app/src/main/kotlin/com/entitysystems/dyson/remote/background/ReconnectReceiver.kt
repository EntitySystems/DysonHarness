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
 * The reconnect alarm tick and the system broadcasts that re-arm it. Exported only because the system broadcasts need it, so any
 * other action is ignored; a forged tick can do no more than an early probe of the last host, which the keeper gates on the
 * settings, visibility and a single in-flight tick. ponytail: no per-alarm secret.
 */
class ReconnectReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val container = (context.applicationContext as? DysonApp)?.container ?: return
        val work: suspend () -> Unit = when (intent.action) {
            ACTION_TICK -> {
                val exact = intent.getBooleanExtra(AlarmReconnectScheduler.EXTRA_EXACT, false)
                // Exact: done once the service runs (the probe goes on in the process the service keeps alive). Inexact: done after the short scan.
                suspend { withTimeoutOrNull(TICK_WAIT_MS) { container.keeper.onAlarmTick(exact).await() } }
            }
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
        /** Private action of the alarm's explicit PendingIntent. */
        const val ACTION_TICK = "com.entitysystems.dyson.remote.action.RECONNECT_TICK"

        // AlarmManager.ACTION_SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED (API 31); a literal keeps minSdk 29 lint-clean.
        const val ACTION_EXACT_ALARM_PERMISSION_CHANGED = "android.app.action.SCHEDULE_EXACT_ALARM_PERMISSION_STATE_CHANGED"
        private const val TICK_WAIT_MS = 20_000L
    }
}
