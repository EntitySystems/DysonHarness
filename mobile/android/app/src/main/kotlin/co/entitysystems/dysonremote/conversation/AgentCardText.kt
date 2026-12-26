package co.entitysystems.dysonremote.conversation

import android.content.res.Resources
import androidx.annotation.StringRes
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.protocol.AgentNodeDto

// Port of the desktop DysonAgentCardText (src/Harness/Harness.Engine/Remote/DysonAgentCardText.cs, plan 480): one
// status cue per agent card and the words around it. Keep the two in step; AgentCardTextTest mirrors DysonAgentCardTextTests.

/** Visual/semantic state of an agent card; [label] is the status word (the UI never shows "Active"). */
enum class AgentCue(@StringRes val label: Int) {
    Running(R.string.meta_agent_status_running),
    Completed(R.string.meta_agent_status_done),
    Failed(R.string.meta_agent_status_failed),
    Blocked(R.string.meta_agent_status_blocked),
    Stopped(R.string.meta_agent_status_stopped),
    Interrupted(R.string.meta_agent_status_interrupted),
    Unknown(R.string.meta_agent_status_unknown),
}

/** Running when [isRunning], else the DysonSessionStatus name (case-insensitive); anything else is Unknown. */
internal fun agentCue(status: String?, isRunning: Boolean): AgentCue =
    if (isRunning) AgentCue.Running
    else when (status?.trim()?.lowercase()) {
        "active" -> AgentCue.Running
        "completed" -> AgentCue.Completed
        "failed" -> AgentCue.Failed
        "blocked" -> AgentCue.Blocked
        "stopped" -> AgentCue.Stopped
        "interrupted" -> AgentCue.Interrupted
        else -> AgentCue.Unknown
    }

internal val AgentNodeDto.cue: AgentCue get() = agentCue(status, isRunning)

/** The status word; Unknown shows the trimmed raw status, or "Unknown". */
internal fun agentStatusLabel(res: Resources, cue: AgentCue, rawStatus: String? = null): String =
    if (cue == AgentCue.Unknown && !rawStatus.isNullOrBlank()) rawStatus.trim() else res.getString(cue.label)

/** Friendly mode name: PascalCase raw values are split into words ("MetaAgentDrone" -> "Meta Agent Drone"); blank is "Agent". */
internal fun agentModeLabel(res: Resources, agentMode: String?): String {
    val raw = agentMode?.trim()
    if (raw.isNullOrEmpty()) return res.getString(R.string.meta_agent_mode_default)
    return buildString(raw.length + 4) {
        raw.forEachIndexed { i, c ->
            if (i > 0 && c.isUpperCase() && (raw[i - 1].isLowerCase() || raw[i - 1].isDigit())) append(' ')
            append(c)
        }
    }
}

/** Trimmed title, else the mode label. */
internal fun agentDisplayTitle(res: Resources, title: String?, agentMode: String?): String =
    if (title.isNullOrBlank()) agentModeLabel(res, agentMode) else title.trim()

/** Done count clamped to 0..total, or null when there is no total. */
internal fun agentTodoDone(done: Int?, total: Int?): Int? = total?.takeIf { it > 0 }?.let { (done ?: 0).coerceIn(0, it) }

/** "2 of 5 tasks complete", or null when there is no total. */
internal fun agentTodoAccessible(res: Resources, done: Int?, total: Int?): String? =
    agentTodoDone(done, total)?.let { res.getString(R.string.meta_agent_todos_a11y, it, total) }

/** True when the child label is non-blank and not the parent's (ordinal). */
internal fun showNestedModelLabel(childLabel: String?, parentLabel: String?): Boolean =
    !childLabel.isNullOrBlank() && childLabel != parentLabel

/**
 * TalkBack name, comma-joined: title with #id, mode, status, todos, activity, and the model label when it differs from
 * [parentModelLabel] (null parent = always when present).
 */
internal fun agentAccessibleName(res: Resources, agent: AgentNodeDto, parentModelLabel: String? = null): String {
    val title = agentDisplayTitle(res, agent.title, agent.agentMode)
    return listOfNotNull(
        if (agent.subagentId > 0) "$title #${agent.subagentId}" else title,
        agentModeLabel(res, agent.agentMode),
        agentStatusLabel(res, agent.cue, agent.status),
        agentTodoAccessible(res, agent.todoDone, agent.todoTotal),
        agent.activity?.takeIf { it.isNotBlank() }?.trim(),
        agent.modelLabel?.takeIf { showNestedModelLabel(it, parentModelLabel) }?.trim(),
    ).joinToString(", ")
}
