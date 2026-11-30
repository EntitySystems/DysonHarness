package com.entitysystems.dyson.remote.net

import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.protocol.ProblemDetails
import java.io.IOException
import kotlinx.serialization.SerializationException
import kotlinx.serialization.decodeFromString

/** Expected failures are values, never exceptions (plan 398, Errors). */
sealed interface ApiResult<out T> {
    data class Ok<T>(val value: T) : ApiResult<T>
    data class HttpError(val code: Int, val problem: ProblemDetails?) : ApiResult<Nothing>
    data class RateLimited(val retryAfterS: Int, val tooManyPending: Boolean) : ApiResult<Nothing>
    data object NotFound : ApiResult<Nothing>
    data object ServerError : ApiResult<Nothing>
    data object Unreachable : ApiResult<Nothing>
    data object PinMismatch : ApiResult<Nothing>
    data class Unauthorized(val revoked: Boolean) : ApiResult<Nothing>
}

/** Retry-After defaults when the header is missing: 30 s for too_many_pending, otherwise 5 s. A 429 is never Unauthorized. */
private const val DEFAULT_RETRY_TOO_MANY_PENDING_S = 30
private const val DEFAULT_RETRY_S = 5

/** Maps a finished HTTP response (already read) to a result; [ok] decodes a 2xx body. */
fun <T> mapResponse(code: Int, retryAfter: String?, body: String, ok: (String) -> T): ApiResult<T> {
    if (code in 200..299) {
        return try {
            ApiResult.Ok(ok(body))
        } catch (_: SerializationException) {
            ApiResult.ServerError // malformed response
        } catch (_: IllegalArgumentException) {
            ApiResult.ServerError
        }
    }
    val problem = runCatching { DysonJson.decodeFromString<ProblemDetails>(body) }.getOrNull()
    return when {
        code == 401 -> ApiResult.Unauthorized(revoked = problem?.title == ProblemDetails.REVOKED)
        code == 404 -> ApiResult.NotFound
        code == 429 -> {
            val pending = problem?.title == ProblemDetails.TOO_MANY_PENDING
            val s = retryAfter?.trim()?.toIntOrNull()?.coerceIn(1, 3600)
                ?: if (pending) DEFAULT_RETRY_TOO_MANY_PENDING_S else DEFAULT_RETRY_S
            ApiResult.RateLimited(s, pending)
        }
        code >= 500 -> ApiResult.ServerError
        else -> ApiResult.HttpError(code, problem)
    }
}

/** A handshake failure caused by our pin check is PinMismatch; any other IOException is Unreachable (C20). */
fun mapFailure(e: IOException): ApiResult<Nothing> =
    if (generateSequence<Throwable>(e) { it.cause }.any { it is PinMismatchException }) ApiResult.PinMismatch else ApiResult.Unreachable
