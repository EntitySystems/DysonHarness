package co.entitysystems.dysonremote

import android.content.Context
import androidx.datastore.core.DataStoreFactory
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.ProcessLifecycleOwner
import co.entitysystems.dysonremote.background.AlarmReconnectScheduler
import co.entitysystems.dysonremote.background.AndroidServiceStarter
import co.entitysystems.dysonremote.background.AndroidTickEnvironment
import co.entitysystems.dysonremote.background.AttentionNotifier
import co.entitysystems.dysonremote.background.SessionRefs
import co.entitysystems.dysonremote.background.ConnectionKeeper
import co.entitysystems.dysonremote.background.DesktopConnectionSource
import co.entitysystems.dysonremote.discovery.DiscoveryRepository
import co.entitysystems.dysonremote.discovery.NsdDiscovery
import co.entitysystems.dysonremote.events.AppEventBus
import co.entitysystems.dysonremote.files.WorkImageCache
import co.entitysystems.dysonremote.hub.HubConnectionManager
import co.entitysystems.dysonremote.hub.RemoteHub
import co.entitysystems.dysonremote.hub.androidConnectivity
import co.entitysystems.dysonremote.net.HttpClients
import co.entitysystems.dysonremote.pairing.OkHttpPairingApi
import co.entitysystems.dysonremote.pairing.PairingApi
import co.entitysystems.dysonremote.storage.HostStore
import co.entitysystems.dysonremote.storage.HostsFileSerializer
import co.entitysystems.dysonremote.storage.KeystoreKeySource
import co.entitysystems.dysonremote.storage.SettingsFileSerializer
import co.entitysystems.dysonremote.storage.SettingsStore
import co.entitysystems.dysonremote.storage.TokenCipher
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
