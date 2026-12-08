package com.entitysystems.dyson.remote.background

import kotlinx.coroutines.CompletableDeferred

/** A connection that stays down this long while held ends the hold (plan 443, Q8; not user-configurable). */
const val GRACE_MS = 120_000L

/**
 * Off = nothing held. Held = the foreground service holds the hub. Waiting = gave up, waits for the alarm.
 * Probing = an exact alarm tick is trying to reconnect (the service shows "Looking for ...").
 */
enum class KeeperState { Off, Held, Waiting, Probing }

/** Everything the policy needs to know besides the event; [lostSince] is the clock reading when a held connection went down. */
data class KeepModel(
    val state: KeeperState = KeeperState.Off,
    val visible: Boolean = false,
    val connected: Boolean = false,
    val hostId: String? = null,
    val label: String? = null,
    val keepConnected: Boolean = true,
    val autoReconnect: Boolean = true,
    val intervalMin: Int = 5,
    /** Consecutive failed probes/scans since the last success or the app becoming visible (in memory; plan 443 backoff). */
    val failures: Int = 0,
    val lostSince: Long? = null,
)

sealed interface KeepEvent {
    data class SourceConnected(val hostId: String?, val label: String) : KeepEvent

    /** Connecting, reconnecting, idle or lost: not connected and not blocked. */
    data object SourceDown : KeepEvent

    /** [revoked] = Unauthorized or IdentityChanged (forget the host); false = version mismatch (keep it). */
    data class SourceBlocked(val revoked: Boolean) : KeepEvent
    data object GraceExpired : KeepEvent
    data object UserDisconnect : KeepEvent
    data class Visible(val visible: Boolean) : KeepEvent
    data class SettingsChanged(val keepConnected: Boolean, val autoReconnect: Boolean, val intervalMin: Int = 5) : KeepEvent

    /**
     * An exact alarm fired. [hostId] is lastActiveHostId from the settings (null: nothing to probe); a keeper that was Off after a
     * process restart treats it like Waiting. [ready] is completed by the keeper once the actions ran (ponytail: the policy ignores it).
     */
    data class AlarmTick(val hostId: String?, val label: String?, val ready: CompletableDeferred<Unit>? = null) : KeepEvent

    /** The probe of an exact tick ended without a connection. */
    data object ProbeFailed : KeepEvent

    /** An inexact tick (scan only) or a skipped tick ended; [failed] = the host was not seen. Re-arms the alarm. */
    data class TickEnded(val failed: Boolean, val ready: CompletableDeferred<Unit>? = null) : KeepEvent
}

sealed interface KeepAction {
    data object StartService : KeepAction
    data object StopService : KeepAction
    data class Hold(val on: Boolean) : KeepAction
    data class PersistLastHost(val hostId: String?) : KeepAction
    data object ArmAlarm : KeepAction
    data object CancelAlarm : KeepAction
    data object ScheduleGrace : KeepAction
    data object CancelGrace : KeepAction

    /** Run ConnectionSource.tryConnect(hostId) (<= 30 s); the keeper sends ProbeFailed when it returns false. */
    data class Probe(val hostId: String) : KeepAction
    data object CancelProbe : KeepAction
}

/** The pure transition function of the keeper (plan 443 section 5 table); [now] is any monotonic clock in ms. */
fun decide(m: KeepModel, e: KeepEvent, now: Long): Pair<KeepModel, List<KeepAction>> {
    val out = mutableListOf<KeepAction>()
    var s = m
    // Stops the hold, the service, the grace timer, the probe and the alarm; nothing to undo from Off.
    fun shutdown() {
        if (m.state == KeeperState.Probing) out += KeepAction.CancelProbe
        if (m.state != KeeperState.Off) out += listOf(KeepAction.CancelGrace, KeepAction.StopService, KeepAction.Hold(false), KeepAction.CancelAlarm)
    }
    // Waiting, or Off with a last host after a process restart: the alarm is the only thing that wakes it.
    val idle = m.state == KeeperState.Waiting || m.state == KeeperState.Off
    when (e) {
        is KeepEvent.SourceConnected -> {
            if (m.state == KeeperState.Held && m.lostSince != null) out += KeepAction.CancelGrace
            if (m.state == KeeperState.Held && e.hostId != m.hostId) out += KeepAction.PersistLastHost(e.hostId)
            s = m.copy(connected = true, hostId = e.hostId, label = e.label, lostSince = null, failures = 0)
            if (m.state == KeeperState.Probing) {
                // The service is already running (it was started for the probe).
                s = s.copy(state = KeeperState.Held)
                out += listOf(KeepAction.Hold(true), KeepAction.PersistLastHost(e.hostId), KeepAction.CancelAlarm)
            }
        }
        KeepEvent.SourceDown -> {
            s = m.copy(connected = false)
            if (m.state == KeeperState.Held && m.lostSince == null) {
                s = s.copy(lostSince = now)
                out += KeepAction.ScheduleGrace
            }
        }
        KeepEvent.GraceExpired -> {
            // A stale expiry (the connection came back, or went down again later) is ignored.
            if (m.state == KeeperState.Held && m.lostSince != null && now - m.lostSince >= GRACE_MS) {
                s = m.copy(state = KeeperState.Waiting, connected = false, lostSince = null)
                out += listOf(KeepAction.StopService, KeepAction.Hold(false))
                if (m.autoReconnect) out += KeepAction.ArmAlarm
            }
        }
        is KeepEvent.SourceBlocked -> {
            shutdown()
            if (e.revoked) out += KeepAction.PersistLastHost(null)
            s = m.copy(state = KeeperState.Off, connected = false, hostId = null, label = null, lostSince = null)
        }
        KeepEvent.UserDisconnect -> {
            shutdown()
            out += KeepAction.PersistLastHost(null)
            s = m.copy(state = KeeperState.Off, connected = false, hostId = null, label = null, lostSince = null)
        }
        is KeepEvent.Visible -> {
            s = m.copy(visible = e.visible)
            if (e.visible) {
                s = s.copy(failures = 0)
                if (m.state == KeeperState.Waiting) {
                    s = s.copy(state = KeeperState.Off)
                    out += KeepAction.CancelAlarm
                } else if (m.state == KeeperState.Probing) {
                    // The visible app takes over (S4 reconnects itself); the probe result is ignored.
                    s = s.copy(state = KeeperState.Off)
                    out += listOf(KeepAction.CancelProbe, KeepAction.StopService, KeepAction.Hold(false), KeepAction.CancelAlarm)
                }
            }
        }
        is KeepEvent.SettingsChanged -> {
            s = m.copy(keepConnected = e.keepConnected, autoReconnect = e.autoReconnect, intervalMin = e.intervalMin)
            if (!e.keepConnected && m.state != KeeperState.Off) {
                shutdown()
                s = s.copy(state = KeeperState.Off, lostSince = null)
            } else if (m.state == KeeperState.Waiting && (e.autoReconnect != m.autoReconnect || e.intervalMin != m.intervalMin)) {
                // A new interval re-arms with it; turning auto reconnect off cancels.
                if (e.autoReconnect) out += KeepAction.ArmAlarm else if (m.autoReconnect) out += KeepAction.CancelAlarm
            }
        }
        is KeepEvent.AlarmTick -> if (idle && !m.visible && m.keepConnected && m.autoReconnect && e.hostId != null) {
            s = m.copy(state = KeeperState.Probing, connected = false, hostId = e.hostId, label = e.label ?: m.label, lostSince = null)
            out += listOf(KeepAction.StartService, KeepAction.Probe(e.hostId))
        }
        KeepEvent.ProbeFailed -> if (m.state == KeeperState.Probing) {
            s = m.copy(state = KeeperState.Waiting, connected = false, failures = m.failures + 1)
            out += listOf(KeepAction.StopService, KeepAction.Hold(false))
            if (m.autoReconnect) out += KeepAction.ArmAlarm
        }
        is KeepEvent.TickEnded -> if (idle && !m.visible && m.keepConnected && m.autoReconnect) {
            s = m.copy(failures = if (e.failed) m.failures + 1 else m.failures)
            out += KeepAction.ArmAlarm
        }
    }
    // Off -> Held only while connected, visible (the FGS start exemption) and Stay connected is on.
    if (s.state == KeeperState.Off && s.connected && s.visible && s.keepConnected) {
        s = s.copy(state = KeeperState.Held, lostSince = null)
        out += listOf(KeepAction.StartService, KeepAction.Hold(true), KeepAction.PersistLastHost(s.hostId), KeepAction.CancelAlarm)
    }
    return s to out
}
