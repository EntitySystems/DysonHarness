package co.entitysystems.dysonremote

import co.entitysystems.dysonremote.discovery.ManualError
import co.entitysystems.dysonremote.discovery.ManualHostViewModel
import co.entitysystems.dysonremote.hub.DefaultNetworkTracker
import co.entitysystems.dysonremote.net.ApiResult
import co.entitysystems.dysonremote.net.HostEndpoint
import co.entitysystems.dysonremote.net.HttpClients
import co.entitysystems.dysonremote.pairing.OkHttpPairingApi
import co.entitysystems.dysonremote.storage.HostStore
import co.entitysystems.dysonremote.storage.KeySource
import co.entitysystems.dysonremote.storage.TokenCipher
import co.entitysystems.dysonremote.testing.FP
import co.entitysystems.dysonremote.testing.FakeDataStore
import co.entitysystems.dysonremote.testing.FakePairingApi
import co.entitysystems.dysonremote.testing.FakeDysonServer.Companion.TOKEN
import co.entitysystems.dysonremote.testing.softwareKeySource
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Regression tests for the bug-review findings (hosts OkHttp rejects, keystore failures, network tracking). */
class ReviewFixesTest {
    @Test
    fun hostsOkHttpRejectsAreInvalidAndNeverThrow() {
        listOf("http://x", "a b", "192.168.1.5/", "", "a/b").forEach { assertFalse(it, HostEndpoint.isValidHost(it)) }
        listOf("192.168.1.5", "name.local", "::1", "2001:db8::1").forEach { assertTrue(it, HostEndpoint.isValidHost(it)) }
    }

    @Test
    fun manualConnectWithABadHostShowsUnreachableInsteadOfCrashing() {
        val store = HostStore(FakeDataStore(), TokenCipher(softwareKeySource()), FakePairingApi())
        val vm = ManualHostViewModel(FakePairingApi(), store, apiMajor = 1, defaultPort = 47100)
        for (bad in listOf("http://x", "a b")) {
            vm.onHostChange(bad)
            vm.onConnect()
            assertEquals(bad, ManualError.Unreachable, vm.state.value.error)
            assertFalse(vm.state.value.loading)
        }
    }

    @Test
    fun pairingApiMapsARejectedHostToUnreachable() = runBlocking {
        val api = OkHttpPairingApi(HttpClients("DysonRemote-Android/test", debug = false))
        assertEquals(ApiResult.Unreachable, api.probe("a b", 47100).first)
        assertEquals(ApiResult.Unreachable, api.info(HostEndpoint("h", "http://x", 47100, FP)))
        assertEquals(ApiResult.Unreachable, api.poll(HostEndpoint("h", "1.2.3.4/", 47100, FP), "t"))
    }

    @Test
    fun aTransientKeystoreFailureKeepsTheCiphertextButADamagedOneIsWiped() = runBlocking {
        val real = softwareKeySource()
        var up = true
        val data = FakeDataStore()
        val store = HostStore(data, TokenCipher(KeySource { if (up) real.key() else null }), FakePairingApi())
        store.savePendingPin("h", "Studio PC", "10.0.0.2", 47100, FP, 1)
        assertTrue(store.savePairing("h", TOKEN, "dev-1", "Pixel"))

        up = false
        assertNull(store.token("h"))
        assertNotNull(data.file.hosts.single().tokenCiphertext) // kept
        assertTrue(store.tokenStoredBlocking("h"))

        up = true
        assertEquals(TOKEN, store.token("h")) // recovered

        data.updateData { f -> f.copy(hosts = f.hosts.map { it.copy(tokenCiphertext = "AAAA") }) } // corrupt
        assertNull(store.token("h"))
        assertNull(data.file.hosts.single().tokenCiphertext) // wiped
        assertFalse(store.tokenStoredBlocking("h"))
    }

    @Test
    fun aLateLostForAnOldNetworkDoesNotGoOffline() {
        val t = DefaultNetworkTracker("wifi")
        t.available("cell") // handover: cellular becomes the default
        t.lost("wifi")      // the old network's onLost arrives late
        assertTrue(t.online.value)
        t.lost("cell")
        assertFalse(t.online.value)
        t.available("wifi")
        assertTrue(t.online.value)
    }
}
