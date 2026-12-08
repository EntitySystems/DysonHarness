package com.entitysystems.dyson.remote.background

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class KeepPolicyTest {
    private var now = 0L
    private var m = KeepModel()
    private val log = mutableListOf<KeepAction>()

    private fun send(e: KeepEvent): List<KeepAction> {
        val (next, actions) = decide(m, e, now)
        m = next
        log += actions
        return actions
    }

    private fun visibleConnected() {
        send(KeepEvent.Visible(true))
        send(KeepEvent.SourceConnected("h1", "Desk"))
    }

    @Test
    fun connectedAndVisibleStartsHeld() {
        send(KeepEvent.Visible(true))
        val a = send(KeepEvent.SourceConnected("h1", "Desk"))
        assertEquals(KeeperState.Held, m.state)
        assertTrue(a.containsAll(listOf(KeepAction.StartService, KeepAction.Hold(true), KeepAction.PersistLastHost("h1"), KeepAction.CancelAlarm)))
    }

    @Test
    fun invisibleConnectedFromOffDoesNotStartUntilVisible() {
        val a = send(KeepEvent.SourceConnected("h1", "Desk"))
        assertEquals(KeeperState.Off, m.state)
        assertFalse(a.contains(KeepAction.StartService))
        send(KeepEvent.Visible(true))
        assertEquals(KeeperState.Held, m.state)
        assertTrue(log.contains(KeepAction.StartService))
    }

    @Test
    fun keepConnectedOffNeverStarts() {
        send(KeepEvent.SettingsChanged(keepConnected = false, autoReconnect = true))
        visibleConnected()
        assertEquals(KeeperState.Off, m.state)
        assertFalse(log.contains(KeepAction.StartService))
    }

    @Test
    fun reconnectWithinGraceStaysHeldAndCancelsTheGrace() {
        visibleConnected()
        now = 1_000
        assertEquals(listOf(KeepAction.ScheduleGrace), send(KeepEvent.SourceDown))
        now = 60_000
        val a = send(KeepEvent.SourceConnected("h1", "Desk"))
        assertEquals(KeeperState.Held, m.state)
        assertTrue(a.contains(KeepAction.CancelGrace))
        now = 200_000
        send(KeepEvent.GraceExpired) // a stale timer must not end the hold
        assertEquals(KeeperState.Held, m.state)
    }

    @Test
    fun aSecondDownEventDoesNotRestartTheGrace() {
        visibleConnected()
        now = 1_000
        send(KeepEvent.SourceDown)
        now = 50_000
        assertTrue(send(KeepEvent.SourceDown).isEmpty())
        assertEquals(1_000L, m.lostSince)
    }

    @Test
    fun graceExpiryGoesWaitingStopsAndArmsTheAlarm() {
        visibleConnected()
        now = 1_000
        send(KeepEvent.SourceDown)
        now = 1_000 + GRACE_MS - 1
        assertTrue(send(KeepEvent.GraceExpired).isEmpty()) // too early
        now = 1_000 + GRACE_MS
        val a = send(KeepEvent.GraceExpired)
        assertEquals(KeeperState.Waiting, m.state)
        assertEquals(listOf(KeepAction.StopService, KeepAction.Hold(false), KeepAction.ArmAlarm), a)
    }

    @Test
    fun graceExpiryWithAutoReconnectOffDoesNotArm() {
        send(KeepEvent.SettingsChanged(keepConnected = true, autoReconnect = false))
        visibleConnected()
        send(KeepEvent.SourceDown)
        now = GRACE_MS
        val a = send(KeepEvent.GraceExpired)
        assertEquals(KeeperState.Waiting, m.state)
        assertFalse(a.contains(KeepAction.ArmAlarm))
    }

    @Test
    fun blockedNeverArmsAndRevokedClearsTheLastHost() {
        visibleConnected()
        val a = send(KeepEvent.SourceBlocked(revoked = true))
        assertEquals(KeeperState.Off, m.state)
        assertFalse(a.contains(KeepAction.ArmAlarm))
        assertTrue(a.containsAll(listOf(KeepAction.StopService, KeepAction.Hold(false), KeepAction.PersistLastHost(null), KeepAction.CancelAlarm)))
    }

    @Test
    fun versionMismatchStopsButKeepsTheLastHost() {
        visibleConnected()
        val a = send(KeepEvent.SourceBlocked(revoked = false))
        assertEquals(KeeperState.Off, m.state)
        assertTrue(a.contains(KeepAction.StopService))
        assertFalse(a.contains(KeepAction.PersistLastHost(null)))
        assertFalse(a.contains(KeepAction.ArmAlarm))
    }

    @Test
    fun blockedWhileWaitingStaysQuietAndCancelsTheAlarm() {
        visibleConnected()
        send(KeepEvent.SourceDown)
        now = GRACE_MS
        send(KeepEvent.GraceExpired)
        val a = send(KeepEvent.SourceBlocked(revoked = true))
        assertEquals(KeeperState.Off, m.state)
        assertTrue(a.contains(KeepAction.CancelAlarm))
        assertFalse(a.contains(KeepAction.ArmAlarm))
    }

    @Test
    fun userDisconnectReleasesStopsCancelsAndClearsTheLastHost() {
        visibleConnected()
        val a = send(KeepEvent.UserDisconnect)
        assertEquals(KeeperState.Off, m.state)
        assertTrue(a.containsAll(listOf(KeepAction.CancelGrace, KeepAction.StopService, KeepAction.Hold(false), KeepAction.CancelAlarm, KeepAction.PersistLastHost(null))))
        // still visible, but the source went Idle and the user said stop: a stale connected flag must not restart it
        assertFalse(m.connected)
        assertEquals(KeeperState.Off, m.state)
    }

    @Test
    fun userDisconnectFromOffStillClearsTheLastHostButStopsNothing() {
        val a = send(KeepEvent.UserDisconnect)
        assertEquals(listOf<KeepAction>(KeepAction.PersistLastHost(null)), a)
    }

    @Test
    fun waitingAndVisibleGoesOffAndCancelsTheAlarm() {
        send(KeepEvent.SourceConnected("h1", "Desk"))
        send(KeepEvent.Visible(true))
        send(KeepEvent.SourceDown)
        now = GRACE_MS
        send(KeepEvent.GraceExpired)
        send(KeepEvent.Visible(false))
        assertEquals(KeeperState.Waiting, m.state)
        val a = send(KeepEvent.Visible(true))
        assertEquals(KeeperState.Off, m.state)
        assertEquals(listOf<KeepAction>(KeepAction.CancelAlarm), a)
    }

    @Test
    fun keepConnectedTurnedOffEndsTheHold() {
        visibleConnected()
        val a = send(KeepEvent.SettingsChanged(keepConnected = false, autoReconnect = true))
        assertEquals(KeeperState.Off, m.state)
        assertTrue(a.containsAll(listOf(KeepAction.StopService, KeepAction.Hold(false), KeepAction.CancelAlarm)))
    }

    @Test
    fun keepConnectedTurnedOffWhileWaitingCancelsTheAlarm() {
        visibleConnected()
        send(KeepEvent.SourceDown)
        now = GRACE_MS
        send(KeepEvent.GraceExpired)
        val a = send(KeepEvent.SettingsChanged(keepConnected = false, autoReconnect = true))
        assertEquals(KeeperState.Off, m.state)
        assertTrue(a.contains(KeepAction.CancelAlarm))
    }

    private fun waiting() {
        visibleConnected()
        send(KeepEvent.SourceDown)
        now = GRACE_MS
        send(KeepEvent.GraceExpired)
        send(KeepEvent.Visible(false))
        log.clear()
    }

    @Test
    fun tickFromWaitingProbesAndStartsTheService() {
        waiting()
        val a = send(KeepEvent.AlarmTick("h1", "Desk"))
        assertEquals(KeeperState.Probing, m.state)
        assertEquals(listOf(KeepAction.StartService, KeepAction.Probe("h1")), a)
    }

    @Test
    fun tickFromOffAfterProcessDeathBehavesLikeWaiting() {
        val a = send(KeepEvent.AlarmTick("h1", "Desk"))
        assertEquals(KeeperState.Probing, m.state)
        assertTrue(a.contains(KeepAction.StartService))
        assertEquals("h1", m.hostId)
    }

    @Test
    fun tickWithoutALastHostOrWithAutoReconnectOffIsIgnored() {
        assertTrue(send(KeepEvent.AlarmTick(null, null)).isEmpty())
        send(KeepEvent.SettingsChanged(keepConnected = true, autoReconnect = false))
        assertTrue(send(KeepEvent.AlarmTick("h1", "Desk")).isEmpty())
        assertEquals(KeeperState.Off, m.state)
    }

    @Test
    fun tickWhileVisibleOrHeldIsIgnored() {
        send(KeepEvent.Visible(true))
        assertTrue(send(KeepEvent.AlarmTick("h1", "Desk")).isEmpty())
        send(KeepEvent.SourceConnected("h1", "Desk"))
        assertEquals(KeeperState.Held, m.state)
        send(KeepEvent.Visible(false))
        assertTrue(send(KeepEvent.AlarmTick("h1", "Desk")).isEmpty())
        assertEquals(KeeperState.Held, m.state)
    }

    @Test
    fun probeSuccessGoesHeldWithoutRestartingTheService() {
        waiting()
        send(KeepEvent.AlarmTick("h1", "Desk"))
        val a = send(KeepEvent.SourceConnected("h1", "Desk"))
        assertEquals(KeeperState.Held, m.state)
        assertFalse(a.contains(KeepAction.StartService))
        assertTrue(a.containsAll(listOf(KeepAction.Hold(true), KeepAction.PersistLastHost("h1"), KeepAction.CancelAlarm)))
        assertEquals(0, m.failures)
    }

    @Test
    fun probeFailureGoesWaitingStopsAndRearmsWithOneMoreFailure() {
        waiting()
        send(KeepEvent.AlarmTick("h1", "Desk"))
        val a = send(KeepEvent.ProbeFailed)
        assertEquals(KeeperState.Waiting, m.state)
        assertEquals(1, m.failures)
        assertEquals(listOf(KeepAction.StopService, KeepAction.Hold(false), KeepAction.ArmAlarm), a)
    }

    @Test
    fun aStaleProbeFailureAfterTheAppTookOverIsIgnored() {
        waiting()
        send(KeepEvent.AlarmTick("h1", "Desk"))
        send(KeepEvent.Visible(true))
        assertEquals(KeeperState.Off, m.state)
        assertTrue(send(KeepEvent.ProbeFailed).isEmpty())
    }

    @Test
    fun visibleDuringProbingGoesOffCancelsTheProbeAndResetsFailures() {
        waiting()
        send(KeepEvent.AlarmTick("h1", "Desk"))
        send(KeepEvent.ProbeFailed)
        send(KeepEvent.AlarmTick("h1", "Desk"))
        val a = send(KeepEvent.Visible(true))
        assertEquals(KeeperState.Off, m.state)
        assertEquals(0, m.failures)
        assertTrue(a.containsAll(listOf(KeepAction.CancelProbe, KeepAction.StopService, KeepAction.Hold(false), KeepAction.CancelAlarm)))
    }

    @Test
    fun userDisconnectWhileProbingCancelsTheProbe() {
        waiting()
        send(KeepEvent.AlarmTick("h1", "Desk"))
        val a = send(KeepEvent.UserDisconnect)
        assertEquals(KeeperState.Off, m.state)
        assertTrue(a.contains(KeepAction.CancelProbe))
    }

    @Test
    fun anEndedInexactOrSkippedTickRearmsAndCountsOnlyMisses() {
        waiting()
        assertEquals(listOf<KeepAction>(KeepAction.ArmAlarm), send(KeepEvent.TickEnded(failed = true)))
        assertEquals(1, m.failures)
        send(KeepEvent.TickEnded(failed = false))
        assertEquals(1, m.failures)
        assertEquals(KeeperState.Waiting, m.state)
    }

    @Test
    fun anIntervalChangeWhileWaitingRearmsAndAutoReconnectOffCancels() {
        waiting()
        assertEquals(listOf<KeepAction>(KeepAction.ArmAlarm), send(KeepEvent.SettingsChanged(true, true, intervalMin = 30)))
        assertEquals(30, m.intervalMin)
        assertEquals(listOf<KeepAction>(KeepAction.CancelAlarm), send(KeepEvent.SettingsChanged(true, false, intervalMin = 30)))
    }

    @Test
    fun invisibleWhileHeldStaysHeld() {
        visibleConnected()
        val a = send(KeepEvent.Visible(false))
        assertEquals(KeeperState.Held, m.state)
        assertTrue(a.isEmpty())
    }
}
