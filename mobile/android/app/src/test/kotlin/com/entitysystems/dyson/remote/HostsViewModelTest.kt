package com.entitysystems.dyson.remote

import com.entitysystems.dyson.remote.discovery.Discovery
import com.entitysystems.dyson.remote.discovery.DiscoveredHost
import com.entitysystems.dyson.remote.discovery.HostsViewModel
import com.entitysystems.dyson.remote.discovery.Incompatible
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.nav.Route
import com.entitysystems.dyson.remote.testing.FP
import com.entitysystems.dyson.remote.testing.FakeDataStore
import com.entitysystems.dyson.remote.testing.FakeDiscovery
import com.entitysystems.dyson.remote.testing.FakeDysonServer.Companion.TOKEN
import com.entitysystems.dyson.remote.testing.testHostStore
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.launch
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

@OptIn(ExperimentalCoroutinesApi::class)
class HostsViewModelTest {
    private val data = FakeDataStore()
    private val store = testHostStore(store = data)
    private val discovery = FakeDiscovery()
    private val other = "b".repeat(64)

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() = Dispatchers.resetMain()

    private fun host(id: String, fp: String? = FP, api: Int? = 1, incompatible: Incompatible? = null, addresses: List<String> = listOf("10.0.0.2")) =
        DiscoveredHost(id, "Host $id", "2.14.0", api, fp, incompatible, addresses, 47100)

    private suspend fun pair(id: String, withToken: Boolean = true) {
        store.savePendingPin(id, "Host $id", "10.0.0.9", 47100, FP, 1)
        if (withToken) store.savePairing(id, TOKEN, "dev-$id", "Pixel")
    }

    private fun TestScope.vm(): HostsViewModel {
        val v = HostsViewModel(store, discovery, apiMajor = 1)
        backgroundScope.launch(UnconfinedTestDispatcher(testScheduler)) { v.state.collect {} }
        runCurrent()
        return v
    }

    @Test
    fun discoveredHostsAreMergedAndListedOnTheNetwork() = runTest {
        val v = vm()
        discovery.flow.value = Discovery(listOf(host("a"), host("b")))
        runCurrent()
        assertEquals(listOf("a", "b"), v.state.value.onNetwork.map { it.id })
        assertTrue(v.state.value.paired.isEmpty())
    }

    @Test
    fun lostServicesDisappear() = runTest {
        val v = vm()
        discovery.flow.value = Discovery(listOf(host("a")))
        runCurrent()
        discovery.flow.value = Discovery()
        runCurrent()
        assertTrue(v.state.value.onNetwork.isEmpty())
    }

    @Test
    fun aPairedHostThatIsOfflineStaysListed() = runTest {
        pair("a")
        val v = vm()
        val row = v.state.value.paired.single()
        assertFalse(row.online)
        assertFalse(row.identityChanged)
        assertTrue(v.state.value.onNetwork.isEmpty())
    }

    @Test
    fun aPairedHostThatIsOnlineIsNotListedTwice() = runTest {
        pair("a")
        val v = vm()
        discovery.flow.value = Discovery(listOf(host("a"), host("b")))
        runCurrent()
        assertTrue(v.state.value.paired.single().online)
        assertEquals(listOf("b"), v.state.value.onNetwork.map { it.id })
    }

    @Test
    fun aPinnedButUnpairedEntryIsNotPaired() = runTest {
        pair("a", withToken = false)
        assertTrue(vm().state.value.paired.isEmpty())
    }

    @Test
    fun aDifferentCertificateFlagsIdentityChangedAndBlocks() = runTest {
        pair("a")
        val v = vm()
        discovery.flow.value = Discovery(listOf(host("a", fp = other)))
        runCurrent()
        val row = v.state.value.paired.single()
        assertTrue(row.identityChanged)
        v.onPairedClick(row); runCurrent()
        assertEquals(Route.Blocked("a", BlockReason.IdentityChanged), v.pendingNav.value)
        v.onNavHandled()
        assertEquals(null, v.pendingNav.value)
    }

    @Test
    fun tappingAPairedHostGoesToWorkDirsOrPairing() = runTest {
        pair("a")
        pair("b", withToken = false)
        data.updateData { f -> f.copy(hosts = f.hosts.map { if (it.id == "b") it.copy(pairedUtc = "2026-11-29T00:00:00Z") else it }) }
        val v = vm()
        v.onPairedClick(v.state.value.paired.first { it.host.id == "a" }); runCurrent()
        assertEquals(Route.WorkDirs("a"), v.pendingNav.value)
        v.onPairedClick(v.state.value.paired.first { it.host.id == "b" }); runCurrent()
        assertEquals(Route.Pairing("b"), v.pendingNav.value)
    }

    @Test
    fun anApiMismatchOnADiscoveredHostBlocksWithoutPinning() = runTest {
        val v = vm()
        v.onDiscoveredClick(host("a", api = 2, incompatible = Incompatible.Api)); runCurrent()
        assertEquals(Route.Blocked("a", BlockReason.UpdateApp), v.pendingNav.value)
        v.onDiscoveredClick(host("b", api = 0, incompatible = Incompatible.Api)); runCurrent()
        assertEquals(Route.Blocked("b", BlockReason.UpdateDesktop), v.pendingNav.value)
        v.onDiscoveredClick(host("c", api = 1, fp = null, incompatible = Incompatible.Tls)); runCurrent()
        assertEquals(Route.Blocked("c", BlockReason.UpdateDesktop), v.pendingNav.value)
        assertTrue(data.file.hosts.isEmpty())
    }

    @Test
    fun tappingACompatibleHostPinsItAndGoesToPairing() = runTest {
        val v = vm()
        v.onDiscoveredClick(host("a")); runCurrent()
        assertEquals(Route.Pairing("a"), v.pendingNav.value)
        val saved = data.file.hosts.single()
        assertEquals(FP, saved.fingerprint)
        assertEquals("10.0.0.2", saved.lastAddress)
        assertEquals(null, saved.pairedUtc)
    }

    @Test
    fun linkLocalAddressesAreNeverPicked() {
        assertEquals(null, host("a", addresses = listOf("fe80::1")).bestAddress)
        assertEquals("2001:db8::1", host("a", addresses = listOf("fe80::1", "2001:db8::1")).bestAddress)
        assertEquals(null, host("a", addresses = listOf("febf::1")).bestAddress)
        assertEquals("fec0::1", host("a", addresses = listOf("fec0::1")).bestAddress)
    }

    @Test
    fun aWorkingLastAddressIsNotOverwrittenByTheDiscoveredPick() = runTest {
        pair("a") // lastAddress 10.0.0.9
        val v = vm()
        discovery.flow.value = Discovery(listOf(host("a", addresses = listOf("10.0.0.2", "10.0.0.9"))))
        runCurrent()
        v.onPairedClick(v.state.value.paired.single()); runCurrent()
        assertEquals("10.0.0.9", data.file.hosts.single().lastAddress)
        // Discovery no longer lists the stored address: take the new one.
        discovery.flow.value = Discovery(listOf(host("a", addresses = listOf("10.0.0.2"))))
        runCurrent()
        v.onPairedClick(v.state.value.paired.single()); runCurrent()
        assertEquals("10.0.0.2", data.file.hosts.single().lastAddress)
    }

    @Test
    fun aChangedDesktopPortIsRefreshedEvenWhenTheAddressIsKept() = runTest {
        pair("a") // 10.0.0.9:47100
        val v = vm()
        discovery.flow.value = Discovery(listOf(host("a", addresses = listOf("10.0.0.9")).copy(port = 47200)))
        runCurrent()
        v.onPairedClick(v.state.value.paired.single()); runCurrent()
        val saved = data.file.hosts.single()
        assertEquals("10.0.0.9", saved.lastAddress)
        assertEquals(47200, saved.port)
    }

    @Test
    fun aFailedScanIsReportedAndRetryRestartsIt() = runTest {
        val v = vm()
        discovery.flow.value = Discovery(failed = true)
        runCurrent()
        assertTrue(v.state.value.discoveryFailed)
        discovery.flow.value = Discovery()
        v.onRetryDiscovery(); runCurrent()
        assertFalse(v.state.value.discoveryFailed)
    }

    @Test
    fun forgetRemovesTheHostAndCallsDelete() = runTest {
        pair("a")
        val v = vm()
        v.onForget("a"); runCurrent()
        assertTrue(data.file.hosts.isEmpty())
    }
}
