package co.entitysystems.dysonremote.background

import co.entitysystems.dysonremote.hub.HubEvent
import co.entitysystems.dysonremote.storage.AppSettings

enum class AttentionKind { Question, RunDone, AgentBlocked, AgentFailed, AgentDone, PlanBuilt }

/**
 * One attention notification to post. [key] is the stable identity (replaces the same notification); [sessionId] / [workDirId]
 * are what a tap opens (either may be null); [arg] fills the `{1}` of the string: the agent number or plan title, or null when
 * the notifier fills in the session title.
 */
data class NotificationSpec(val kind: AttentionKind, val key: String, val sessionId: String?, val workDirId: String?, val arg: String? = null)

/**
 * What the rules remember between events. [agents] / [plans] hold the last snapshot per Meta root / work directory; a missing key
 * means "no baseline yet", so the first snapshot after each connect only records and never notifies.
 */
data class AttentionMemory(
    val seenQuestions: Set<String> = emptySet(),
    val busy: Map<String, Boolean> = emptyMap(),
    val agents: Map<String, Map<String, String>> = emptyMap(),
    val plans: Map<String, Map<Long, String>> = emptyMap(),
) {
    /** A (re)connect: the next snapshots are baselines again. Question dedup and busy flags survive. */
    fun rebaseline() = copy(agents = emptyMap(), plans = emptyMap())
}

data class AttentionResult(val specs: List<NotificationSpec>, val memory: AttentionMemory)

object AttentionRules {
    // ponytail: the dedup set is trimmed to the newest entries; a question older than that could notify again (needs 200 newer ones first).
    private const val MAX_SEEN = 200

    /**
     * Pure: the notifications [event] causes and the new memory. The memory always advances; specs are returned only while the app
     * is not [visible] and [AppSettings.notifyAttention] is on. [HubEvent.Revoked] posts nothing (the keeper and S8 handle it).
     */
    fun decide(event: HubEvent, memory: AttentionMemory, visible: Boolean, settings: AppSettings): AttentionResult {
        val specs = mutableListOf<NotificationSpec>()
        val next = when (event) {
            is HubEvent.TurnUpserted -> {
                val q = event.turn.question
                if (q == null || q.answer != null || q.id in memory.seenQuestions) {
                    memory
                } else {
                    specs += NotificationSpec(AttentionKind.Question, event.sessionId, event.sessionId, null)
                    memory.copy(seenQuestions = (memory.seenQuestions + q.id).toList().takeLast(MAX_SEEN).toSet())
                }
            }
            is HubEvent.SessionStatus -> {
                val busy = event.status.isBusy
                if (memory.busy[event.sessionId] == true && !busy) {
                    specs += NotificationSpec(AttentionKind.RunDone, event.sessionId, event.sessionId, null)
                }
                memory.copy(busy = memory.busy + (event.sessionId to busy))
            }
            is HubEvent.MetaAgentsChanged -> {
                // Direct children of the Meta root only (nested workers are the panel's business).
                val now = event.agents.agents.associate { it.id to it.status }
                memory.agents[event.sessionId]?.let { before ->
                    for (a in event.agents.agents) {
                        if (before[a.id] != "Active") continue
                        val kind = when (a.status) {
                            "Blocked" -> AttentionKind.AgentBlocked
                            "Failed" -> AttentionKind.AgentFailed
                            "Completed" -> AttentionKind.AgentDone
                            else -> continue
                        }
                        specs += NotificationSpec(kind, "agent:${a.id}", event.sessionId, null, a.subagentId.toString())
                    }
                }
                memory.copy(agents = memory.agents + (event.sessionId to now))
            }
            is HubEvent.PlansChanged -> {
                val now = event.plans.associate { it.id to it.status }
                memory.plans[event.workDirectoryId]?.let { before ->
                    for (p in event.plans) {
                        if (before[p.id] == "Building" && p.status == "Completed") {
                            specs += NotificationSpec(AttentionKind.PlanBuilt, "plan:${p.id}", null, event.workDirectoryId, p.title)
                        }
                    }
                }
                memory.copy(plans = memory.plans + (event.workDirectoryId to now))
            }
            HubEvent.Revoked, is HubEvent.MetaHudChanged -> memory
        }
        return AttentionResult(if (visible || !settings.notifyAttention) emptyList() else specs, next)
    }
}
