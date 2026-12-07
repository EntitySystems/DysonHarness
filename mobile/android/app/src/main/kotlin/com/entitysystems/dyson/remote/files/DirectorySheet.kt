package com.entitysystems.dyson.remote.files

import android.text.format.Formatter
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.WorkDirectoryEntryDto
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.ErrorRow

/**
 * S13.dir: a bottom sheet over the work directory's folders. Breadcrumb, a parent row, then the entries in server order (folders first) with
 * size and date. A folder row navigates, a file row opens the viewer (S13). The footer Open in Explorer is PC-only.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun DirectorySheet(
    state: DirectoryState,
    onNavigate: (String) -> Unit,
    onOpenFile: (String) -> Unit,
    onRetry: () -> Unit,
    onClose: () -> Unit,
) {
    ModalBottomSheet(onDismissRequest = onClose, sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
        Column(Modifier.fillMaxWidth().testTag("S13.dir")) {
            Breadcrumb(state.path, onNavigate)
            when (val l = state.listing) {
                FilesLoad.Loading -> Box(Modifier.fillMaxWidth().heightIn(min = 160.dp)) { CenteredLoading() }
                is FilesLoad.Failed -> ErrorRow(filesErrorText(l.error), onRetry)
                is FilesLoad.Ready -> {
                    val listing = l.value
                    LazyColumn(Modifier.weight(1f, fill = false)) {
                        if (listing.parent != null) {
                            item(key = "..") {
                                DirRow("..", null, null, onClick = { onNavigate(listing.parent) }, tag = "S13.dir.parent")
                            }
                        }
                        items(listing.entries, key = { it.relativePath }) { e -> EntryRow(e, onNavigate, onOpenFile) }
                        if (listing.entries.isEmpty()) {
                            item(key = "\u0000empty") {
                                Text(
                                    stringResource(R.string.dir_empty),
                                    style = MaterialTheme.typography.bodyMedium,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.padding(16.dp).testTag("S13.dir.empty"),
                                )
                            }
                        }
                        if (listing.truncated) {
                            item(key = "\u0000truncated") {
                                Text(
                                    stringResource(R.string.dir_truncated),
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    modifier = Modifier.padding(16.dp).testTag("S13.dir.truncated"),
                                )
                            }
                        }
                    }
                }
            }
            Box(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp)) {
                PcOnlyButton(stringResource(R.string.open_in_explorer), Modifier.testTag("S13.dir.explorer"))
            }
        }
    }
}

/** "/" (the work root) then one button per path segment; each navigates to that folder. */
@Composable
private fun Breadcrumb(path: String, onNavigate: (String) -> Unit) {
    val segments = path.split('/').filter { it.isNotEmpty() }
    Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(horizontal = 8.dp).testTag("S13.dir.crumbs"), verticalAlignment = Alignment.CenterVertically) {
        TextButton(onClick = { onNavigate("") }) { Text("/") }
        segments.forEachIndexed { i, segment ->
            TextButton(onClick = { onNavigate(segments.take(i + 1).joinToString("/")) }) { Text(segment, maxLines = 1) }
            if (i < segments.lastIndex) Text("/", color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
}

@Composable
private fun EntryRow(e: WorkDirectoryEntryDto, onNavigate: (String) -> Unit, onOpenFile: (String) -> Unit) {
    val context = LocalContext.current
    DirRow(
        name = if (e.isDirectory) e.name + "/" else e.name,
        size = if (!e.isDirectory) e.size?.let { Formatter.formatShortFileSize(context, it) } else null,
        date = e.modifiedUtc?.take(10),
        onClick = { if (e.isDirectory) onNavigate(e.relativePath) else onOpenFile(e.relativePath) },
        tag = if (e.isDirectory) "S13.dir.folder" else "S13.dir.file",
    )
}

@Composable
private fun DirRow(name: String, size: String?, date: String?, onClick: () -> Unit, tag: String) {
    Row(
        Modifier
            .fillMaxWidth()
            .heightIn(min = 48.dp)
            .clickable(role = Role.Button, onClick = onClick)
            .padding(horizontal = 16.dp, vertical = 8.dp)
            .testTag(tag),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text(name, style = MaterialTheme.typography.bodyLarge, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
        val meta = listOfNotNull(size, date).joinToString(" · ")
        if (meta.isNotEmpty()) Text(meta, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}
