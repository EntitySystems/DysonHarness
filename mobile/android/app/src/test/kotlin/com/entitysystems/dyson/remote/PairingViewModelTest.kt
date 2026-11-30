package com.entitysystems.dyson.remote

import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.ViewModel
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.ViewModelStore
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.nav.Route
import com.entitysystems.dyson.remote.net.ApiResult
import com.entitysystems.dyson.remote.pairing.PairingUiState
import com.entitysystems.dyson.remote.pairing.PairingViewModel
import com.entitysystems.dyson.remote.protocol.AuthPoll
import com.entitysystems.dyson.remote.testing.FP
import com.entitysystems.dyson.remote.testing.FakeDataStore
import com.entitysystems.dyson.remote.testing.FakeDysonServer.Companion.HOST_ID
import com.entitysystems.dyson.remote.testing.FakeDysonServer.Companion.TICKET_ID
import com.entitysystems.dyson.remote.testing.FakeDysonServer.Companion.TOKEN
import com.entitysystems.dyson.remote.testing.FakePairingApi
import com.entitysystems.dyson.remote.testing.testHostStore
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.advanceTimeBy
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.runCurrent
import kotlinx.coroutines.test.runTest
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/** Pairing state machine on virtual time (plan 398, Testing > PairingViewModel). */
@OptIn(ExperimentalCoroutinesApi::class)
class PairingViewModelTest {
    private val api = FakePairingApi()
    private val data = FakeDataStore()
    private val store = testHostStore(api, data)
    private val owner = ViewModelStore()
    private val handle = SavedStateHandle()

    @Before fun setMain() = Dispatchers.setMain(StandardTestDispatcher())
    @After fun resetMain() { owner.clear(); Dispatchers.resetMain() }

    private suspend fun seed(fp: String = FP, hostApi: Int = 1) =
        store.savePendingPin(HOST_ID, "Studio PC", "127.0.0.1", 47100, fp, hostApi)

    private fun TestScope.vm(saved: SavedStateHandle = handle): PairingViewModel {
        val factory = object : ViewModelProvider.Factory {
            @Suppress("UNCHECKED_CAST")
            override fun <T : ViewModel> create(modelClass: Class<T>): T =
                PairingViewModel(HOST_ID, saved, store, api, backgroundScope, "Pixel 9", "1.0.0", 1) { testScheduler.currentTime } as T
        }
        return ViewModelProvider(owner, factory)[PairingViewModel::class.java].also { runCurrent() }
    }

    /** advanceTimeBy stops just before [ms]; runCurrent then runs what is due exactly then. */
    private fun TestScope.at(ms: Long) { advanceTimeBy(ms); runCurrent() }

    private fun PairingViewModel.ui() = state.value.ui

    private fun TestScope.requested(): PairingViewModel {
        val v = vm()
        v.onRequest()
        runCurrent()
        return v
    }

    @Test
    fun codeIsShownWhileWaiting() = runTest {
        seed()
        val v = requested()
        assertEquals(PairingUiState.Waiting("048213", 0), v.ui())
        assertEquals(listOf("Pixel 9"), api.createdNames)
        assertEquals(TICKET_ID, handle.get<String>("ticketId"))
        assertEquals("Studio PC", v.state.value.hostName)
    }

    @Test
    fun pollsEveryTwoSeconds() = runTest {
        seed()
        requested()
        at(1999); assertEquals(0, api.pollCalls)
        at(1); assertEquals(1, api.pollCalls)
        at(2000); assertEquals(2, api.pollCalls)
    }

    @Test
    fun retryAfterMsIsRespectedAndClamped() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("pending", 5000)))
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("pending", 100)))   // clamps up to 1 s
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("pending", 60000))) // clamps down to 10 s
        requested()
        at(2000); assertEquals(1, api.pollCalls)
        at(4999); assertEquals(1, api.pollCalls)
        at(1); assertEquals(2, api.pollCalls)
        at(999); assertEquals(2, api.pollCalls)
        at(1); assertEquals(3, api.pollCalls)
        at(9999); assertEquals(3, api.pollCalls)
        at(1); assertEquals(4, api.pollCalls)
    }

    @Test
    fun tooManyPendingWaitsThirtySecondsThenRetries() = runTest {
        seed()
        api.createResults.addLast(ApiResult.RateLimited(30, tooManyPending = true))
        val v = vm()
        v.onRequest(); runCurrent()
        assertEquals(PairingUiState.RateLimited(30, true), v.ui())
        at(1000); assertEquals(PairingUiState.RateLimited(29, true), v.ui())
        at(28_999); assertEquals(1, api.createCalls)
        at(1); assertEquals(2, api.createCalls)
        assertTrue(v.ui() is PairingUiState.Waiting)
    }

    @Test
    fun rateLimitedWaitsRetryAfter() = runTest {
        seed()
        api.createResults.addLast(ApiResult.RateLimited(7, tooManyPending = false))
        requested()
        at(6999); assertEquals(1, api.createCalls)
        at(1); assertEquals(2, api.createCalls)
    }

    @Test
    fun pollingRateLimitWaitsRetryAfterAndShowsTheInlineLine() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.RateLimited(8, tooManyPending = false))
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("pending", 2000)))
        val v = requested()
        at(2000)
        assertEquals(8, (v.ui() as PairingUiState.Waiting).rateLimitedInS)
        at(7999); assertEquals(1, api.pollCalls) // 2 s + Retry-After 8 s
        at(1); assertEquals(2, api.pollCalls)
        at(1000); assertNull((v.ui() as PairingUiState.Waiting).rateLimitedInS)
    }

    @Test
    fun refusedConnectionOnRequestShowsUnreachableAndRetryRequestsAgain() = runTest {
        seed()
        api.createResults.addLast(ApiResult.Unreachable)
        val v = requested()
        assertEquals(PairingUiState.Unreachable, v.ui())
        assertNull(handle.get<String>("ticketId"))
        v.onRetry(); runCurrent()
        assertEquals(2, api.createCalls)
        assertTrue(v.ui() is PairingUiState.Waiting)
    }

    @Test
    fun threeConsecutiveNetworkErrorsShowUnreachableAndRetryResumesTheSameTicket() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Unreachable) // the last result repeats
        val v = requested()
        at(2000); at(2000)
        assertTrue(v.ui() is PairingUiState.Waiting) // two failures are retried silently
        at(2000)
        assertEquals(3, api.pollCalls)
        assertEquals(PairingUiState.Unreachable, v.ui())
        at(10_000); assertEquals(3, api.pollCalls)   // no polling while the error is shown
        assertEquals(TICKET_ID, handle.get<String>("ticketId"))
        api.pollResults.clear()
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("pending", 2000)))
        v.onRetry(); runCurrent()
        assertTrue(v.ui() is PairingUiState.Waiting)
        at(2000)
        assertEquals(4, api.pollCalls)
        assertEquals(1, api.createCalls) // same ticket, no new request
    }

    @Test
    fun aSuccessfulPollResetsTheFailureCount() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Unreachable)
        api.pollResults.addLast(ApiResult.Unreachable)
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("pending", 2000)))
        val v = requested()
        at(2000); at(2000); at(2000); at(2000)
        assertTrue(v.ui() is PairingUiState.Waiting)
    }

    @Test
    fun serverErrorShowsError() = runTest {
        seed()
        api.createResults.addLast(ApiResult.ServerError)
        val v = requested()
        assertEquals(PairingUiState.Error(), v.ui())

        v.onRetry(); runCurrent()
        api.pollResults.addLast(ApiResult.ServerError)
        at(2000)
        assertEquals(PairingUiState.Error(), v.ui())
    }

    @Test
    fun cancelSendsDeleteAndStopsPolling() = runTest {
        seed()
        api.cancelResult = ApiResult.NotFound // already terminal: ignored
        val v = requested()
        v.onCancel(); runCurrent()
        assertEquals(listOf(TICKET_ID), api.cancelled)
        assertNull(handle.get<String>("ticketId"))
        at(20_000); assertEquals(0, api.pollCalls)
    }

    @Test
    fun leavingWhilePendingSendsDeleteThroughAppScope() = runTest {
        seed()
        requested()
        owner.clear(); runCurrent() // system back / swipe: onCleared
        assertEquals(listOf(TICKET_ID), api.cancelled)
    }

    @Test
    fun leavingWhileThePostIsInFlightDeletesTheTicketItReturns() = runTest {
        seed()
        api.createGate = kotlinx.coroutines.CompletableDeferred()
        requested()
        owner.clear(); runCurrent() // back during Requesting
        assertTrue(api.cancelled.isEmpty())
        api.createGate!!.complete(Unit); runCurrent()
        assertEquals(listOf(TICKET_ID), api.cancelled)
    }

    @Test
    fun clearingAfterAcceptedSendsNoDeleteAndKeepsTheToken() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("accepted", token = TOKEN, deviceId = "dev-1")))
        requested()
        at(2000)
        owner.clear(); runCurrent()
        assertTrue(api.cancelled.isEmpty())
        assertEquals(TOKEN, store.token(HOST_ID))
    }

    @Test
    fun clearingAfterATerminalOutcomeSendsNoDelete() = runTest {
        seed()
        api.pollResults.addLast(AuthPollResult.denied)
        requested()
        at(2000)
        owner.clear(); runCurrent()
        assertTrue(api.cancelled.isEmpty())
    }

    @Test
    fun expiredStatusShowsExpiredAndStopsPolling() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("expired")))
        val v = requested()
        at(2000)
        assertEquals(PairingUiState.Expired, v.ui())
        at(20_000); assertEquals(1, api.pollCalls)
    }

    @Test
    fun localExpiryShowsExpiredWithoutServerHelp() = runTest {
        seed()
        api.createResults.addLast(ApiResult.Ok(FakePairingApi.created(expiresInMs = 5000)))
        val v = requested()
        at(4999); assertTrue(v.ui() is PairingUiState.Waiting)
        at(1); assertEquals(PairingUiState.Expired, v.ui())
        val polls = api.pollCalls
        at(20_000); assertEquals(polls, api.pollCalls)
    }

    @Test
    fun notFoundMeansEndedAndIsNeverPolledAgain() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.NotFound)
        val v = requested()
        at(2000)
        assertEquals(PairingUiState.Ended, v.ui())
        at(20_000); assertEquals(1, api.pollCalls)
    }

    @Test
    fun deniedStopsPolling() = runTest {
        seed()
        api.pollResults.addLast(AuthPollResult.denied)
        val v = requested()
        at(2000)
        assertEquals(PairingUiState.Denied, v.ui())
        at(20_000); assertEquals(1, api.pollCalls)
    }

    @Test
    fun acceptedStoresTheTokenBeforeNavigating() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("accepted", token = TOKEN, deviceId = "dev-1")))
        val v = requested()
        at(2000)
        assertEquals(PairingUiState.Accepted, v.ui())
        assertEquals(Route.WorkDirs(HOST_ID), v.state.value.pendingNav)
        // By the time the nav target is visible the encrypted token and the device id are already on disk.
        assertEquals(TOKEN, store.token(HOST_ID))
        val host = store.host(HOST_ID)!!
        assertEquals("dev-1", host.deviceId)
        assertEquals("Pixel 9", host.deviceName)
        assertFalse(data.file.hosts.single().tokenCiphertext!!.contains(TOKEN))
        assertNull(handle.get<String>("ticketId"))
        v.onNavHandled()
        assertNull(v.state.value.pendingNav)
    }

    @Test
    fun acceptedWithoutATokenIsAnError() = runTest {
        seed()
        api.pollResults.addLast(ApiResult.Ok(AuthPoll("accepted")))
        val v = requested()
        at(2000)
        assertEquals(PairingUiState.Error(), v.ui())
        assertNull(v.state.value.pendingNav)
        assertNull(store.token(HOST_ID))
    }

    @Test
    fun theTicketSurvivesRecreationAndPollingResumes() = runTest {
        seed()
        advanceTimeBy(10_000)
        val saved = SavedStateHandle(
            mapOf<String, Any?>("ticketId" to TICKET_ID, "pairingCode" to "123456", "expiresInMs" to 300_000L, "startedAtElapsed" to 0L),
        )
        val v = vm(saved)
        assertEquals(PairingUiState.Waiting("123456", 10), v.ui())
        assertEquals(0, api.createCalls)
        at(2000); assertEquals(1, api.pollCalls)
    }

    @Test
    fun aRestoredTicketPastItsExpiryShowsExpired() = runTest {
        seed()
        advanceTimeBy(400_000)
        val saved = SavedStateHandle(
            mapOf<String, Any?>("ticketId" to TICKET_ID, "pairingCode" to "123456", "expiresInMs" to 300_000L, "startedAtElapsed" to 0L),
        )
        assertEquals(PairingUiState.Expired, vm(saved).ui())
        assertEquals(0, api.pollCalls)
    }

    @Test
    fun noPinMeansNoRequest() = runTest {
        seed(fp = "")
        val v = requested()
        assertEquals(PairingUiState.Error(), v.ui())
        assertEquals(0, api.createCalls)
    }

    @Test
    fun versionGateBlocksBeforeAnyPairingCall() = runTest {
        seed(hostApi = 2)
        val newer = requested()
        assertEquals(Route.Blocked(HOST_ID, BlockReason.UpdateApp), newer.state.value.pendingNav)
        assertEquals(0, api.createCalls)

        owner.clear()
        seed(hostApi = 0)
        val older = requested()
        assertEquals(Route.Blocked(HOST_ID, BlockReason.UpdateDesktop), older.state.value.pendingNav)
        assertEquals(0, api.createCalls)
    }

    @Test
    fun aChangedCertificateDuringRequestGoesToIdentityChanged() = runTest {
        seed()
        api.createResults.addLast(ApiResult.PinMismatch)
        val v = requested()
        assertEquals(Route.Blocked(HOST_ID, BlockReason.IdentityChanged), v.state.value.pendingNav)
    }

    @Test
    fun deviceNameIsTrimmedAndValidated() = runTest {
        seed()
        val v = vm()
        v.onDeviceNameChange("   "); v.onRequest(); runCurrent()
        assertTrue(v.state.value.nameInvalid)
        v.onDeviceNameChange("evil\u202Ename"); v.onRequest(); runCurrent()
        assertTrue(v.state.value.nameInvalid)
        assertEquals(0, api.createCalls)
        v.onDeviceNameChange("  Pixel  "); v.onRequest(); runCurrent()
        assertEquals(listOf("Pixel"), api.createdNames)
        assertTrue(PairingViewModel.validDeviceName("a".repeat(64)))
        assertFalse(PairingViewModel.validDeviceName("a".repeat(65)))
    }

    private object AuthPollResult {
        val denied = ApiResult.Ok(AuthPoll("denied"))
    }
}
