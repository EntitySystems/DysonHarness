package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.nav.BlockReason
import kotlin.random.Random
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class BackoffTest {
    @Test
    fun fixedStepsThenJitteredThirtySeconds() {
        assertEquals(listOf(0L, 2_000L, 5_000L, 10_000L, 20_000L), (0..4).map { Backoff.delayFor(it, Random(1)) })
        val r = Random(42)
        repeat(200) {
            val d = Backoff.delayFor(5 + it, r)
            assertTrue("$d", d in 24_000L..36_000L)
        }
    }

    @Test
    fun jitterActuallyVaries() {
        val r = Random(7)
        assertTrue((0..20).map { Backoff.delayFor(9, r) }.toSet().size > 5)
    }

    @Test
    fun blockingStatesMapToS8AndOthersDoNot() {
        assertEquals(BlockReason.Revoked, ConnState.Unauthorized.blockReason())
        assertEquals(BlockReason.IdentityChanged, ConnState.IdentityChanged.blockReason())
        assertEquals(BlockReason.UpdateApp, ConnState.VersionMismatch(2).blockReason(apiMajor = 1))
        assertEquals(BlockReason.UpdateDesktop, ConnState.VersionMismatch(0).blockReason(apiMajor = 1))
        listOf(ConnState.Idle, ConnState.Connecting, ConnState.Connected, ConnState.Offline, ConnState.Unreachable(3), ConnState.RateLimited(60))
            .forEach { assertNull(it.toString(), it.blockReason()) }
    }
}
