package com.entitysystems.dyson.remote.net

import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import okhttp3.Interceptor
import okhttp3.OkHttpClient
import okhttp3.logging.HttpLoggingInterceptor

/** Adds certificate pinning to [builder]; also used by the hub in SignalR's setHttpClientBuilderCallback. */
fun applyPinning(builder: OkHttpClient.Builder, pin: String): OkHttpClient.Builder {
    val tm = PinningTrustManager(pin)
    return builder.sslSocketFactory(socketFactory(tm), tm).hostnameVerifier(PinnedHostnameVerifier)
}

/**
 * Per-host pinned OkHttp clients (there is no unpinned client). ponytail: one cached client per host id and pin,
 * fine for a handful of hosts. Logging is debug-only, BASIC level, Authorization redacted.
 */
class HttpClients(userAgent: String, debug: Boolean) {
    private val base: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(3, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS)
        .addInterceptor(Interceptor { it.proceed(it.request().newBuilder().header("User-Agent", userAgent).build()) })
        .apply {
            if (debug) {
                addInterceptor(
                    HttpLoggingInterceptor().apply {
                        level = HttpLoggingInterceptor.Level.BASIC
                        redactHeader("Authorization")
                    },
                )
            }
        }
        .build()

    private val cache = ConcurrentHashMap<String, OkHttpClient>()

    fun forHost(hostId: String, pin: String): OkHttpClient =
        cache.getOrPut("$hostId|${pin.lowercase()}") { applyPinning(base.newBuilder(), pin).build() }

    /** A client that trusts anything and records the presented leaf hash; only for the manual /info probe. */
    fun capturing(): Pair<OkHttpClient, CaptureTrustManager> {
        val tm = CaptureTrustManager()
        return base.newBuilder().sslSocketFactory(socketFactory(tm), tm).hostnameVerifier(PinnedHostnameVerifier).build() to tm
    }
}
