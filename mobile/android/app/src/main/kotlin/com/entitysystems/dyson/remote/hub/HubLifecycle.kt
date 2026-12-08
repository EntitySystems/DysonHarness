package com.entitysystems.dyson.remote.hub

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.ProcessLifecycleOwner
import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.AppVisibility
import com.entitysystems.dyson.remote.events.Topics
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

/**
 * ON_START connects, ON_STOP stops after the manager's 5 s grace unless the connection foreground service holds the hub
 * ([HubConnectionManager.setHeld], F35). Visibility is published on
 * [Topics.App] at once, before the manager is told. Call [install] from Application.onCreate.
 */
class HubLifecycle(private val manager: HubConnectionManager, private val bus: AppEventBus) : DefaultLifecycleObserver {
    fun install() = ProcessLifecycleOwner.get().lifecycle.addObserver(this)

    override fun onStart(owner: LifecycleOwner) {
        bus.publish(Topics.App, AppVisibility(true))
        manager.setForeground(true)
    }

    override fun onStop(owner: LifecycleOwner) {
        bus.publish(Topics.App, AppVisibility(false))
        manager.setForeground(false)
    }
}

/** Online while a default network exists. A late onLost for a network that is no longer the default is ignored (wifi -> cellular handover). */
internal class DefaultNetworkTracker<N : Any>(initial: N?) {
    private var current: N? = initial
    private val _online = MutableStateFlow(initial != null)
    val online: StateFlow<Boolean> = _online

    @Synchronized fun available(n: N) { current = n; _online.value = true }
    @Synchronized fun lost(n: N) { if (n == current) { current = null; _online.value = false } }
}

/** True while a default network exists; the false-to-true flip is the NetworkCallback.onAvailable that skips a wait. */
fun androidConnectivity(context: Context): StateFlow<Boolean> {
    val cm = context.getSystemService(ConnectivityManager::class.java)
    val tracker = DefaultNetworkTracker<Network>(cm.activeNetwork)
    cm.registerDefaultNetworkCallback(
        object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) = tracker.available(network)
            override fun onLost(network: Network) = tracker.lost(network)
        },
    )
    return tracker.online
}
