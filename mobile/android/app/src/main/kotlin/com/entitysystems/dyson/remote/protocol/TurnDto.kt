package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable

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

@Serializable
data class QuestionAnswerDto(
    val selected: List<String> = emptyList(),
    val customText: String? = null,
    val answeredUtc: String,
)
