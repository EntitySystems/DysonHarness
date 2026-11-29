package com.entitysystems.dyson.remote.discovery

enum class Incompatible { Api, Tls, Fp }

/** Parsed TXT record (C1, C2). [fp] is lowercased and null unless it is 64 hex chars. */
data class TxtInfo(
    val id: String,
    val name: String,
    val ver: String?,
    val api: Int?,
    val fp: String?,
    val incompatible: Incompatible?,
) {
    val compatible get() = incompatible == null
}

object NsdTxt {
    private val HEX64 = Regex("^[0-9a-f]{64}$")

    /** Null when `id` is missing (drop the service). Order of reasons: api, tls, fp. */
    fun parse(serviceName: String, txt: Map<String, ByteArray?>, appMajor: Int): TxtInfo? {
        fun s(key: String) = txt[key]?.toString(Charsets.UTF_8)?.takeIf { it.isNotEmpty() }
        val id = s("id") ?: return null
        val api = s("api")?.trim()?.toIntOrNull()
        val fp = s("fp")?.trim()?.lowercase()?.takeIf { HEX64.matches(it) }
        val reason = when {
            api == null || api != appMajor -> Incompatible.Api
            s("tls") != "1" -> Incompatible.Tls
            fp == null -> Incompatible.Fp
            else -> null
        }
        return TxtInfo(id, s("name") ?: serviceName, s("ver"), api, fp, reason)
    }
}
