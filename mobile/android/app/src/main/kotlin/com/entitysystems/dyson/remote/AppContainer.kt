package com.entitysystems.dyson.remote

import android.content.Context
import androidx.datastore.core.DataStoreFactory
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.ProcessLifecycleOwner
import com.entitysystems.dyson.remote.background.AlarmReconnectScheduler
import com.entitysystems.dyson.remote.background.AndroidServiceStarter
import com.entitysystems.dyson.remote.background.AndroidTickEnvironment
import com.entitysystems.dyson.remote.background.AttentionNotifier
import com.entitysystems.dyson.remote.background.SessionRefs
import com.entitysystems.dyson.remote.background.ConnectionKeeper
import com.entitysystems.dyson.remote.background.DesktopConnectionSource
import com.entitysystems.dyson.remote.discovery.DiscoveryRepository
import com.entitysystems.dyson.remote.discovery.NsdDiscovery
import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.files.WorkImageCache
import com.entitysystems.dyson.remote.hub.HubConnectionManager
import com.entitysystems.dyson.remote.hub.RemoteHub
import com.entitysystems.dyson.remote.hub.androidConnectivity
import com.entitysystems.dyson.remote.net.HttpClients
import com.entitysystems.dyson.remote.pairing.OkHttpPairingApi
import com.entitysystems.dyson.remote.pairing.PairingApi
import com.entitysystems.dyson.remote.storage.HostStore
import com.entitysystems.dyson.remote.storage.HostsFileSerializer
import com.entitysystems.dyson.remote.storage.KeystoreKeySource
import com.entitysystems.dyson.remote.storage.SettingsFileSerializer
import com.entitysystems.dyson.remote.storage.SettingsStore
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
        onCredentialsLost = { WorkImageCache.wipe(appContext) }, // forget / revoke: delete cacheDir/work-images
    )

    val settingsStore = SettingsStore(DataStoreFactory.create(SettingsFileSerializer) { File(appContext.filesDir, "datastore/settings.json") })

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

    /** Maps the hub state to a coarse SourceChanged event (subscribes now, before any connection exists). */
    val desktopSource = DesktopConnectionSource(bus, hubManager, hostStore, appScope, discovery)

    /** The reconnect alarm (exact when allowed, else inexact); the receiver re-arms it after boot and package replace. */
    val scheduler = AlarmReconnectScheduler(appContext)

    /** Decides whether the connection foreground service holds the hub; DysonApp calls start() before installing HubLifecycle. */
    val keeper = ConnectionKeeper(
        bus = bus,
        scope = appScope,
        settings = settingsStore.data,
        hold = hubManager::setHeld,
        persistLastHost = { id -> settingsStore.update { it.copy(lastActiveHostId = id) } },
        serviceStarter = AndroidServiceStarter(appContext),
        scheduler = scheduler,
        source = desktopSource,
        tickEnv = AndroidTickEnvironment(appContext),
        hostLabel = { id -> hostStore.host(id)?.name },
        initialVisible = ProcessLifecycleOwner.get().lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED),
    )

    /** Session id to work directory and title, filled by the conversation route; the attention notifier reads it (hub pushes carry only the session id). */
    val sessionRefs = SessionRefs()

    /** Posts attention notifications from bus events only; DysonApp calls start() before any connection. */
    val attentionNotifier = AttentionNotifier(
        context = appContext,
        bus = bus,
        scope = appScope,
        settings = settingsStore.data,
        sessions = sessionRefs,
        initialVisible = ProcessLifecycleOwner.get().lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED),
    )
}
