package com.entitysystems.dyson.remote.protocol

import kotlinx.serialization.Serializable

/**
 * application/problem+json. Only `title` (the stable key: invalid_token, revoked, too_many_pending, rate_limited,
 * server_error, invalid_request, not_found) and `status` are relied on; `type` varies (about:blank, RFC URL, absent).
 */
@Serializable
data class ProblemDetails(
    val type: String? = null,
    val title: String? = null,
    val status: Int? = null,
    val detail: String? = null,
    val traceId: String? = null,
) {
    companion object {
        const val INVALID_TOKEN = "invalid_token"
        const val REVOKED = "revoked"
        const val TOO_MANY_PENDING = "too_many_pending"
        const val RATE_LIMITED = "rate_limited"
        const val SERVER_ERROR = "server_error"
    }
}
