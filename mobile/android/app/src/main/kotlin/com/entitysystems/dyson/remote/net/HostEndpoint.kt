package com.entitysystems.dyson.remote.net

import okhttp3.HttpUrl

/** Where a host lives and which certificate it must present. Always https; [id] keys the client cache. */
data class HostEndpoint(val id: String, val address: String, val port: Int, val fingerprint: String) {
    fun url(vararg segments: String): HttpUrl =
        HttpUrl.Builder().scheme("https").host(address).port(port).apply { segments.forEach(::addPathSegment) }.build()

    companion object {
        /** OkHttp's host() throws (not null) for "http://x", "a b", "1.2.3.4/"; false for anything it would reject. */
        fun isValidHost(host: String): Boolean = runCatching { HttpUrl.Builder().scheme("https").host(host) }.isSuccess
    }
}
