package com.entitysystems.dyson.remote.background

import kotlin.random.Random
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ReconnectSchedulerPolicyTest {
    private val minute = 60_000L

    @Test
    fun intervalIsClampedToTheAllowedChoices() {
        assertEquals(5, ReconnectPolicy.effectiveMin(1, 0))
        assertEquals(15, ReconnectPolicy.effectiveMin(14, 0))
        assertEquals(60, ReconnectPolicy.effectiveMin(500, 0))
    }

    @Test
    fun backoffDoublesAfterSixFailuresAndIsCappedAtSixtyMinutes() {
        assertEquals(5, ReconnectPolicy.effectiveMin(5, 5))
        assertEquals(10, ReconnectPolicy.effectiveMin(5, 6))
        assertEquals(20, ReconnectPolicy.effectiveMin(5, 12))
        assertEquals(40, ReconnectPolicy.effectiveMin(5, 18))
        assertEquals(60, ReconnectPolicy.effectiveMin(5, 24))
        assertEquals(60, ReconnectPolicy.effectiveMin(5, 10_000))
        assertEquals(60, ReconnectPolicy.effectiveMin(30, 6))
    }

    @Test
    fun aSuccessResetsTheBackoff() {
        assertEquals(10, ReconnectPolicy.effectiveMin(5, 6))
        assertEquals(5, ReconnectPolicy.effectiveMin(5, 0))
    }

    @Test
    fun jitterStaysWithinTenPercentAndHitsBothEnds() {
        val base = 10 * minute
        val rnd = Random(42)
        repeat(1_000) {
            val d = ReconnectPolicy.nextDelayMs(10, 0, rnd)
            assertTrue("delay $d", d in (base * 9 / 10)..(base * 11 / 10))
        }
        // deterministic ends: nextDouble() = 0 gives -10%, close to 1 gives about +10%
        assertEquals(base * 9 / 10, ReconnectPolicy.nextDelayMs(10, 0, FixedRandom(0.0)))
        assertTrue(ReconnectPolicy.nextDelayMs(10, 0, FixedRandom(0.999999)) > base * 109 / 100)
        assertEquals(base, ReconnectPolicy.nextDelayMs(10, 0, FixedRandom(0.5)))
    }

    @Test
    fun jitterAppliesToTheBackedOffInterval() {
        assertEquals(10 * minute, ReconnectPolicy.nextDelayMs(5, 6, FixedRandom(0.5)))
    }

    @Test
    fun skipRulesInPriorityOrder() {
        assertNull(ReconnectPolicy.skipReason(online = true, wifiOrEthernet = true, powerSave = false))
        assertEquals(SkipReason.Offline, ReconnectPolicy.skipReason(online = false, wifiOrEthernet = false, powerSave = true))
        assertEquals(SkipReason.NotLan, ReconnectPolicy.skipReason(online = true, wifiOrEthernet = false, powerSave = true))
        assertEquals(SkipReason.PowerSave, ReconnectPolicy.skipReason(online = true, wifiOrEthernet = true, powerSave = true))
    }

    /** nextDouble() returns a fixed value; nothing else is used. */
    private class FixedRandom(private val v: Double) : Random() {
        override fun nextBits(bitCount: Int): Int = 0
        override fun nextDouble(): Double = v
    }
}
