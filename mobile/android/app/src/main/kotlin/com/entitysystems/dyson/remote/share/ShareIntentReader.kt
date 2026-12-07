package com.entitysystems.dyson.remote.share

import android.content.ContentResolver
import android.content.Intent
import android.net.Uri
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import androidx.core.content.IntentCompat
import java.io.File
import java.util.UUID

/** C-SHARE limits (desktop composer limits): at most this many files, each at most this many bytes. */
const val MAX_SHARE_FILES = 8
const val MAX_SHARE_FILE_BYTES = 25L * 1024 * 1024

enum class ShareIssue { TooLarge, Unreadable, OverCount, Empty }

/** One shared file, already copied to the app cache ([file] is null when [issue] is set, e.g. TooLarge, Unreadable, Empty or OverCount). [uploadId] is set once uploaded. */
data class ShareItem(
    val id: String,
    val file: File?,
    val name: String,
    val mime: String?,
    val size: Long,
    val issue: ShareIssue? = null,
    val uploadId: String? = null,
)

/** What the intent carries before any file is read: the merged text and the content URIs. */
data class SharedContent(val text: String, val uris: List<Uri>)

/** The text plus the cached files. */
data class ShareInput(val text: String, val items: List<ShareItem>)

/** Reads an ACTION_SEND / ACTION_SEND_MULTIPLE intent (plan 465, 5.2). [read] is pure; [load] blocks on I/O. */
object ShareIntentReader {
    /** EXTRA_TEXT, with EXTRA_SUBJECT on its own line first when present and different. */
    fun mergeText(text: CharSequence?, subject: CharSequence?): String {
        val t = text?.toString()?.trim().orEmpty()
        val s = subject?.toString()?.trim().orEmpty()
        return when {
            s.isEmpty() || s == t -> t
            t.isEmpty() -> s
            else -> "$s\n$t"
        }
    }

    /** Only the leaf of a display name; a client-supplied path never survives. */
    fun leafName(raw: String?): String =
        raw?.substringAfterLast('/')?.substringAfterLast('\\')?.trim()?.takeIf { it.isNotEmpty() && it != "." && it != ".." } ?: "file"

    /** The desktop tells image from file by extension: a name without one (`image:1234`, `IMG_1`) gets the MIME type's. */
    fun withExtension(name: String, mime: String?, extFor: (String) -> String? = { MimeTypeMap.getSingleton().getExtensionFromMimeType(it) }): String {
        if (name.substringAfterLast('.', "").isNotEmpty()) return name
        val ext = mime?.substringBefore(';')?.trim()?.lowercase()?.takeIf { it.isNotEmpty() }?.let(extFor)?.takeIf { it.isNotEmpty() } ?: return name
        return "${name.trimEnd('.')}.$ext"
    }

    /** Only `content://` URIs are accepted: a `file://` URI could point at the app's own private files. */
    fun read(intent: Intent): SharedContent {
        if (intent.action != Intent.ACTION_SEND && intent.action != Intent.ACTION_SEND_MULTIPLE) return SharedContent("", emptyList())
        val text = mergeText(intent.getCharSequenceExtra(Intent.EXTRA_TEXT), intent.getCharSequenceExtra(Intent.EXTRA_SUBJECT))
        val uris = LinkedHashSet<Uri>()
        runCatching { IntentCompat.getParcelableExtra(intent, Intent.EXTRA_STREAM, Uri::class.java) }.getOrNull()?.let(uris::add)
        runCatching { IntentCompat.getParcelableArrayListExtra(intent, Intent.EXTRA_STREAM, Uri::class.java) }.getOrNull()?.let(uris::addAll)
        intent.clipData?.let { clip -> for (i in 0 until clip.itemCount) clip.getItemAt(i).uri?.let(uris::add) }
        return SharedContent(text, uris.filter { it.scheme == "content" })
    }

    /**
     * Copies the first [MAX_SHARE_FILES] URIs into [dir] straight away (the read grant can end with the activity); the rest are
     * listed as OverCount without being opened. A file over [maxBytes] is not kept (TooLarge); one that cannot be opened is
     * Unreadable; one with no bytes is Empty. Blocking: call on Dispatchers.IO.
     */
    fun load(
        resolver: ContentResolver,
        content: SharedContent,
        dir: File,
        maxBytes: Long = MAX_SHARE_FILE_BYTES,
        newId: () -> String = { UUID.randomUUID().toString() },
    ): ShareInput {
        dir.mkdirs()
        return ShareInput(
            content.text,
            content.uris.mapIndexed { i, uri -> describe(resolver, uri, dir, maxBytes, newId(), copy = i < MAX_SHARE_FILES) },
        )
    }

    private fun describe(resolver: ContentResolver, uri: Uri, dir: File, maxBytes: Long, id: String, copy: Boolean): ShareItem {
        var name: String? = null
        var size: Long? = null
        runCatching {
            resolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE), null, null, null)?.use { c ->
                if (c.moveToFirst()) {
                    if (!c.isNull(0)) name = c.getString(0)
                    if (!c.isNull(1)) size = c.getLong(1)
                }
            }
        }
        val mime = runCatching { resolver.getType(uri) }.getOrNull()
        val leaf = withExtension(leafName(name ?: uri.lastPathSegment), mime)
        val declared = size
        if (!copy) return ShareItem(id, null, leaf, mime, declared ?: 0, ShareIssue.OverCount)
        if (declared != null && declared > maxBytes) return ShareItem(id, null, leaf, mime, declared, ShareIssue.TooLarge)
        val file = File(dir, id)
        val copied = runCatching { resolver.openInputStream(uri)?.use { copyBounded(it, file, maxBytes) } }.getOrNull()
        return when {
            copied == null -> { file.delete(); ShareItem(id, null, leaf, mime, declared ?: 0, ShareIssue.Unreadable) }
            copied < 0 -> { file.delete(); ShareItem(id, null, leaf, mime, maxBytes + 1, ShareIssue.TooLarge) }
            copied == 0L -> { file.delete(); ShareItem(id, null, leaf, mime, 0, ShareIssue.Empty) }
            else -> ShareItem(id, file, leaf, mime, copied)
        }
    }

    /** Bytes copied, or -1 when the stream is longer than [max] (the partial file is left for the caller to delete). */
    private fun copyBounded(input: java.io.InputStream, file: File, max: Long): Long {
        var total = 0L
        file.outputStream().use { out ->
            val buf = ByteArray(64 * 1024)
            while (true) {
                val n = input.read(buf)
                if (n < 0) break
                total += n
                if (total > max) return -1
                out.write(buf, 0, n)
            }
        }
        return total
    }
}
