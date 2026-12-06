package com.entitysystems.dyson.remote

import android.content.Context
import androidx.datastore.core.DataStoreFactory
import com.entitysystems.dyson.remote.discovery.DiscoveryRepository
import com.entitysystems.dyson.remote.discovery.NsdDiscovery
import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.hub.HubConnectionManager
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.hub.androidConnectivity
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.pairing.OkHttpPairingApi
import com.entitysystems.dyson.remote.pairing.PairingApi
import com.entitysystems.dyson.remote.storage.HostStore
import com.entitysystems.dyson.remote.storage.HostsFileSerializer
import com.entitysystems.dyson.remote.storage.KeystoreKeySource
import com.entitysystems.dyson.remote.storage.TokenCipher
import java.io.File
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob

/**
 * Manual DI graph (plan 398, Q5). App-scoped singletons; later slices (HubConnectionManager, ...) add theirs here.
 * ViewModels get them via viewModelFactory initializers.
 */
class AppContainer(val appContext: Context, val bus: AppEventBus = AppEventBus()) {
    /** Outlives every ViewModel: best-effort calls that must finish after the screen is gone (ticket DELETE). */
    val appScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

    val httpClients = HttpClients(userAgent = "DysonRemote-Android/${BuildConfig.VERSION_NAME}", debug = BuildConfig.DEBUG)
    val pairingApi: PairingApi = OkHttpPairingApi(httpClients)

    val hostStore = HostStore(
        DataStoreFactory.create(HostsFileSerializer) { File(appContext.filesDir, "datastore/hosts.json") },
        TokenCipher(KeystoreKeySource()),
        pairingApi,
    )

    val discovery: DiscoveryRepository = NsdDiscovery(appContext, BuildConfig.API_MAJOR)

    /** The one hub connection for the active host (Q15); foreground-only via HubLifecycle (installed by DysonApp). */
    val hubManager = HubConnectionManager(
        scope = appScope,
        tokenBlocking = hostStore::tokenBlocking,
        clearToken = hostStore::clearToken,
        tokenStored = hostStore::tokenStoredBlocking,
        userAgent = "DysonRemote-Android/${BuildConfig.VERSION_NAME}",
        apiMajor = BuildConfig.API_MAJOR,
        connectivity = androidConnectivity(appContext),
        bus = bus,
    )
    val hub = RemoteHub(hubManager)
}
