package co.entitysystems.dysonremote.settings

import android.app.Activity
import android.app.AlarmManager
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.os.Build
import android.os.PowerManager
import android.provider.Settings
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.core.app.ActivityCompat
import androidx.core.app.NotificationManagerCompat
import androidx.core.net.toUri
import androidx.lifecycle.compose.LifecycleResumeEffect
import androidx.lifecycle.compose.collectAsStateWithLifecycle

private const val POST_NOTIFICATIONS = "android.permission.POST_NOTIFICATIONS"

/**
 * S12 sheet layer: owns every system check and system intent, so [SettingsScreen] stays a plain function of its parameters.
 * The host shows it while its own saveable flag is set and clears the flag in [onClose].
 */
@Composable
fun SettingsRoute(vm: SettingsViewModel, onClose: () -> Unit) {
    val context = LocalContext.current
    val settings by vm.state.collectAsStateWithLifecycle()
    var system by remember { mutableStateOf(readSystem(context)) }
    // The user comes back from system settings: re-read permission, alarm and battery state.
    LifecycleResumeEffect(Unit) {
        system = readSystem(context)
        onPauseOrDispose { }
    }
    val request = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) {
        vm.onNotifPromptShown()
        system = readSystem(context)
    }
    SettingsScreen(
        settings = settings,
        system = system,
        onClose = onClose,
        onKeepConnected = vm::onKeepConnected,
        onAutoReconnect = vm::onAutoReconnect,
        onInterval = vm::onInterval,
        onNotifyAttention = vm::onNotifyAttention,
        onExactAlarm = {
            if (Build.VERSION.SDK_INT >= 31) {
                context.startSafely(Intent(Settings.ACTION_REQUEST_SCHEDULE_EXACT_ALARM, "package:${context.packageName}".toUri()))
            }
        },
        onNotifications = {
            val activity = context.findActivity()
            val canAsk = Build.VERSION.SDK_INT >= 33 && !system.notificationsOn &&
                (settings?.notifPromptShown != true || (activity != null && ActivityCompat.shouldShowRequestPermissionRationale(activity, POST_NOTIFICATIONS)))
            if (canAsk) {
                request.launch(POST_NOTIFICATIONS)
            } else {
                context.startSafely(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, context.packageName))
            }
        },
        // The list, not the direct prompt (Play policy).
        onBattery = { context.startSafely(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS)) },
    )
}

private fun readSystem(context: Context): SettingsSystem {
    val exactMissing = Build.VERSION.SDK_INT >= 31 && context.getSystemService(AlarmManager::class.java)?.canScheduleExactAlarms() == false
    val batteryRestricted = context.getSystemService(PowerManager::class.java)?.isIgnoringBatteryOptimizations(context.packageName) == false
    return SettingsSystem(
        notificationsOn = NotificationManagerCompat.from(context).areNotificationsEnabled(),
        showExactAlarm = exactMissing,
        showBattery = batteryRestricted,
    )
}

private fun Context.findActivity(): Activity? {
    var c: Context? = this
    while (c is ContextWrapper) {
        if (c is Activity) return c
        c = c.baseContext
    }
    return null
}

private fun Context.startSafely(intent: Intent) {
    try {
        startActivity(intent)
    } catch (_: ActivityNotFoundException) {
        // A device without that settings page: the row simply does nothing.
    }
}
