package com.entitysystems.dyson.remote.hub

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import androidx.lifecycle.DefaultLifecycleObserver
import androidx.lifecycle.LifecycleOwner
import androidx.lifecycle.ProcessLifecycleOwner
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow

/** Foreground only: ON_START connects, ON_STOP stops after the manager's 5 s grace. Call [install] from Application.onCreate. */
class HubLifecycle(private val manager: HubConnectionManager) : DefaultLifecycleObserver {
    fun install() = ProcessLifecycleOwner.get().lifecycle.addObserver(this)

    override fun onStart(owner: LifecycleOwner) = manager.setForeground(true)
    override fun onStop(owner: LifecycleOwner) = manager.setForeground(false)
}

/** True while a default network exists; the false-to-true flip is the NetworkCallback.onAvailable that skips a wait. */
fun androidConnectivity(context: Context): StateFlow<Boolean> {
    val cm = context.getSystemService(ConnectivityManager::class.java)
    val online = MutableStateFlow(cm.activeNetwork != null)
    cm.registerDefaultNetworkCallback(
        object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { online.value = true }
            override fun onLost(network: Network) { online.value = false }
        },
    )
    return online
}
