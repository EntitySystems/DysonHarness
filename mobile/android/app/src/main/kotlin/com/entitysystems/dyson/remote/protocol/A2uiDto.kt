package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.contentOrNull

/** C35 `SubmitA2uiAction` result. Every failure is a HubException (`unknown_surface`, `not_question_bound`, `already answered`, `checks_failed: ...`). */
@Serializable
data class A2uiActionResult(val ok: Boolean = false)

/**
 * C36 `GetPipelineCard` result: a server snapshot of a PipelineRun component. [run] and every job are kept as raw JSON until the
 * PipelineRun renderer (slice A5) reads them; [hiddenJobs] counts the jobs the server left out of a group.
 */
@Serializable
data class PipelineCardDto(
    val message: String? = null,
    val groups: List<PipelineGroupDto> = emptyList(),
    val isActive: Boolean = false,
)

@Serializable
data class PipelineGroupDto(
    val run: JsonObject? = null,
    val jobs: List<JsonObject> = emptyList(),
    val hiddenJobs: Int = 0,
)

/** Typed view of [PipelineGroupDto.run] (hub-pipeline-card.json); null when absent or malformed. */
fun PipelineGroupDto.runDto(): PipelineRunDto? =
    run?.let { runCatching { DysonJson.decodeFromJsonElement(PipelineRunDto.serializer(), it) }.getOrNull() }

/** Typed view of [PipelineGroupDto.jobs]; a malformed job is skipped. */
fun PipelineGroupDto.jobDtos(): List<PipelineJobDto> =
    jobs.mapNotNull { j -> runCatching { DysonJson.decodeFromJsonElement(PipelineJobDto.serializer(), j) }.getOrNull() }

/** The run header of a [PipelineGroupDto]. [openFunc] is a FuncRouter func (`open_url:...`). */
@Serializable
data class PipelineRunDto(
    val runId: Long = 0,
    val header: String = "",
    val title: String = "",
    val meta: String = "",
    val stateLabel: String = "",
    val stateClass: String = "neutral",
    val isRunning: Boolean = false,
    val isActive: Boolean = false,
    val openFunc: String? = null,
)

/** One job row of a [PipelineGroupDto]; [message] is set instead of the row when the job was not found. */
@Serializable
data class PipelineJobDto(
    val id: Long = 0,
    val name: String = "",
    val stateLabel: String = "",
    val stateClass: String = "neutral",
    val isRunning: Boolean = false,
    val isActive: Boolean = false,
    val duration: String? = null,
    val openFunc: String? = null,
    val message: String? = null,
)

/**
 * C37: the `@media` decoration the server adds to Image / ImageGallery / AudioPlayer / LocalVideo components inside C34
 * (DTO copy only). [token] opens `GET /api/remote/media/{token}`; [kind] is the `GetWorkFile` kind (image, audio, video, ...);
 * images also carry [etag], [width], [height].
 */
@Serializable
data class A2uiMediaDto(
    val token: String,
    val contentType: String = "",
    val size: Long = 0,
    val kind: String = "",
    val etag: String? = null,
    val width: Int? = null,
    val height: Int? = null,
)

/** The component's `@media` decoration, or null when absent or malformed. */
fun JsonObject.a2uiMedia(): A2uiMediaDto? =
    (this["@media"] as? JsonObject)?.let { runCatching { DysonJson.decodeFromJsonElement(A2uiMediaDto.serializer(), it) }.getOrNull() }

/** The component's `@mediaError` card text (the server could not mint a token), or null. */
fun JsonObject.a2uiMediaError(): String? = (this["@mediaError"] as? JsonPrimitive)?.takeIf { it.isString }?.contentOrNull
