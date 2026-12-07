package com.entitysystems.dyson.remote.files

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.conversation.LocalMarkdownRenderer
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.ErrorRow

/** S13.scratch: a bottom sheet with the scratch file's title (`scratch_title` when blank) and its markdown body. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ScratchSheet(state: ScratchState, onRetry: () -> Unit, onClose: () -> Unit) {
    val loaded = (state.scratch as? FilesLoad.Ready)?.value
    ModalBottomSheet(onDismissRequest = onClose, sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
        Column(Modifier.fillMaxWidth().testTag("S13.scratch")) {
            Text(
                loaded?.title?.ifBlank { null } ?: stringResource(R.string.scratch_title),
                style = MaterialTheme.typography.titleMedium,
                modifier = Modifier.padding(horizontal = 16.dp).semantics { heading() }.testTag("S13.scratch.title"),
            )
            when (val s = state.scratch) {
                FilesLoad.Loading -> Box(Modifier.fillMaxWidth().heightIn(min = 160.dp)) { CenteredLoading() }
                is FilesLoad.Failed -> ErrorRow(filesErrorText(s.error), onRetry)
                is FilesLoad.Ready -> Box(Modifier.fillMaxWidth().weight(1f, fill = false).verticalScroll(rememberScrollState()).padding(16.dp)) {
                    LocalMarkdownRenderer.current(s.value.markdown, Modifier)
                }
            }
        }
    }
}
