package com.entitysystems.dyson.remote.background

import android.content.Context
import android.content.Intent
import android.util.Log
import androidx.core.content.ContextCompat
import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.KeeperChanged
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.storage.AppSettings
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/** Starts and stops the connection foreground service. [start] is false when Android refuses (no exemption). */
interface ServiceStarter {
    fun start(): Boolean
    fun stop()
}

/** The alarm that wakes a Waiting keeper (plan 443 B3). [arm] schedules the next tick [intervalMin] minutes (backed off by [failures]) from now. */
interface ReconnectScheduler {
    fun arm(intervalMin: Int, failures: Int)
    fun cancel()
}

object NoReconnectScheduler : ReconnectScheduler {
    override fun arm(intervalMin: Int, failures: Int) = Unit
    override fun cancel() = Unit
}

class AndroidServiceStarter(private val context: Context) : ServiceStarter {
    // ForegroundServiceStartNotAllowedException (API 31+) is an IllegalStateException.
    override fun start(): Boolean = try {
        ContextCompat.startForegroundService(context, Intent(context, ConnectionService::class.java))
        true
    } catch (e: IllegalStateException) {
        Log.w("ConnectionKeeper", "foreground service start refused", e)
        false
    } catch (e: SecurityException) {
        Log.w("ConnectionKeeper", "foreground service start refused", e)
        false
    }

    override fun stop() {
        context.stopService(Intent(context, ConnectionService::class.java))
    }
}

/**
 * Decides whether the connection foreground service holds the hub (plan 443 section 5). Pure bus subscriber: it reads
 * [Topics.Connection] (SourceChanged, UserDisconnect), [Topics.App] and the settings, feeds them through [decide] one at a
 * time on a single consumer coroutine (handlers never block publishers) and runs the resulting actions.
 * Publishes [KeeperChanged] on [Topics.Keeper]. Call [start] before any connection exists (it subscribes first).
 * [onAlarmTick] is the one entry from the reconnect alarm (B3); at most one tick runs at a time.
 */
class ConnectionKeeper(
    private val bus: AppEventBus,
    private val scope: CoroutineScope,
    private val settings: Flow<AppSettings>,
    /** [com.entitysystems.dyson.remote.hub.HubConnectionManager.setHeld]. */
    private val hold: (Boolean) -> Unit,
    private val persistLastHost: suspend (String?) -> Unit,
    private val serviceStarter: ServiceStarter,
    private val scheduler: ReconnectScheduler = NoReconnectScheduler,
    private val clock: () -> Long = { System.nanoTime() / 1_000_000 },
    initialVisible: Boolean = false,
    /** What a tick connects with and scans with. */
    private val source: ConnectionSource = CloudConnectionSource(),
    private val tickEnv: TickEnvironment = NoTickEnvironment,
    /** Display name of a paired host (for "Looking for ..." and "... is available"). */
    private val hostLabel: suspend (String) -> String? = { null },
) {
    private val _model = MutableStateFlow(KeepModel(visible = initialVisible))
    val model: StateFlow<KeepModel> = _model
    private val _state = MutableStateFlow(KeeperState.Off)
    val state: StateFlow<KeeperState> = _state

    /** The host the keeper last saw connected (null when none); the notification's Disconnect names it. */
    val hostId: String? get() = _model.value.hostId

    private val events = Channel<KeepEvent>(Channel.UNLIMITED)
    private var graceJob: Job? = null
    @Volatile private var probeJob: Job? = null
    private val tickMutex = Mutex()

    fun start() {
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            bus.subscribe(Topics.Connection).collect { e ->
                when (e) {
                    is ConnectionEvent.SourceChanged -> events.trySend(
                        when (val s = e.state) {
                            is SourceState.Connected -> KeepEvent.SourceConnected(s.hostId, s.label)
                            is SourceState.Blocked -> KeepEvent.SourceBlocked(s.revoked)
                            SourceState.Idle, SourceState.Connecting, SourceState.Lost -> KeepEvent.SourceDown
                        },
                    )
                    is ConnectionEvent.UserDisconnect -> events.trySend(KeepEvent.UserDisconnect)
                    is ConnectionEvent.HubConnection -> Unit // the source maps it; the keeper reads SourceChanged only
                }
            }
        }
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            bus.subscribe(Topics.App).collect { events.trySend(KeepEvent.Visible(it.visible)) }
        }
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            settings.map { Triple(it.keepConnected, it.autoReconnect, it.intervalMin) }.distinctUntilChanged()
                .collect { (keep, auto, interval) -> events.trySend(KeepEvent.SettingsChanged(keep, auto, interval)) }
        }
        scope.launch {
            for (e in events) {
                // One failing action (a DataStore write) must not end the only consumer.
                try { handle(e) } catch (c: CancellationException) { throw c } catch (t: Exception) { Log.w("ConnectionKeeper", "keeper event $e failed", t) }
            }
        }
    }

    /**
     * The reconnect alarm fired ([exact] = it was an exact alarm, which may start the service). The result completes when the
     * tick no longer needs the receiver's process guarantee: the service runs (exact) or the scan ended and the alarm is re-armed
     * (inexact). Works from a cold process: Off with a last host in the settings is treated like Waiting.
     */
    fun onAlarmTick(exact: Boolean): Deferred<Unit> {
        val done = CompletableDeferred<Unit>()
        scope.launch {
            try {
                // ponytail: one tick at a time; a second alarm queues behind the first instead of being dropped.
                tickMutex.withLock { runTick(exact, done) }
            } finally {
                done.complete(Unit)
            }
        }
        return done
    }

    private suspend fun runTick(exact: Boolean, done: CompletableDeferred<Unit>) {
        val s = settings.first()
        val host = s.lastActiveHostId
        val m = _model.value
        if (!s.keepConnected || !s.autoReconnect || host == null) return
        if (m.visible || m.state == KeeperState.Held || m.state == KeeperState.Probing) return
        // A cold process has not processed the settings yet: bring the model up to date first (the channel is FIFO).
        events.trySend(KeepEvent.SettingsChanged(s.keepConnected, s.autoReconnect, s.intervalMin))
        if (tickEnv.skipReason() != null) {
            val ended = CompletableDeferred<Unit>()
            events.trySend(KeepEvent.TickEnded(failed = false, ready = ended))
            ended.await()
            return
        }
        val label = hostLabel(host)
        if (exact) {
            val ready = CompletableDeferred<Unit>()
            events.trySend(KeepEvent.AlarmTick(host, label, ready))
            ready.await()
            done.complete(Unit) // the service (if allowed) now keeps the process alive
            probeJob?.join() // keep the mutex until the probe ended
        } else {
            val found = source.isNearby(host, SCAN_MS)
            if (found && !_model.value.visible) tickEnv.notifyAvailable(label.orEmpty())
            val ended = CompletableDeferred<Unit>()
            events.trySend(KeepEvent.TickEnded(failed = !found, ready = ended))
            ended.await()
        }
    }

    private suspend fun handle(e: KeepEvent) {
        val (next, actions) = decide(_model.value, e, clock())
        // Publish the new state before the actions: the service reads it as soon as it starts.
        commit(next)
        try {
            for (a in actions) {
                when (a) {
                    KeepAction.StartService -> if (!serviceStarter.start()) {
                        // Not allowed to start now (no exemption): a probe goes back to Waiting and re-arms; otherwise stay Off.
                        if (next.state == KeeperState.Probing) {
                            val failed = next.copy(state = KeeperState.Waiting, failures = next.failures + 1)
                            commit(failed)
                            scheduler.arm(failed.intervalMin, failed.failures)
                        } else {
                            commit(next.copy(state = KeeperState.Off))
                        }
                        break
                    }
                    KeepAction.StopService -> serviceStarter.stop()
                    is KeepAction.Hold -> hold(a.on)
                    is KeepAction.PersistLastHost -> persistLastHost(a.hostId)
                    KeepAction.ArmAlarm -> scheduler.arm(next.intervalMin, next.failures)
                    KeepAction.CancelAlarm -> scheduler.cancel()
                    KeepAction.ScheduleGrace -> {
                        graceJob?.cancel()
                        graceJob = scope.launch { delay(GRACE_MS); events.trySend(KeepEvent.GraceExpired) }
                    }
                    KeepAction.CancelGrace -> { graceJob?.cancel(); graceJob = null }
                    is KeepAction.Probe -> {
                        probeJob?.cancel()
                        probeJob = scope.launch {
                            val ok = try { source.tryConnect(a.hostId) } catch (c: CancellationException) { throw c } catch (t: Exception) { Log.w("ConnectionKeeper", "probe failed", t); false }
                            if (!ok) events.trySend(KeepEvent.ProbeFailed)
                        }
                    }
                    KeepAction.CancelProbe -> { probeJob?.cancel(); probeJob = null }
                }
            }
        } finally {
            when (e) {
                is KeepEvent.AlarmTick -> e.ready?.complete(Unit)
                is KeepEvent.TickEnded -> e.ready?.complete(Unit)
                else -> Unit
            }
        }
    }

    private fun commit(model: KeepModel) {
        val before = _model.value
        _model.value = model
        if (model.state != before.state || model.label != before.label) {
            _state.value = model.state
            bus.publish(Topics.Keeper, KeeperChanged(model.state, model.label))
        }
    }

    private companion object {
        const val SCAN_MS = 9_000L
    }
}
