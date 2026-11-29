package com.entitysystems.dyson.remote.discovery

import android.annotation.SuppressLint
import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.ext.SdkExtensions
import androidx.annotation.RequiresApi
import androidx.core.content.ContextCompat
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.channels.awaitClose
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.callbackFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withTimeoutOrNull
import kotlin.coroutines.resume

/** What the Hosts screen sees: the current merged list, or a failure to start scanning (S1 hosts_discovery_failed). */
data class Discovery(val hosts: List<DiscoveredHost> = emptyList(), val failed: Boolean = false)

fun interface DiscoveryRepository {
    /** Cold flow: scanning runs only while collected. */
    fun discover(): Flow<Discovery>
}

/**
 * Collapses services into hosts keyed by TXT `id` (a renamed "Dyson (2)" or the same desktop on two interfaces is one
 * row); addresses are merged, the port comes from SRV. Thread-safe: NSD callbacks arrive on binder threads.
 */
class DiscoveryMerger {
    private class Svc(val info: TxtInfo, val addresses: List<String>, val port: Int)

    private val services = LinkedHashMap<String, Svc>()

    @Synchronized
    fun resolved(serviceName: String, info: TxtInfo, addresses: List<String>, port: Int) {
        services[serviceName] = Svc(info, addresses, port)
    }

    @Synchronized
    fun lost(serviceName: String) {
        services.remove(serviceName)
    }

    @Synchronized
    fun snapshot(): List<DiscoveredHost> =
        services.values.groupBy { it.info.id }.map { (id, list) ->
            val last = list.last()
            DiscoveredHost(
                id = id,
                name = last.info.name,
                ver = last.info.ver,
                api = last.info.api,
                fp = last.info.fp,
                incompatible = last.info.incompatible,
                addresses = list.flatMap { it.addresses }.distinct(),
                port = last.port,
            )
        }.sortedBy { it.name.lowercase() }
}

/**
 * NsdManager discovery of `_dysonharness._tcp`. API >= 34 resolves with registerServiceInfoCallback (live TXT and
 * address updates); older levels use resolveService, which rejects concurrent resolves, so those run one at a time
 * through a queue. A MulticastLock is held while scanning when the T-extension is below 7.
 */
class NsdDiscovery(private val context: Context, private val appMajor: Int) : DiscoveryRepository {

    override fun discover(): Flow<Discovery> = callbackFlow {
        val nsd = context.getSystemService(NsdManager::class.java)
        val merger = DiscoveryMerger()
        val executor = ContextCompat.getMainExecutor(context)
        val lock = if (extensionT() < 7) multicastLock() else null
        val resolveQueue = Channel<NsdServiceInfo>(Channel.UNLIMITED)
        val infoCallbacks = HashMap<String, Any>() // NsdManager.ServiceInfoCallback, API 34+ only

        fun publish() { trySend(Discovery(merger.snapshot())) }

        fun onResolved(info: NsdServiceInfo, addresses: List<String>) {
            val txt = NsdTxt.parse(info.serviceName, info.attributes, appMajor) ?: return
            if (addresses.isNotEmpty()) {
                merger.resolved(info.serviceName, txt, addresses, info.port)
                publish()
            }
        }

        if (Build.VERSION.SDK_INT < 34) {
            launch {
                for (info in resolveQueue) {
                    val resolved = withTimeoutOrNull(RESOLVE_TIMEOUT_MS) { resolveLegacy(nsd, info) }
                    val host = resolved?.host?.hostAddress?.substringBefore('%')
                    if (resolved != null && host != null) onResolved(resolved, listOf(host))
                }
            }
        }

        val listener = object : NsdManager.DiscoveryListener {
            override fun onServiceFound(info: NsdServiceInfo) {
                if (Build.VERSION.SDK_INT >= 34) {
                    synchronized(infoCallbacks) {
                        if (infoCallbacks.containsKey(info.serviceName)) return
                        infoCallbacks[info.serviceName] = registerInfoCallback(nsd, info, executor, ::onResolved)
                    }
                } else {
                    resolveQueue.trySend(info)
                }
            }

            override fun onServiceLost(info: NsdServiceInfo) {
                merger.lost(info.serviceName)
                if (Build.VERSION.SDK_INT >= 34) {
                    synchronized(infoCallbacks) { infoCallbacks.remove(info.serviceName) }?.let { unregisterInfoCallback(nsd, it) }
                }
                publish()
            }

            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) { trySend(Discovery(failed = true)) }
            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) = Unit
            override fun onDiscoveryStarted(serviceType: String) { publish() }
            override fun onDiscoveryStopped(serviceType: String) = Unit
        }

        nsd.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)

        awaitClose {
            runCatching { nsd.stopServiceDiscovery(listener) }
            resolveQueue.close()
            if (Build.VERSION.SDK_INT >= 34) {
                synchronized(infoCallbacks) { infoCallbacks.values.toList().also { infoCallbacks.clear() } }
                    .forEach { unregisterInfoCallback(nsd, it) }
            }
            lock?.let { if (it.isHeld) it.release() }
        }
    }

    private fun extensionT(): Int =
        if (Build.VERSION.SDK_INT >= 30) SdkExtensions.getExtensionVersion(Build.VERSION_CODES.TIRAMISU) else 0

    @SuppressLint("WifiManagerLeak")
    private fun multicastLock(): WifiManager.MulticastLock? =
        (context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager)
            ?.createMulticastLock("dyson-nsd")?.apply { setReferenceCounted(false); acquire() }

    @Suppress("DEPRECATION")
    private suspend fun resolveLegacy(nsd: NsdManager, info: NsdServiceInfo): NsdServiceInfo? =
        suspendCancellableCoroutine { cont ->
            nsd.resolveService(
                info,
                object : NsdManager.ResolveListener {
                    override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) { if (cont.isActive) cont.resume(null) }
                    override fun onServiceResolved(serviceInfo: NsdServiceInfo) { if (cont.isActive) cont.resume(serviceInfo) }
                },
            )
        }

    @RequiresApi(34)
    private fun registerInfoCallback(
        nsd: NsdManager,
        info: NsdServiceInfo,
        executor: java.util.concurrent.Executor,
        onResolved: (NsdServiceInfo, List<String>) -> Unit,
    ): Any {
        val callback = object : NsdManager.ServiceInfoCallback {
            override fun onServiceInfoCallbackRegistrationFailed(errorCode: Int) = Unit
            override fun onServiceUpdated(serviceInfo: NsdServiceInfo) {
                onResolved(serviceInfo, serviceInfo.hostAddresses.mapNotNull { it.hostAddress?.substringBefore('%') })
            }
            override fun onServiceLost() = Unit // the discovery listener's onServiceLost removes the host
            override fun onServiceInfoCallbackUnregistered() = Unit
        }
        nsd.registerServiceInfoCallback(info, executor, callback)
        return callback
    }

    @RequiresApi(34)
    private fun unregisterInfoCallback(nsd: NsdManager, callback: Any) {
        runCatching { nsd.unregisterServiceInfoCallback(callback as NsdManager.ServiceInfoCallback) }
    }

    private companion object {
        const val SERVICE_TYPE = "_dysonharness._tcp"
        const val RESOLVE_TIMEOUT_MS = 5_000L
    }
}
