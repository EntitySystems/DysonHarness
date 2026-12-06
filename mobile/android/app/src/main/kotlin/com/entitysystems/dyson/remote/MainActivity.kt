package com.entitysystems.dyson.remote

import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import com.entitysystems.dyson.remote.background.Notifications
import com.entitysystems.dyson.remote.events.NotificationEvent
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.nav.AppNav
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

class MainActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Dark only: light system-bar icons over the dark window, whatever the system theme says.
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
        )
        val container = (application as DysonApp).container
        setContent {
            DysonTheme {
                AppNav(container)
            }
        }
        // A recreate (rotation) re-delivers the launch intent; its tap was already handled.
        if (savedInstanceState == null) publishOpened(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        publishOpened(intent)
    }

    /** An attention notification tap: tell AppNav (Topics.Notifications). A cold start waits for AppNav to subscribe (no replay). */
    private fun publishOpened(intent: Intent?) {
        val hostId = intent?.getStringExtra(Notifications.EXTRA_HOST_ID) ?: return
        val event = NotificationEvent.Opened(
            hostId = hostId,
            workDirId = intent.getStringExtra(Notifications.EXTRA_WORK_DIR_ID),
            sessionId = intent.getStringExtra(Notifications.EXTRA_SESSION_ID),
        )
        val container = (application as DysonApp).container
        container.appScope.launch {
            // ponytail: polls until the first composition subscribes (cap 5 s); a replay-1 topic would need bus support for one consumer.
            withTimeoutOrNull(5_000) { while (!container.bus.hasSubscribers(Topics.Notifications)) delay(50) }
            container.bus.publish(Topics.Notifications, event)
        }
    }
}
