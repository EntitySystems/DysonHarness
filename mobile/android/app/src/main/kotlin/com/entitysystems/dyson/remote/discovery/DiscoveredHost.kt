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

    /** IPv4 first, then IPv6 global/ULA, link-local last (plan Discovery > Multiple hosts). */
    val bestAddress: String? get() = addresses.minByOrNull(::addressRank)
}

private fun addressRank(a: String): Int = when {
    !a.contains(':') -> 0
    a.startsWith("fe80", ignoreCase = true) -> 2
    else -> 1
}
