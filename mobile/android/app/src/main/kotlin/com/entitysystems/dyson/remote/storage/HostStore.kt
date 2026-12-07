package com.entitysystems.dyson.remote.storage

import androidx.datastore.core.DataStore
import androidx.datastore.core.Serializer
import com.entitysystems.dyson.remote.net.HostEndpoint
import com.entitysystems.dyson.remote.pairing.PairingApi
import com.entitysystems.dyson.remote.protocol.DysonJson
import java.io.InputStream
import java.io.OutputStream
import java.time.Instant
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.SerializationException
import kotlinx.serialization.Serializable
import kotlinx.serialization.decodeFromString
import kotlinx.serialization.encodeToString

/**
 * A stored desktop. [fingerprint] is the pin (lowercase hex SHA-256 of the cert DER) and never changes silently.
 * A host that was pinned but not paired yet (manual entry, tapped discovery row) has no [pairedUtc]. [tokenCiphertext]
 * is base64(iv‖ct+tag); the token is never stored in plain text.
 */
@Serializable
data class PairedHost(
    val id: String,
    val name: String,
    val lastAddress: String,
    val port: Int,
    val fingerprint: String,
    val api: Int,
    val deviceId: String? = null,
    val deviceName: String? = null,
    val pairedUtc: String? = null,
    val tokenCiphertext: String? = null,
) {
    val hasToken get() = tokenCiphertext != null
    val endpoint get() = HostEndpoint(id, lastAddress, port, fingerprint)
}

@Serializable
data class HostsFile(val version: Int = 1, val hosts: List<PairedHost> = emptyList())

object HostsFileSerializer : Serializer<HostsFile> {
    override val defaultValue = HostsFile()

    // A corrupt file reads as empty (the user pairs again) instead of crashing the app.
    override suspend fun readFrom(input: InputStream): HostsFile =
        try {
            DysonJson.decodeFromString<HostsFile>(input.readBytes().decodeToString())
        } catch (_: SerializationException) {
            defaultValue
        }

    override suspend fun writeTo(t: HostsFile, output: OutputStream) {
        output.write(DysonJson.encodeToString(t).encodeToByteArray())
    }
}

/** App-scoped store of pinned and paired hosts plus encrypted tokens (hosts.json in filesDir/datastore). */
class HostStore(
    private val store: DataStore<HostsFile>,
    private val cipher: TokenCipher,
    private val api: PairingApi,
    /** Called after a token wipe (revoke, 401) or a forget: AppContainer deletes cacheDir/work-images (plan 464 §5.3). */
    private val onCredentialsLost: () -> Unit = {},
) {
    val hosts: Flow<List<PairedHost>> = store.data.map { it.hosts }

    suspend fun host(id: String): PairedHost? = hosts.first().firstOrNull { it.id == id }

    /**
     * Remembers a host and its pin before pairing. The pin of a host that was paired once is never replaced (a different
     * one needs Forget first); an unpaired entry is simply overwritten.
     */
    suspend fun savePendingPin(id: String, name: String, address: String, port: Int, fingerprint: String, api: Int) {
        store.updateData { f ->
            val existing = f.hosts.firstOrNull { it.id == id && it.pairedUtc != null }
            val updated = existing?.copy(name = name, lastAddress = address, port = port, api = api)
                ?: PairedHost(id, name, address, port, fingerprint.lowercase(), api)
            f.copy(hosts = f.hosts.filterNot { it.id == id } + updated)
        }
    }

    /** Remembers the address that worked. */
    suspend fun updateAddress(id: String, address: String, port: Int) {
        store.updateData { f -> f.copy(hosts = f.hosts.map { if (it.id == id) it.copy(lastAddress = address, port = port) else it }) }
    }

    /** Stores the one-time token (encrypted) with the device id. False when the host is unknown or encryption failed. */
    suspend fun savePairing(hostId: String, token: String, deviceId: String, deviceName: String): Boolean {
        val enc = cipher.encrypt(token, hostId) ?: return false
        var saved = false
        store.updateData { f ->
            saved = f.hosts.any { it.id == hostId }
            f.copy(
                hosts = f.hosts.map {
                    if (it.id == hostId) it.copy(deviceId = deviceId, deviceName = deviceName, pairedUtc = Instant.now().toString(), tokenCiphertext = enc) else it
                },
            )
        }
        return saved
    }

    /**
     * Null when there is no token or it cannot be decrypted. Only a permanent failure (bad tag, invalidated key, corrupt
     * input) wipes the ciphertext; a transient keystore failure keeps it so the next try can succeed.
     */
    suspend fun token(hostId: String): String? {
        val host = host(hostId) ?: return null
        val ct = host.tokenCiphertext ?: return null
        return when (val r = cipher.open(ct, hostId)) {
            is Decrypted.Ok -> r.plain
            Decrypted.Gone -> { clearToken(hostId); null }
            Decrypted.Transient -> null
        }
    }

    /** True while a ciphertext is stored; with a null [token] that means a transient failure. Blocking, like [tokenBlocking]. */
    fun tokenStoredBlocking(hostId: String): Boolean = runBlocking { host(hostId)?.hasToken == true }

    /** For the hub's token provider, which runs on its own thread. ponytail: blocks that thread on disk once per start(). */
    fun tokenBlocking(hostId: String): String? = runBlocking { token(hostId) }

    /** Wipes the token, keeps the pin (401 revoked / invalid_token). */
    suspend fun clearToken(hostId: String) {
        store.updateData { f -> f.copy(hosts = f.hosts.map { if (it.id == hostId) it.copy(tokenCiphertext = null) else it }) }
        onCredentialsLost()
    }

    /** DELETE /api/remote/me best-effort (3 s; offline or 401 is ignored), then remove the entry, pin and ciphertext. */
    suspend fun forget(hostId: String) {
        val host = host(hostId)
        val token = if (host?.hasToken == true) token(hostId) else null
        if (host != null && token != null) withTimeoutOrNull(3_000) { api.deleteMe(host.endpoint, token) }
        store.updateData { f -> f.copy(hosts = f.hosts.filterNot { it.id == hostId }) }
        onCredentialsLost()
    }
}
