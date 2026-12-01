package com.entitysystems.dyson.remote.hub

import kotlin.random.Random

/** Reconnect schedule (plan 398, Networking): 0, 2, 5, 10, 20, 30 s, then 30 s with +-20% jitter. Pure. */
object Backoff {
    /** Number of fixed steps; attempt >= STEPS - 1 is the 30 s step. */
    const val STEPS = 6
    private val stepsMs = longArrayOf(0, 2_000, 5_000, 10_000, 20_000)
    private const val CAP_MS = 30_000L

    fun delayFor(attempt: Int, random: Random = Random.Default): Long {
        if (attempt < stepsMs.size) return stepsMs[attempt.coerceAtLeast(0)]
        return (CAP_MS * (0.8 + 0.4 * random.nextDouble())).toLong()
    }
}
