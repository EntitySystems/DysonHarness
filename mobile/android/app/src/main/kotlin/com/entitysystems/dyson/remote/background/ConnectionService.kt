package com.entitysystems.dyson.remote.background

import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.util.Log
import androidx.core.app.ServiceCompat
import com.entitysystems.dyson.remote.DysonApp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.DisconnectReason
import com.entitysystems.dyson.remote.events.Topics
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch

/**
 * The connection foreground service (connectedDevice, D1). It owns no connection: the keeper holds the hub
 * ([com.entitysystems.dyson.remote.hub.HubConnectionManager.setHeld]) and this service only keeps the process foreground and
 * shows the status. It stops itself when the keeper leaves Held or Probing (an exact reconnect tick).
 */
class ConnectionService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private var watch: Job? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val keeper = (application as DysonApp).container.keeper
        if (intent?.action == ACTION_DISCONNECT) {
            (application as DysonApp).container.bus.publish(
                Topics.Connection,
                ConnectionEvent.UserDisconnect(keeper.hostId, DisconnectReason.Notification),
            )
            stopSelf()
            return START_NOT_STICKY
        }
        // Must come first: startForegroundService() requires it within a few seconds.
        try {
            ServiceCompat.startForeground(this, Notifications.CONNECTION_ID, Notifications.connection(this, text(keeper.model.value)), ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
        } catch (e: RuntimeException) {
            // Not allowed any more (the exemption window passed, API 31+): give up; the keeper's next tick retries.
            Log.w("ConnectionService", "startForeground refused", e)
            stopSelf()
            return START_NOT_STICKY
        }
        watch?.cancel()
        watch = scope.launch {
            keeper.model.map { it.state to text(it) }.distinctUntilChanged().collect { (state, text) ->
                if (state != KeeperState.Held && state != KeeperState.Probing) return@collect stopSelf()
                getSystemService(NotificationManager::class.java).notify(Notifications.CONNECTION_ID, Notifications.connection(this@ConnectionService, text))
            }
        }
        return START_NOT_STICKY
    }

    private fun text(m: KeepModel): String = when {
        m.state == KeeperState.Probing -> getString(R.string.notif_looking, m.label.orEmpty())
        m.connected -> getString(R.string.notif_connected, m.label.orEmpty())
        else -> getString(R.string.notif_reconnecting, m.label.orEmpty())
    }

    /** API 35+: the system ran the service out of time; connectedDevice has no limit, but stop cleanly if it ever fires. */
    override fun onTimeout(startId: Int, fgsType: Int) {
        stopSelf()
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    companion object {
        const val ACTION_DISCONNECT = "com.entitysystems.dyson.remote.action.DISCONNECT"
    }
}
