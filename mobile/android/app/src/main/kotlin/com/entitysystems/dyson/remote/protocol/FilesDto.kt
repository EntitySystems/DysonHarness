package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable

/** C29 `GetScratchFile` result. */
@Serializable
data class ScratchFileDto(val id: Long, val title: String = "", val markdown: String = "", val updatedUtc: String? = null)

/**
 * C30 `GetWorkFile` result. [kind] is zip, audio, video, pdf, image, binary, markdown, text or tooLarge; an unknown value renders
 * as the info card. Text kinds carry the first 256 KiB in [text]; image/audio/video carry [mediaToken] for
 * `GET /api/remote/media/{token}` (C32, bearer, pinned client only); images also carry [etag] and the source [width]/[height].
 */
@Serializable
data class WorkFileDto(
    val relativePath: String,
    val fileName: String = "",
    val kind: String = "",
    val contentType: String? = null,
    val size: Long = 0,
    val modifiedUtc: String? = null,
    val text: String? = null,
    val textTruncated: Boolean = false,
    val lineCount: Int? = null,
    val mediaToken: String? = null,
    val etag: String? = null,
    val width: Int? = null,
    val height: Int? = null,
)

/** C31 `ListWorkDirectoryEntries` result. [relativePath] is "" for the work root, whose [parent] is null. */
@Serializable
data class WorkDirectoryListingDto(
    val relativePath: String = "",
    val parent: String? = null,
    val entries: List<WorkDirectoryEntryDto> = emptyList(),
    val truncated: Boolean = false,
)

@Serializable
data class WorkDirectoryEntryDto(
    val name: String,
    val relativePath: String,
    val isDirectory: Boolean = false,
    val size: Long? = null,
    val modifiedUtc: String? = null,
)
