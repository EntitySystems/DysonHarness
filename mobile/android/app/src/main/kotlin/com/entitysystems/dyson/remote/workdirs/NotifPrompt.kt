package com.entitysystems.dyson.remote.workdirs

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.pm.PackageManager
import android.os.Build
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.platform.LocalContext
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.entitysystems.dyson.remote.storage.SettingsStore
import kotlinx.coroutines.launch

/** What S4 shows for the notification permission prompt (S4.d): the rationale card, its two actions. */
class NotifPrompt(val showCard: Boolean, val onAllow: () -> Unit, val onNotNow: () -> Unit)

/**
 * Asks for POST_NOTIFICATIONS once, in context: the first time S4 is shown connected (after a pairing or any connect) on API 33+,
 * while `notifPromptShown` is false and the permission is missing. The system dialog opens directly, or the S4.d card first when
 * a rationale applies. `notifPromptShown` is set after either answer, so the app never asks unprompted again (S12.c1 is the way
 * back). Same request pattern as SettingsRoute.
 */
@Composable
fun rememberNotifPrompt(settingsStore: SettingsStore, connected: Boolean): NotifPrompt {
    val context = LocalContext.current
    val scope = rememberCoroutineScope()
    val settings by settingsStore.data.collectAsStateWithLifecycle(initialValue = null)
    var card by rememberSaveable { mutableStateOf(false) }
    // A reconnect while the system dialog is open must not launch it a second time.
    var asked by rememberSaveable { mutableStateOf(false) }
    val markShown: () -> Unit = { card = false; scope.launch { settingsStore.update { it.copy(notifPromptShown = true) } } }
    val request = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { markShown() }
    LaunchedEffect(connected, settings?.notifPromptShown) {
        val s = settings ?: return@LaunchedEffect
        if (!connected || asked || s.notifPromptShown || Build.VERSION.SDK_INT < 33) return@LaunchedEffect
        asked = true
        if (ContextCompat.checkSelfPermission(context, Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) {
            markShown()
            return@LaunchedEffect
        }
        val activity = context.findActivity()
        if (activity != null && ActivityCompat.shouldShowRequestPermissionRationale(activity, Manifest.permission.POST_NOTIFICATIONS)) {
            card = true
        } else {
            request.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
    }
    return remember(card) {
        NotifPrompt(
            showCard = card,
            onAllow = { card = false; request.launch(Manifest.permission.POST_NOTIFICATIONS) },
            onNotNow = markShown,
        )
    }
}

private fun Context.findActivity(): Activity? {
    var c: Context? = this
    while (c is ContextWrapper) {
        if (c is Activity) return c
        c = c.baseContext
    }
    return null
}
