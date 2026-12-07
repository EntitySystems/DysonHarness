package com.entitysystems.dyson.remote.net

import android.util.Log
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import okhttp3.Interceptor
import okhttp3.OkHttpClient
import okhttp3.logging.HttpLoggingInterceptor

private val MEDIA_TOKEN_PATH = Regex("""/api/remote/media/[^\s?]+""")

/** The media token is a bearer-like secret in the URL path (C32): it must never reach a log line. */
internal fun redactMediaToken(message: String): String = MEDIA_TOKEN_PATH.replace(message, "/api/remote/media/<redacted>")

/** Adds certificate pinning to [builder]; also used by the hub in SignalR's setHttpClientBuilderCallback. */
fun applyPinning(builder: OkHttpClient.Builder, pin: String): OkHttpClient.Builder {
    val tm = PinningTrustManager(pin)
    return builder.sslSocketFactory(socketFactory(tm), tm).hostnameVerifier(PinnedHostnameVerifier)
}

/**
 * Per-host pinned OkHttp clients (there is no unpinned client). ponytail: one cached client per host id and pin,
 * fine for a handful of hosts. Logging is debug-only, BASIC level, Authorization and the media token path redacted.
 */
class HttpClients(userAgent: String, debug: Boolean) {
    private val base: OkHttpClient = OkHttpClient.Builder()
        .connectTimeout(3, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS)
        .addInterceptor(Interceptor { it.proceed(it.request().newBuilder().header("User-Agent", userAgent).build()) })
        .apply {
            if (debug) {
                addInterceptor(
                    HttpLoggingInterceptor(HttpLoggingInterceptor.Logger { message -> Log.i("OkHttp", redactMediaToken(message)) }).apply {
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
