package com.entitysystems.dyson.remote.conversation

import java.util.Locale

/** What a comment batch is about: one plan's body (S10.f) or the Meta chat bubbles (S6). Each target has its own independent batch. */
sealed interface CommentTarget {
    data class Plan(val planId: Long) : CommentTarget
    data object Session : CommentTarget
}

/**
 * One pending comment: the quoted [excerpt] (already folded and capped) and the trimmed comment [text]. Also used for session (Meta chat)
 * comments, which carry the bubble's [turnId] and whether the bubble is the Meta Agent's ([fromAgent]); plan comments leave both default.
 */
data class PlanCommentItem(val id: String, val excerpt: String, val text: String, val turnId: String? = null, val fromAgent: Boolean = false)

/** The open comment editor: the [quote] it is about, the [text] typed so far, and [editingId] when it edits a pending item. [turnId]/[fromAgent] as in [PlanCommentItem]. */
data class PlanCommentEditor(
    val quote: String,
    val text: String = "",
    val editingId: String? = null,
    val turnId: String? = null,
    val fromAgent: Boolean = false,
)

private const val EXCERPT_MAX_LENGTH = 120

/**
 * Port of DysonFileManager.SanitizeSlug (desktop): lower-case, ASCII letters and digits kept, ' ' '-' '_' '.' become one '-'
 * (never leading or doubled), everything else dropped, trailing '-' trimmed, empty -> "plan".
 * ponytail: R4, Unicode lower-casing can differ from .NET ToLowerInvariant for exotic titles (e.g. U+0130); only the slug in the
 * heading would differ, the plan id still parses. Upgrade path: a fixture case per offending character.
 */
internal fun planCommentSlug(title: String?): String {
    if (title.isNullOrBlank()) return "plan"
    val sb = StringBuilder()
    var lastDash = false
    for (ch in title.trim().lowercase(Locale.ROOT)) {
        if (ch in 'a'..'z' || ch in '0'..'9') {
            sb.append(ch)
            lastDash = false
        } else if (ch == ' ' || ch == '-' || ch == '_' || ch == '.') {
            if (sb.isEmpty() || lastDash) continue
            sb.append('-')
            lastDash = true
        }
    }
    while (sb.isNotEmpty() && sb.last() == '-') sb.setLength(sb.length - 1)
    return if (sb.isEmpty()) "plan" else sb.toString()
}

/** Port of DysonFileViewerComments.FormatExcerpt: trim, CRLF -> LF, LF -> space, first 120 UTF-16 units. */
internal fun planCommentExcerpt(selection: String): String =
    selection.trim().replace("\r\n", "\n").replace('\n', ' ').take(EXCERPT_MAX_LENGTH)

/**
 * Port of DysonFileViewerComments.FormatPrompt over DysonMetaPlanDisplayPath.Format(planId, title), with LF line endings.
 * The fixture mobile/contract-fixtures/v1/plan-comment-message.json is the drift judge (PlanCommentTest).
 */
internal fun planCommentMessage(planId: Long, title: String?, items: List<PlanCommentItem>): String {
    val sb = StringBuilder()
    sb.append("# Plan comments on `metaplan:").append(planId).append('/').append(planCommentSlug(title)).append(".md`\n")
    sb.append('\n').append("Plan ").append(planId)
        .append(" can be edited in place with EditMetaPlan (ReadMetaPlan first for the exact text). ")
        .append("Apply small fixes yourself; relay substantive revisions to the authoring drone. Do not ask for a new plan.\n")
    var first = true
    for (item in items) {
        if (!first) sb.append('\n').append("---\n")
        first = false
        sb.append('\n')
        sb.append("**On:** ").append(item.excerpt).append('\n')
        sb.append('\n')
        sb.append(item.text).append('\n')
    }
    return sb.toString()
}

private const val SESSION_NOTE =
    "Each comment quotes a message from this Meta chat. Turn is that message's turn id: for the user's messages " +
        "it matches a [turnId=…] header in your history; for your own posts it matches the turnId returned by the tool call that posted it."

/**
 * Port of DysonMetaSessionComments.FormatPrompt (Engine), LF line endings; [sessionId] is the Meta root id (lowercase D GUID).
 * The fixture mobile/contract-fixtures/v1/session-comment-message.json is the drift judge (PlanCommentTest).
 */
internal fun sessionCommentMessage(sessionId: String, items: List<PlanCommentItem>): String {
    val sb = StringBuilder()
    sb.append("# Session comments on `metasession:").append(sessionId).append("`\n")
    sb.append('\n').append(SESSION_NOTE).append('\n')
    var first = true
    for (item in items) {
        if (!first) sb.append('\n').append("---\n")
        first = false
        sb.append('\n')
        sb.append("**Turn:** `").append(item.turnId.orEmpty()).append("` · ").append(if (item.fromAgent) "Meta Agent" else "user").append('\n')
        sb.append('\n')
        sb.append("**On:** ").append(item.excerpt).append('\n')
        sb.append('\n')
        sb.append(item.text).append('\n')
    }
    return sb.toString()
}

/** The batch as it would be after Add / Save for [editor]: replaces the item being edited, else appends. */
internal fun planCommentWith(items: List<PlanCommentItem>, editor: PlanCommentEditor, newId: String = ""): List<PlanCommentItem> {
    val editing = editor.editingId
    val item = PlanCommentItem(editing ?: newId, editor.quote, editor.text.trim(), editor.turnId, editor.fromAgent)
    return if (editing != null && items.any { it.id == editing }) items.map { if (it.id == editing) item else it } else items + item
}

/** True when the batched message with [editor] applied would pass the SendPrompt limit (MAX_MESSAGE_CHARS). */
internal fun planCommentTooLong(planId: Long, title: String?, items: List<PlanCommentItem>, editor: PlanCommentEditor): Boolean =
    planCommentMessage(planId, title, planCommentWith(items, editor)).length > MAX_MESSAGE_CHARS

/** Session-batch twin of [planCommentTooLong]. */
internal fun sessionCommentTooLong(sessionId: String, items: List<PlanCommentItem>, editor: PlanCommentEditor): Boolean =
    sessionCommentMessage(sessionId, planCommentWith(items, editor)).length > MAX_MESSAGE_CHARS
