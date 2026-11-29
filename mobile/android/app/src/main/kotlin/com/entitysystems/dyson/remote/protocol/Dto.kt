package com.entitysystems.dyson.remote.protocol

import java.time.Instant
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json

/**
 * The one Json for every DTO (docs/remote/README.md, C15). The server omits null fields, so every optional field is
 * nullable with a null default; encodeDefaults keeps constant request fields (platform) on the wire while
 * explicitNulls = false keeps absent optionals out of request bodies.
 */
val DysonJson = Json {
    ignoreUnknownKeys = true
    explicitNulls = false
    encodeDefaults = true
}

/** Timestamps end in Z with 0, 3 or 7 fractional digits; Instant.parse accepts all three. Null when malformed. */
fun parseUtc(value: String?): Instant? = value?.let { runCatching { Instant.parse(it) }.getOrNull() }

/** GET /api/remote/info (unauthenticated). */
@Serializable
data class InfoDto(val id: String, val name: String, val ver: String, val api: Int, val fingerprint: String)

/** Hub GetServerInfo(). */
@Serializable
data class ServerInfo(val id: String, val name: String, val ver: String, val api: Int)

@Serializable
data class AuthRequestBody(val deviceName: String, val platform: String = "android", val appVersion: String)

@Serializable
data class AuthRequestCreated(
    val ticketId: String,
    val pairingCode: String,
    val pollAfterMs: Long = 2000,
    val expiresInMs: Long = 300_000,
)

/** status: pending | denied | expired | accepted. token and deviceId only on accepted, exactly once. */
@Serializable
data class AuthPoll(
    val status: String,
    val retryAfterMs: Long? = null,
    val token: String? = null,
    val deviceId: String? = null,
)

@Serializable
data class MeDto(val deviceId: String, val name: String, val platform: String, val createdUtc: String)

@Serializable
data class WorkDirectoryDto(val id: String, val name: String, val path: String, val lastOpenedUtc: String? = null)

/** status is the desktop DysonSessionStatus name; agentMode a display name ("Meta Agent", "Work"); title may be absent. */
@Serializable
data class SessionDto(
    val id: String,
    val title: String? = null,
    val agentMode: String,
    val status: String,
    val isMetaAgent: Boolean = false,
    val isBusy: Boolean = false,
    val queuedCount: Int = 0,
    val lastActivityUtc: String? = null,
)

@Serializable
data class ConversationDto(val turns: List<TurnDto> = emptyList(), val hasMore: Boolean = false)

@Serializable
data class SendPromptResult(val turnId: String, val queued: Boolean = false, val clientMessageId: String? = null)

@Serializable
data class SessionStatusDto(val status: String, val isBusy: Boolean = false, val queuedCount: Int = 0)
