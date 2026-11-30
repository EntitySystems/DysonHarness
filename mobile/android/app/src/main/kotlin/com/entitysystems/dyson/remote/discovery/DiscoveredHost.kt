package com.entitysystems.dyson.remote.discovery

/** A desktop seen on the network, keyed by TXT `id` (never by service name). Port comes from SRV. */
data class DiscoveredHost(
    val id: String,
    val name: String,
    val ver: String?,
    val api: Int?,
    val fp: String?,
    val incompatible: Incompatible?,
    val addresses: List<String>,
    val port: Int,
) {
    val compatible get() = incompatible == null

    /**
     * IPv4 first, then IPv6 global/ULA. Link-local is dropped: its scope id is stripped on discovery, and an unscoped fe80:: address
     * cannot be connected to. ponytail: only the best address is used, there is no try-each-with-3s fallback yet.
     */
    val bestAddress: String? get() = addresses.filterNot(::isLinkLocal).minByOrNull(::addressRank)
}

// fe80::/10 covers fe80 through febf.
private fun isLinkLocal(a: String) = a.length >= 4 && a.substring(0, 4).lowercase().let { it.startsWith("fe") && it[2] in "89ab" }

private fun addressRank(a: String): Int = if (!a.contains(':')) 0 else 1
