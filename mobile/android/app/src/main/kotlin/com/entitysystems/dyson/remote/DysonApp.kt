package com.entitysystems.dyson.remote

import android.app.Application
import com.entitysystems.dyson.remote.background.Notifications
import com.entitysystems.dyson.remote.hub.HubLifecycle

class DysonApp : Application() {
    lateinit var container: AppContainer
        private set

    override fun onCreate() {
        super.onCreate()
        container = AppContainer(this)
        // Copies of shared files from a share that died with the process (plan 465).
        java.io.File(cacheDir, "share").deleteRecursively()
        Notifications.createChannels(this)
        container.keeper.start() // subscribes before any connection or visibility event
        container.attentionNotifier.start()
        HubLifecycle(container.hubManager, container.bus).install()
    }
}
