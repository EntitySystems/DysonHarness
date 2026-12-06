package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable

/** C24: a model the session's provider can switch to. [efforts] may be empty (no effort modes). */
@Serializable
data class ModelOptionDto(
    val slug: String,
    val label: String,
    val efforts: List<String> = emptyList(),
    val defaultEffort: String? = null,
)

/** C24: the model the session runs now; [effort] is the active effort mode, absent when none is set. */
@Serializable
data class CurrentModelDto(
    val slug: String,
    val label: String,
    val efforts: List<String> = emptyList(),
    val defaultEffort: String? = null,
    val effort: String? = null,
)

/** Result of GetSessionModel and SetSessionModel. */
@Serializable
data class SessionModelDto(val current: CurrentModelDto, val models: List<ModelOptionDto> = emptyList())

/** C23: one image of SendPromptWithImages (JPEG bytes, base64). */
@Serializable
data class ImageUploadDto(val fileName: String? = null, val dataBase64: String)
