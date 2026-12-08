package com.entitysystems.dyson.remote.files

import android.net.Uri

/** What a phone-runnable message action (C28) opens. Paths are work-relative; "" is the work root. */
sealed interface FuncRoute {
    data class OpenPlan(val id: Long) : FuncRoute
    data class OpenScratch(val id: Long) : FuncRoute
    data class OpenFile(val path: String) : FuncRoute
    data class OpenFolder(val path: String) : FuncRoute
    data class OpenUrl(val url: String) : FuncRoute
}

/**
 * Lexical re-validation of a `runsOn: phone` func (defence in depth; the server is authoritative). Mirrors
 * `DysonBuiltInConversationActions` on the desktop: ordinal prefixes on the trimmed key, digits-only positive ids,
 * no rooted path or `..` segment, http(s) URLs with a host. Null = not runnable here, so the button renders PC-only.
 */
object FuncRouter {
    fun route(func: String?): FuncRoute? {
        val key = func?.trim().orEmpty()
        fun payload(prefix: String) = key.removePrefix(prefix).trim()
        return when {
            key.startsWith("open_plan:") -> id(payload("open_plan:"))?.let(FuncRoute::OpenPlan)
            key.startsWith("open_scratch:") -> id(payload("open_scratch:"))?.let(FuncRoute::OpenScratch)
            key.startsWith("open_file:") -> path(payload("open_file:"), folder = false)?.let(FuncRoute::OpenFile)
            key.startsWith("open_folder:") -> path(payload("open_folder:"), folder = true)?.let(FuncRoute::OpenFolder)
            key.startsWith("open_url:") -> url(payload("open_url:"))?.let(FuncRoute::OpenUrl)
            else -> null
        }
    }

    private fun id(s: String): Long? =
        if (s.isNotEmpty() && s.all { it in '0'..'9' }) s.toLongOrNull()?.takeIf { it > 0 } else null

    private fun path(s: String, folder: Boolean): String? {
        if (s.isEmpty() || s.contains('\u0000')) return null
        val rooted = s.startsWith('/') || s.startsWith('\\') || (s.length >= 2 && s[1] == ':')
        if (rooted || s.split('/', '\\').any { it == ".." }) return null
        val norm = s.replace('\\', '/').trimEnd('/').removePrefix("./")
        return when {
            folder && (norm == "." || norm.isEmpty()) -> ""
            norm.isEmpty() || norm == "." -> null
            else -> norm
        }
    }

    private fun url(s: String): String? {
        val uri = runCatching { Uri.parse(s) }.getOrNull() ?: return null
        val scheme = uri.scheme?.lowercase()
        return s.takeIf { (scheme == "http" || scheme == "https") && !uri.host.isNullOrBlank() }
    }
}
