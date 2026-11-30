package com.entitysystems.dyson.remote

import com.entitysystems.dyson.remote.storage.HostStore
import com.entitysystems.dyson.remote.storage.HostsFileSerializer
import com.entitysystems.dyson.remote.storage.KeySource
import com.entitysystems.dyson.remote.storage.TokenCipher
import com.entitysystems.dyson.remote.testing.FP
import com.entitysystems.dyson.remote.testing.FakeDysonServer
import com.entitysystems.dyson.remote.testing.FakeDataStore
import com.entitysystems.dyson.remote.testing.FakePairingApi
import com.entitysystems.dyson.remote.testing.softwareKeySource
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.util.Base64
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class TokenCipherTest {
    private val cipher = TokenCipher(softwareKeySource())

    @Test
    fun roundTrip() {
        val enc = cipher.encrypt(FakeDysonServer.TOKEN, "host-1")!!
        assertFalse(enc.contains("dyson1"))
        assertEquals(FakeDysonServer.TOKEN, cipher.decrypt(enc, "host-1"))
        assertNotEquals(enc, cipher.encrypt(FakeDysonServer.TOKEN, "host-1")) // random IV
    }

    @Test
    fun wrongAadTamperAndGarbageYieldNull() {
        val enc = cipher.encrypt(FakeDysonServer.TOKEN, "host-1")!!
        assertNull(cipher.decrypt(enc, "host-2"))
        val raw = Base64.getDecoder().decode(enc).also { it[it.size - 1] = (it[it.size - 1].toInt() xor 1).toByte() }
        assertNull(cipher.decrypt(Base64.getEncoder().encodeToString(raw), "host-1"))
        assertNull(cipher.decrypt("not base64 !!", "host-1"))
        assertNull(cipher.decrypt("AAAA", "host-1"))
    }

    @Test
    fun missingKeyMeansNoToken() {
        val none = TokenCipher(KeySource { null })
        assertNull(none.encrypt("t", "h"))
        assertNull(none.decrypt(cipher.encrypt("t", "h")!!, "h"))
    }

    @Test
    fun tokenIsNeverPlainOnDiskAndForgetCallsDeleteMe() = runBlocking {
        val data = FakeDataStore()
        val api = FakePairingApi()
        val store = HostStore(data, cipher, api)
        store.savePendingPin("h", "Studio PC", "10.0.0.2", 47100, FP.uppercase(), 1)
        assertEquals(FP, store.host("h")!!.fingerprint) // pins are stored lowercase
        assertTrue(store.savePairing("h", FakeDysonServer.TOKEN, "dev-1", "Pixel 9"))
        // What DataStore would write: the token must not appear, the ciphertext must.
        val disk = ByteArrayOutputStream().also { HostsFileSerializer.writeTo(data.file, it) }.toString(Charsets.UTF_8)
        assertFalse(disk, disk.contains(FakeDysonServer.TOKEN))
        assertTrue(disk.contains("tokenCiphertext"))
        assertEquals(HostsFileSerializer.readFrom(ByteArrayInputStream(disk.toByteArray())), data.file)
        assertEquals(FakeDysonServer.TOKEN, store.token("h"))
        assertEquals(FakeDysonServer.TOKEN, store.tokenBlocking("h"))

        store.clearToken("h")
        assertNull(store.token("h"))
        assertNotNull(store.host("h")) // the pin stays

        store.savePairing("h", FakeDysonServer.TOKEN, "dev-1", "Pixel 9")
        store.forget("h")
        assertEquals(listOf(FakeDysonServer.TOKEN), api.deleteMeCalls)
        assertNull(store.host("h"))
    }

    @Test
    fun corruptFileReadsAsEmpty() = runBlocking {
        assertTrue(HostsFileSerializer.readFrom(ByteArrayInputStream("{ not json".toByteArray())).hosts.isEmpty())
    }
}
