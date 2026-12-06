package com.entitysystems.dyson.remote

import android.app.Application
import com.entitysystems.dyson.remote.hub.HubLifecycle

class DysonApp : Application() {
    lateinit var container: AppContainer
        private set

    override fun onCreate() {
        super.onCreate()
        container = AppContainer(this)
        HubLifecycle(container.hubManager, container.bus).install()
    }
}
