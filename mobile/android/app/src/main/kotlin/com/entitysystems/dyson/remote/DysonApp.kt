package com.entitysystems.dyson.remote

import android.app.Application
import com.entitysystems.dyson.remote.background.Notifications
import com.entitysystems.dyson.remote.hub.HubLifecycle
import com.entitysystems.dyson.remote.share.SHARE_CACHE_DIR
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

class DysonApp : Application() {
    lateinit var container: AppContainer
        private set

    override fun onCreate() {
        super.onCreate()
        container = AppContainer(this)
        // Copies of shared files from a share that died with the process (plan 465).
        // Listed now (cheap), deleted off the main thread: a share started after this point is not in the snapshot.
        val stale = java.io.File(cacheDir, SHARE_CACHE_DIR).listFiles().orEmpty()
        container.appScope.launch(Dispatchers.IO) { stale.forEach { it.deleteRecursively() } }
        Notifications.createChannels(this)
        container.keeper.start() // subscribes before any connection or visibility event
        container.attentionNotifier.start()
        HubLifecycle(container.hubManager, container.bus).install()
    }
}
