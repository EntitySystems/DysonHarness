package com.entitysystems.dyson.remote.net

import okhttp3.HttpUrl

/** Where a host lives and which certificate it must present. Always https; [id] keys the client cache. */
data class HostEndpoint(val id: String, val address: String, val port: Int, val fingerprint: String) {
    fun url(vararg segments: String): HttpUrl =
        HttpUrl.Builder().scheme("https").host(address).port(port).apply { segments.forEach(::addPathSegment) }.build()
}
