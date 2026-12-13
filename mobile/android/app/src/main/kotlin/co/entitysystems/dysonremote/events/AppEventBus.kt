package co.entitysystems.dysonremote.events

import androidx.annotation.VisibleForTesting
import co.entitysystems.dysonremote.hub.HubEvent
import kotlinx.coroutines.channels.BufferOverflow
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.emitAll
import kotlinx.coroutines.flow.filterIsInstance
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.flow.map

/** A typed topic. The name routes; T is the one payload type the topic carries. Only [Topics] creates them. */
class Topic<T : Any> internal constructor(val name: String, val buffer: Int) {
    override fun equals(other: Any?) = other is Topic<*> && other.name == name
    override fun hashCode() = name.hashCode()
    override fun toString() = name
}

/** Every topic name in the app. Lower-case, '/'-separated, ids as path segments. No topic string literals elsewhere. */
object Topics {
    /** Every push of that host's connection. */
    fun hub(hostId: String) = Topic<HubEvent>("hub/$hostId", 256)

    /** TurnUpserted and SessionStatus of that session. */
    fun session(sessionId: String) = Topic<HubEvent>("session/$sessionId", 256)

    /** MetaAgentsChanged snapshots of that Meta root (delivered while its session is subscribed). */
    fun metaAgents(sessionId: String) = Topic<MetaAgentsEvent>("meta/$sessionId/agents", 16)

    /** PlansChanged snapshots of that work directory (delivered while a Meta root of it is subscribed). */
    fun plans(workDirectoryId: String) = Topic<PlansEvent>("plans/$workDirectoryId", 16)

    /** MetaHudChanged of that Meta root (C45; delivered while its session is subscribed). */
    fun metaHud(sessionId: String) = Topic<HubEvent.MetaHudChanged>("meta/$sessionId/hud", 16)

    /** C46 DesktopActive of that host: true while a Dyson window on the PC is focused (sent on connect and on each change). */
    fun desktopActive(hostId: String) = Topic<Boolean>("hub/$hostId/desktop-active", 8)

    val Connection = Topic<ConnectionEvent>("connection", 64)
    val App = Topic<AppVisibility>("app", 8)
    val Keeper = Topic<KeeperChanged>("keeper", 8)
    val Notifications = Topic<NotificationEvent>("notifications", 8)
}

/**
 * The app-wide event bus: one [MutableSharedFlow] per live topic (replay 0, drop-oldest). The bus says what just
 * happened; a StateFlow says what is true now, so read the StateFlow when you start. Plain class, never an object:
 * [co.entitysystems.dysonremote.AppContainer] owns the app's, each test makes its own.
 */
class AppEventBus {
    private class Entry(val flow: MutableSharedFlow<Any>) { var refs = 0 }

    // ponytail: one lock for all topics; create, count and remove must be atomic together. Contention is nil at our event rates.
    private val topics = HashMap<String, Entry>()

    /** Never suspends, never fails; safe from SignalR, binder and main threads. No collector on the topic: dropped, nothing allocated. */
    fun <T : Any> publish(topic: Topic<T>, event: T) {
        val e = synchronized(topics) { topics[topic.name] } ?: return
        e.flow.tryEmit(event)
    }

    /** Cold. The topic's flow is created when the first collector starts and removed when the last one ends. */
    @Suppress("UNCHECKED_CAST") // Topic<T> is the only way in, so name -> T holds by construction
    fun <T : Any> subscribe(topic: Topic<T>): Flow<T> = raw(topic).map { it as T }

    /** Narrow a topic to one event subtype: `bus.on<HubEvent.TurnUpserted>(Topics.session(id))`. */
    inline fun <reified R : Any> on(topic: Topic<in R>): Flow<R> = raw(topic).filterIsInstance<R>()

    @PublishedApi
    internal fun raw(topic: Topic<*>): Flow<Any> = flow {
        val e = synchronized(topics) {
            topics.getOrPut(topic.name) {
                Entry(MutableSharedFlow(replay = 0, extraBufferCapacity = topic.buffer, onBufferOverflow = BufferOverflow.DROP_OLDEST))
            }.also { it.refs++ }
        }
        try {
            emitAll(e.flow)
        } finally {
            synchronized(topics) { if (--e.refs == 0 && topics[topic.name] === e) topics.remove(topic.name) }
        }
    }

    /** True while some collector listens on [topic]; a publisher that must not lose its event (a cold-start tap) waits for it. */
    fun hasSubscribers(topic: Topic<*>): Boolean = synchronized(topics) { (topics[topic.name]?.refs ?: 0) > 0 }

    /** Live collectors of [topic] (0 once its flow is removed). */
    @VisibleForTesting
    internal fun subscriberCount(topic: Topic<*>): Int = synchronized(topics) { topics[topic.name]?.refs ?: 0 }
}
