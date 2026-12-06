package com.entitysystems.dyson.remote.background

import android.content.Context
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.events.AppEventBus
import com.entitysystems.dyson.remote.events.ConnectionEvent
import com.entitysystems.dyson.remote.events.Topics
import com.entitysystems.dyson.remote.hub.ConnState
import com.entitysystems.dyson.remote.hub.HubEvent
import com.entitysystems.dyson.remote.storage.AppSettings
import java.util.concurrent.ConcurrentHashMap
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.emptyFlow
import kotlinx.coroutines.flow.filter
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.merge
import kotlinx.coroutines.launch

/** What the app knows about a session it opened: its work directory (tap target) and title (notification text). */
data class SessionRef(val workDirId: String, val title: String)

/** Process-wide registry filled by the conversation route; the hub pushes carry only a session id. */
class SessionRefs {
    private val map = ConcurrentHashMap<String, SessionRef>()
    operator fun get(sessionId: String): SessionRef? = map[sessionId]
    operator fun set(sessionId: String, ref: SessionRef) { map[sessionId] = ref }
}

/**
 * Posts attention notifications (plan 443 B4). A pure bus subscriber: it follows [Topics.App] (visibility), the active host from
 * [Topics.Connection] and that host's [Topics.hub] topic, feeds each push through [AttentionRules.decide] and posts the specs.
 * It never references the hub manager. Connection events re-publish on every state change, so only the host id is used
 * (distinctUntilChanged), plus Connected as the "rebaseline" signal. Handlers do not block. Call [start] before any connection.
 */
@OptIn(ExperimentalCoroutinesApi::class)
class AttentionNotifier(
    private val context: Context,
    private val bus: AppEventBus,
    private val scope: CoroutineScope,
    private val settings: Flow<AppSettings>,
    private val sessions: SessionRefs,
    initialVisible: Boolean = false,
) {
    @Volatile private var visible = initialVisible
    @Volatile private var current = AppSettings()
    private var memory = AttentionMemory() // touched only by the single hub collector below

    private sealed interface In {
        data object Rebaseline : In
        data class Push(val e: HubEvent) : In
    }

    fun start() {
        scope.launch(start = CoroutineStart.UNDISPATCHED) { bus.subscribe(Topics.App).collect { visible = it.visible } }
        scope.launch(start = CoroutineStart.UNDISPATCHED) { settings.collect { current = it } }
        scope.launch(start = CoroutineStart.UNDISPATCHED) {
            bus.on<ConnectionEvent.HubConnection>(Topics.Connection)
                .map { it.hostId }
                .distinctUntilChanged()
                .flatMapLatest { id ->
                    if (id == null) emptyFlow() else merge(
                        flowOf(In.Rebaseline),
                        bus.on<ConnectionEvent.HubConnection>(Topics.Connection)
                            .filter { it.hostId == id && it.state is ConnState.Connected }.map { In.Rebaseline },
                        bus.subscribe(Topics.hub(id)).map { In.Push(it) },
                    ).map { id to it }
                }
                .collect { (id, input) -> handle(id, input) }
        }
    }

    private fun handle(hostId: String, input: In) {
        when (input) {
            In.Rebaseline -> memory = memory.rebaseline()
            is In.Push -> {
                val r = AttentionRules.decide(input.e, memory, visible, current)
                memory = r.memory
                r.specs.forEach { post(hostId, it) }
            }
        }
    }

    private fun post(hostId: String, spec: NotificationSpec) {
        val ref = spec.sessionId?.let { sessions[it] }
        val title = ref?.title?.takeIf { it.isNotBlank() } ?: context.getString(R.string.app_name)
        val text = when (spec.kind) {
            AttentionKind.Question -> context.getString(R.string.notif_question, title)
            AttentionKind.RunDone -> context.getString(R.string.notif_run_done, title)
            AttentionKind.AgentBlocked -> context.getString(R.string.notif_agent_blocked, spec.arg)
            AttentionKind.AgentFailed -> context.getString(R.string.notif_agent_failed, spec.arg)
            AttentionKind.AgentDone -> context.getString(R.string.notif_agent_done, spec.arg)
            AttentionKind.PlanBuilt -> context.getString(R.string.notif_plan_built, spec.arg)
        }
        // The tap target: the work directory the session was opened from (null: the app lands on S4).
        Notifications.attention(context, hostId, spec.copy(workDirId = spec.workDirId ?: ref?.workDirId), text)
    }
}
