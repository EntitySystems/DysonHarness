package com.entitysystems.dyson.remote.files

import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.selection.DisableSelection
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.ui.theme.DysonMono

/**
 * S13.b text: a [LazyColumn] of lines with a line-number gutter (width from the larger of [lineCount] and the lines held), monospace,
 * one shared horizontal scroll, selectable (the gutter is not). No syntax highlighting.
 * ponytail: the shared horizontal extent is the widest line currently composed, not the widest line of the file.
 */
@Composable
internal fun TextFileView(text: String, lineCount: Int?, truncated: Boolean, modifier: Modifier = Modifier) {
    val lines = remember(text) {
        text.split('\n').let { if (it.size > 1 && it.last().isEmpty()) it.dropLast(1) else it }.map { it.removeSuffix("\r") }
    }
    val digits = maxOf(lineCount ?: 0, lines.size).toString().length
    val style = MaterialTheme.typography.bodySmall.merge(DysonMono)
    val gutterColor = MaterialTheme.colorScheme.onSurfaceVariant
    val hScroll = rememberScrollState()
    Column(modifier.fillMaxSize().testTag("S13.text")) {
        if (truncated) TruncatedBanner()
        SelectionContainer(Modifier.weight(1f)) {
            LazyColumn(Modifier.fillMaxSize().horizontalScroll(hScroll), contentPadding = PaddingValues(vertical = 8.dp)) {
                itemsIndexed(lines) { index, line ->
                    Row(Modifier.padding(horizontal = 8.dp)) {
                        DisableSelection {
                            Text(
                                (index + 1).toString().padStart(digits),
                                style = style,
                                color = gutterColor,
                                modifier = Modifier.padding(end = 12.dp).testTag("S13.text.gutter"),
                            )
                        }
                        Text(line.ifEmpty { " " }, style = style, softWrap = false)
                    }
                }
            }
        }
    }
}

/** `file_truncated` with the PC icon: the rest of the file is only on the PC. */
@Composable
internal fun TruncatedBanner(modifier: Modifier = Modifier) {
    Row(
        modifier
            .fillMaxWidth()
            .background(MaterialTheme.colorScheme.surfaceContainerHigh)
            .padding(horizontal = 12.dp, vertical = 8.dp)
            .semantics(mergeDescendants = true) {}
            .testTag("S13.truncated"),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        PcIcon()
        Text(stringResource(R.string.file_truncated), style = MaterialTheme.typography.bodySmall)
    }
}
