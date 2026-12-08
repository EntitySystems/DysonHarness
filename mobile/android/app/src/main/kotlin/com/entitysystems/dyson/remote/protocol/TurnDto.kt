package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject

/** kind is the desktop DysonAgentTurnKind name; unknown kinds render as plain text. Replace turns by [id]. */
@Serializable
data class TurnDto(
    val id: String,
    val kind: String,
    val instruction: String? = null,
    val assistantText: String? = null,
    val title: String? = null,
    val startedUtc: String,
    val completedUtc: String? = null,
    val toolCallCount: Int = 0,
    val clientMessageId: String? = null,
    val question: QuestionDto? = null,
    /** C23: images attached to the user's prompt; absent (0) when none. */
    val imageCount: Int = 0,
    /** C26: user comments injected during a root Meta turn, oldest first; omitted by the server when empty. */
    val comments: List<String> = emptyList(),
    /** Additive: one entry per attached image (same order as [imageCount]); [TurnImageDto.url] is a presigned HTTPS URL, absent when none or expired. */
    val images: List<TurnImageDto> = emptyList(),
    /** C27: the tool-call log of a classic (non-Meta-root) turn, oldest first, at most the newest 300; [toolCallCount] may be larger. */
    val toolCalls: List<ToolCallDto> = emptyList(),
    /** C27: assistant text written before or between tool rounds, by [InterimTextDto.round]. */
    val interimTexts: List<InterimTextDto> = emptyList(),
    /** C28: message action buttons of a root Meta turn (max 8); omitted by an old server, so no buttons. */
    val actions: List<ActionDto> = emptyList(),
    /**
     * C34: the turn's A2UI surface snapshot `{ surfaceId, questionId?, revision, components[], dataModel, lastError?, embeddedQuestions? }`
     * (root Meta session only; the server omits it when the surface is deleted or outside the newest-50 window). Kept as raw JSON:
     * components are open-ended `{id, component, ...props}` objects; [com.entitysystems.dyson.remote.a2ui.A2uiSurface] renders it.
     */
    val a2ui: JsonObject? = null,
    /** C34b: true on a question turn whose card is drawn inside another surface (QuestionSlot); hide the standalone card. */
    val questionEmbedded: Boolean = false,
)

/**
 * C28. [runsOn] is "phone" (a built-in the phone opens natively) or "pc"; any other value is treated as "pc".
 * The phone still re-validates [func] lexically (FuncRouter) before running it.
 */
@Serializable
data class ActionDto(val label: String = "", val func: String = "", val runsOn: String = "pc") {
    val isPhone: Boolean get() = runsOn == "phone"
}

/** C27. [status] is the DysonToolCallStatus name (Queued, Working, Completed, Failed); an unknown value renders as raw text. */
@Serializable
data class ToolCallDto(
    val callId: String,
    val name: String,
    val stage: Int = 0,
    val round: Int = 0,
    val status: String = "",
    val summary: String? = null,
    val resultPreview: String? = null,
    val isError: Boolean = false,
    val startedUtc: String? = null,
    val completedUtc: String? = null,
    /** True when the args and result are withheld by the server. */
    val redacted: Boolean = false,
)

@Serializable
data class InterimTextDto(val round: Int = 0, val text: String = "")

/** C27 `GetToolCall` result: the [ToolCallDto] fields plus the raw arguments and result (each capped at 64 Ki chars by the server). */
@Serializable
data class ToolCallDetailDto(
    val callId: String,
    val name: String,
    val stage: Int = 0,
    val round: Int = 0,
    val status: String = "",
    val argumentsJson: String = "",
    val summary: String? = null,
    val resultPreview: String? = null,
    val isError: Boolean = false,
    val startedUtc: String? = null,
    val completedUtc: String? = null,
    val redacted: Boolean = false,
    val argumentsTruncated: Boolean = false,
    val result: String? = null,
    val resultTruncated: Boolean = false,
    val argumentsError: String? = null,
)

@Serializable
data class TurnImageDto(val fileName: String = "", val url: String? = null)

@Serializable
data class QuestionDto(
    val id: String,
    val question: String,
    val choices: List<String> = emptyList(),
    val multiSelect: Boolean = false,
    val allowCustomAnswer: Boolean = false,
    val answer: QuestionAnswerDto? = null,
)

/** C38 `ListPendingQuestions` item: an open question card of the Meta root; [turnId] is the chat turn that holds it, [message] its text (server-capped). */
@Serializable
data class PendingQuestionDto(
    val turnId: String,
    val message: String = "",
    val postedUtc: String,
    val question: QuestionDto,
)

@Serializable
data class QuestionAnswerDto(
    val selected: List<String> = emptyList(),
    val customText: String? = null,
    val answeredUtc: String,
)
