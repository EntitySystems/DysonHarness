package com.entitysystems.dyson.remote.conversation

import android.content.ClipData
import android.content.ClipDescription
import android.os.PersistableBundle
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Build
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material.icons.rounded.Create
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material.icons.rounded.KeyboardArrowRight
import androidx.compose.material.icons.rounded.List
import androidx.compose.material.icons.rounded.Person
import androidx.compose.material.icons.rounded.Search
import androidx.compose.material.icons.rounded.Settings
import androidx.compose.material.icons.rounded.Share
import androidx.compose.material.icons.rounded.Warning
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.State
import androidx.compose.runtime.produceState
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.ClipEntry
import androidx.compose.ui.platform.LocalClipboard
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.ToolCallDto
import com.entitysystems.dyson.remote.protocol.parseUtc
import com.entitysystems.dyson.remote.ui.theme.DysonMono
import com.entitysystems.dyson.remote.ui.theme.LocalDysonColors
import java.util.Locale
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

// S6.d9 tool log (F43, C27). Classic sessions only; the Feed in ConversationScreen.kt decides where these items go.

internal enum class ToolCategory { File, Search, Shell, Web, Agent, Todo, Other }

/** Category by tool name, for the row icon. ponytail: name heuristics; ceiling: a new tool family shows as Other until added here. */
internal fun toolCategory(name: String): ToolCategory {
    val n = name.lowercase()
    return when {
        "search" in n || "grep" in n || "find" in n -> ToolCategory.Search
        "web" in n || "fetch" in n || "browser" in n || "http" in n -> ToolCategory.Web
        "shell" in n || "execute" in n || "command" in n -> ToolCategory.Shell
        "agent" in n -> ToolCategory.Agent
        "todo" in n || "plan" in n -> ToolCategory.Todo
        "file" in n || "read" in n || "write" in n || "edit" in n || "director" in n || "image" in n -> ToolCategory.File
        else -> ToolCategory.Other
    }
}

private fun categoryIcon(c: ToolCategory): ImageVector = when (c) {
    ToolCategory.File -> Icons.Rounded.Create
    ToolCategory.Search -> Icons.Rounded.Search
    ToolCategory.Shell -> Icons.Rounded.Build
    ToolCategory.Web -> Icons.Rounded.Share
    ToolCategory.Agent -> Icons.Rounded.Person
    ToolCategory.Todo -> Icons.Rounded.List
    ToolCategory.Other -> Icons.Rounded.Settings
}

/** `0.4 s`, `12 s`, `1 m 05 s`. */
internal fun formatToolDuration(ms: Long): String {
    val m = ms.coerceAtLeast(0)
    return when {
        m < 10_000 -> "${m / 1000}.${(m % 1000) / 100} s"
        m < 60_000 -> "${m / 1000} s"
        else -> String.format(Locale.ROOT, "%d m %02d s", m / 60_000, (m / 1000) % 60)
    }
}

/** Working: [nowMs] minus the start; terminal: completed minus start; null when a stamp is missing. */
internal fun toolDurationMs(call: ToolCallDto, nowMs: Long): Long? {
    val start = parseUtc(call.startedUtc)?.toEpochMilli() ?: return null
    if (call.status == "Working") return nowMs - start
    return parseUtc(call.completedUtc)?.toEpochMilli()?.let { it - start }
}

/** One clock for every Working row: ticks once a second while [active], and not at all otherwise. */
@Composable
internal fun rememberToolTicker(active: Boolean): State<Long> =
    produceState(System.currentTimeMillis(), active) {
        value = System.currentTimeMillis()
        while (active) {
            delay(1000)
            value = System.currentTimeMillis()
        }
    }

@Composable
private fun statusLabel(status: String): String = when (status) {
    "Queued" -> stringResource(R.string.tool_status_queued)
    "Working" -> stringResource(R.string.tool_status_working)
    "Completed" -> stringResource(R.string.tool_status_completed)
    "Failed" -> stringResource(R.string.tool_status_failed)
    else -> status
}

@Composable
private fun ToolSpinner() {
    CircularProgressIndicator(Modifier.size(16.dp).clearAndSetSemantics {}, strokeWidth = 2.dp)
}

/** S6.d9a: one line, 48 dp target. [now] is read only while the call is Working, so only those rows recompose on the tick. */
@Composable
internal fun ToolCallRow(call: ToolCallDto, expanded: Boolean, now: () -> Long, onToggle: () -> Unit, modifier: Modifier = Modifier) {
    val duration = toolDurationMs(call, if (call.status == "Working") now() else 0L)?.let(::formatToolDuration)
    val state = listOfNotNull(statusLabel(call.status).takeIf { it.isNotBlank() }, duration).joinToString(", ")
    val action = stringResource(if (expanded) R.string.tool_collapse else R.string.tool_expand)
    Row(
        modifier
            .fillMaxWidth()
            .heightIn(min = 48.dp)
            .clickable(onClickLabel = action, role = Role.Button, onClick = onToggle)
            .semantics { stateDescription = state }
            .padding(horizontal = 12.dp)
            .testTag("S6.d9a"),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Icon(categoryIcon(toolCategory(call.name)), contentDescription = null, modifier = Modifier.size(18.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
        Text(call.name, style = MaterialTheme.typography.labelMedium, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.widthIn(max = 132.dp))
        Text(
            if (call.redacted) "" else call.summary.orEmpty(),
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f),
        )
        when (call.status) {
            "Queued" -> Box(Modifier.size(16.dp).border(1.5.dp, MaterialTheme.colorScheme.outline, CircleShape))
            "Working" -> ToolSpinner()
            "Completed" -> Icon(Icons.Rounded.Check, contentDescription = null, modifier = Modifier.size(18.dp), tint = LocalDysonColors.current.success)
            "Failed" -> Icon(Icons.Rounded.Warning, contentDescription = null, modifier = Modifier.size(18.dp), tint = MaterialTheme.colorScheme.error)
            "" -> Unit
            else -> Text(call.status, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1)
        }
        if (duration != null) Text(duration, style = MaterialTheme.typography.labelSmall.merge(DysonMono), color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1)
    }
}

/** A clip for the clipboard that keyboards and clipboard previews must not show (API 33+). */
internal fun sensitiveClip(label: String, text: String): ClipEntry {
    val clip = ClipData.newPlainText(label, text)
    if (android.os.Build.VERSION.SDK_INT >= 33) {
        clip.description.extras = PersistableBundle().apply { putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true) }
    }
    return ClipEntry(clip)
}

/** S6.d9b: the expanded body of a row. [detail] null/Loading shows a spinner; Unavailable keeps the previews and says so. */
@Composable
internal fun ToolCallDetail(call: ToolCallDto, detail: DetailState?, modifier: Modifier = Modifier, onCopied: () -> Unit = {}) {
    Column(
        modifier.fillMaxWidth().padding(start = 12.dp, end = 12.dp, bottom = 8.dp).testTag("S6.d9b"),
        verticalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        val loaded = (detail as? DetailState.Loaded)?.dto
        when {
            call.redacted || loaded?.redacted == true -> Note(stringResource(R.string.tool_redacted))
            detail is DetailState.Loaded -> {
                val d = detail.dto
                val argsText = d.argumentsError?.takeIf { it.isNotBlank() } ?: detail.prettyArgs
                if (argsText.isNotBlank()) {
                    ToolBlock(stringResource(R.string.tool_args), argsText, stringResource(R.string.tool_copy_args), d.argumentsTruncated, MaterialTheme.colorScheme.onSurface, onCopied)
                }
                d.result?.let {
                    ToolBlock(
                        stringResource(R.string.tool_result), it, stringResource(R.string.tool_copy_result), d.resultTruncated,
                        if (call.isError) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurface, onCopied,
                    )
                }
            }
            else -> {
                if (detail is DetailState.Unavailable) Note(stringResource(R.string.tool_detail_unavailable)) else ToolSpinner()
                call.resultPreview?.takeIf { it.isNotBlank() }?.let {
                    Text(it, style = MaterialTheme.typography.bodySmall.merge(DysonMono), color = if (call.isError) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 3, overflow = TextOverflow.Ellipsis)
                }
            }
        }
    }
}

@Composable
private fun Note(text: String) = Text(text, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)

/** A titled monospace block: selectable, horizontally scrollable, at most about 400 dp tall with its own vertical scroll, and a copy button. */
@Composable
private fun ToolBlock(title: String, text: String, copyLabel: String, truncated: Boolean, color: Color, onCopied: () -> Unit) {
    val clipboard = LocalClipboard.current
    val scope = rememberCoroutineScope()
    Column {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            Text(title, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.weight(1f))
            TextButton(onClick = {
                scope.launch {
                    clipboard.setClipEntry(sensitiveClip(title, text))
                    onCopied()
                }
            }) { Text(copyLabel) }
        }
        Box(
            Modifier.fillMaxWidth().heightIn(max = 400.dp)
                .background(MaterialTheme.colorScheme.surfaceContainerHigh, MaterialTheme.shapes.small)
                .verticalScroll(rememberScrollState()),
        ) {
            // ponytail: one Text for up to 64K characters; ceiling: slow layout on a huge unbroken line. Upgrade path: chunked lines.
            SelectionContainer {
                Text(
                    text, style = MaterialTheme.typography.bodySmall.merge(DysonMono), color = color, softWrap = false,
                    modifier = Modifier.horizontalScroll(rememberScrollState()).padding(8.dp),
                )
            }
        }
        if (truncated) Note(stringResource(R.string.tool_truncated))
    }
}

/** S6.d9i: the assistant's words before or between tool rounds, muted and leading-aligned. */
@Composable
internal fun InterimText(text: String, modifier: Modifier = Modifier) {
    CompositionLocalProvider(LocalContentColor provides MaterialTheme.colorScheme.onSurfaceVariant) {
        Box(modifier.fillMaxWidth().alpha(0.75f).padding(horizontal = 12.dp, vertical = 4.dp).testTag("S6.d9i")) {
            LocalMarkdownRenderer.current(text, Modifier)
        }
    }
}

/** S6.d9h: "{1} tool calls" (+ "{1} earlier tool calls not shown"); a toggle when [toggleable]. */
@Composable
internal fun ToolLogHeader(count: Int, omitted: Int, expanded: Boolean, toggleable: Boolean, onToggle: () -> Unit, modifier: Modifier = Modifier) {
    val parts = buildList {
        if (count > 0) add(stringResource(R.string.conv_tool_calls, count))
        if (omitted > 0) add(stringResource(R.string.tool_calls_omitted, omitted))
    }
    val action = stringResource(if (expanded) R.string.tool_collapse else R.string.tool_expand)
    Row(
        modifier
            .fillMaxWidth()
            .heightIn(min = 48.dp)
            .then(if (toggleable) Modifier.clickable(onClickLabel = action, role = Role.Button, onClick = onToggle) else Modifier)
            .padding(horizontal = 12.dp)
            .testTag("S6.d9h"),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Text(parts.joinToString(" · "), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, modifier = Modifier.weight(1f))
        if (toggleable) {
            Icon(if (expanded) Icons.Rounded.KeyboardArrowDown else Icons.Rounded.KeyboardArrowRight, contentDescription = null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}
