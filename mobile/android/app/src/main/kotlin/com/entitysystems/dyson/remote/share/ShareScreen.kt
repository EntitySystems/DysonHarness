package com.entitysystems.dyson.remote.share

import android.text.format.Formatter
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.Share
import androidx.compose.material3.Button
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.ListItem
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.conversation.MAX_MESSAGE_CHARS
import com.entitysystems.dyson.remote.hub.toBanner
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.ConnectionBanner
import com.entitysystems.dyson.remote.ui.common.EmptyState
import com.entitysystems.dyson.remote.ui.common.ErrorRow

@Composable
private fun errorText(e: ShareError): String = when (e.kind) {
    ShareErrorKind.Offline -> stringResource(R.string.share_error_offline)
    ShareErrorKind.Unpaired -> stringResource(R.string.share_error_unpaired)
    ShareErrorKind.Identity -> stringResource(R.string.share_error_identity)
    ShareErrorKind.UpdateDesktop -> stringResource(R.string.share_error_update_desktop)
    ShareErrorKind.UpdateApp -> stringResource(R.string.share_error_update_app)
    ShareErrorKind.TooLarge -> stringResource(R.string.share_error_too_large)
    ShareErrorKind.TooMany -> stringResource(R.string.share_error_too_many)
    ShareErrorKind.BadFile -> stringResource(R.string.share_error_bad_file)
    ShareErrorKind.Server -> stringResource(R.string.common_server_error)
    ShareErrorKind.Desktop -> e.message?.takeIf { it.isNotBlank() } ?: stringResource(R.string.common_server_error)
}

/** A labelled dropdown: the current [selected] text on an outlined button, [options] as menu items. */
@Composable
private fun Picker(label: String, selected: String, options: List<Pair<String, String>>, enabled: Boolean, onPick: (String) -> Unit, tag: String) {
    var open by remember { mutableStateOf(false) }
    Column(Modifier.fillMaxWidth()) {
        Text(label, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Box {
            OutlinedButton(onClick = { open = true }, enabled = enabled, modifier = Modifier.fillMaxWidth().testTag(tag)) {
                Text(selected, maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f))
            }
            DropdownMenu(expanded = open, onDismissRequest = { open = false }) {
                options.forEach { (id, name) ->
                    DropdownMenuItem(text = { Text(name, maxLines = 1, overflow = TextOverflow.Ellipsis) }, onClick = { open = false; onPick(id) })
                }
            }
        }
    }
}

/**
 * S-SHARE (plan 465): stateless. Host picker (2 or more hosts), work directory picker, prefilled message, attachment list with a remove
 * button per row, Send with progress, inline error with Retry (the text is kept). [onOpenApp] is the "not paired" button.
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ShareScreen(
    state: ShareUiState,
    onHost: (String) -> Unit,
    onDir: (String) -> Unit,
    onText: (String) -> Unit,
    onRemove: (String) -> Unit,
    onSend: () -> Unit,
    onRetryDirs: () -> Unit,
    onRetryNow: () -> Unit,
    onCancel: () -> Unit,
    onOpenApp: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val context = LocalContext.current
    Scaffold(
        modifier = modifier.testTag("S14"),
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.share_to_dyson)) },
                navigationIcon = {
                    IconButton(onClick = onCancel, modifier = Modifier.testTag("S14.a")) {
                        Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.common_cancel))
                    }
                },
            )
        },
    ) { padding ->
        when (state.phase) {
            SharePhase.Loading -> Box(Modifier.padding(padding)) { CenteredLoading() }
            SharePhase.NotPaired -> Box(Modifier.padding(padding).testTag("S14.b")) {
                EmptyState(
                    title = stringResource(R.string.share_not_paired_title),
                    body = "",
                    icon = Icons.Rounded.Share,
                    actionLabel = stringResource(R.string.share_not_paired_open),
                    onAction = onOpenApp,
                )
            }
            else -> Column(Modifier.padding(padding).fillMaxSize().imePadding()) {
                val host = state.hosts.firstOrNull { it.id == state.hostId }
                ConnectionBanner(state.conn.toBanner(host?.name.orEmpty()), onRetryNow)
                val error = state.error ?: state.blocked
                Column(Modifier.weight(1f).verticalScroll(rememberScrollState()).padding(horizontal = 16.dp, vertical = 8.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    if (error != null) ErrorRow(errorText(error), onSend, Modifier.padding(horizontal = 0.dp))
                    if (state.hosts.size > 1) {
                        Picker(
                            stringResource(R.string.share_desktop), host?.name.orEmpty(),
                            state.hosts.map { it.id to it.name }, !state.uploading, onHost, "S14.c",
                        )
                    }
                    when {
                        state.dirsError -> ErrorRow(stringResource(R.string.common_server_error), onRetryDirs)
                        state.dirsLoading -> Text(stringResource(R.string.common_loading), color = MaterialTheme.colorScheme.onSurfaceVariant)
                        else -> Picker(
                            stringResource(R.string.share_work_dir), state.dirs.firstOrNull { it.id == state.dirId }?.name.orEmpty(),
                            state.dirs.map { it.id to it.name }, !state.uploading, onDir, "S14.d",
                        )
                    }
                    OutlinedTextField(
                        value = state.text,
                        onValueChange = onText,
                        enabled = !state.uploading,
                        label = { Text(stringResource(R.string.share_message)) },
                        minLines = 3,
                        maxLines = 10,
                        isError = state.textTooLong,
                        supportingText = { Text(stringResource(R.string.conv_char_count, state.text.length, MAX_MESSAGE_CHARS)) },
                        modifier = Modifier.fillMaxWidth().testTag("S14.e"),
                    )
                    if (state.items.isNotEmpty()) {
                        Text(stringResource(R.string.share_attachments), style = MaterialTheme.typography.titleSmall)
                        state.items.forEachIndexed { index, item ->
                            val size = Formatter.formatShortFileSize(context, item.size)
                            val issue = state.issueOf(index)
                            val issueText = when (issue) {
                                ShareIssue.TooLarge -> stringResource(R.string.share_too_large)
                                ShareIssue.OverCount -> stringResource(R.string.share_over_count)
                                ShareIssue.Unreadable -> stringResource(R.string.share_unreadable)
                                ShareIssue.Empty -> stringResource(R.string.share_issue_empty)
                                null -> null
                            }
                            val remove = stringResource(R.string.share_attachment_remove, item.name, size)
                            ListItem(
                                modifier = Modifier.testTag("S14.f"),
                                leadingContent = { Icon(Icons.Rounded.Share, contentDescription = null) },
                                headlineContent = { Text(item.name, maxLines = 1, overflow = TextOverflow.MiddleEllipsis) },
                                supportingContent = {
                                    Text(
                                        if (issueText != null) "$size · $issueText" else size,
                                        color = if (issueText != null) MaterialTheme.colorScheme.error else MaterialTheme.colorScheme.onSurfaceVariant,
                                    )
                                },
                                trailingContent = {
                                    IconButton(onClick = { onRemove(item.id) }, enabled = !state.uploading, modifier = Modifier.testTag("S14.f.remove")) {
                                        Icon(Icons.Rounded.Close, contentDescription = remove)
                                    }
                                },
                            )
                        }
                    }
                }
                Column(Modifier.fillMaxWidth().padding(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (state.uploading) {
                        val label = if (state.items.isEmpty()) stringResource(R.string.share_sending)
                        else stringResource(R.string.share_uploading, (state.uploadIndex + 1).coerceAtMost(state.items.size), state.items.size)
                        Text(label, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.semantics { contentDescription = label })
                        LinearProgressIndicator(progress = { state.overallProgress }, modifier = Modifier.fillMaxWidth().clearAndSetSemantics {}.testTag("S14.g.progress"))
                    }
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End, verticalAlignment = Alignment.CenterVertically) {
                        Button(onClick = onSend, enabled = state.canSend, modifier = Modifier.testTag("S14.g")) { Text(stringResource(R.string.conv_send)) }
                    }
                }
            }
        }
    }
}
