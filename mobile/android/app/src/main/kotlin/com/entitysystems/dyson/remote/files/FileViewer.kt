package com.entitysystems.dyson.remote.files

import android.content.ClipData
import android.graphics.Bitmap
import android.text.format.Formatter
import android.widget.Toast
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.ClipEntry
import androidx.compose.ui.platform.LocalClipboard
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.conversation.LocalMarkdownRenderer
import com.entitysystems.dyson.remote.conversation.ZoomableImageContent
import com.entitysystems.dyson.remote.conversation.rememberLoadedImage
import com.entitysystems.dyson.remote.protocol.WorkFileDto
import com.entitysystems.dyson.remote.ui.common.CenteredLoading
import com.entitysystems.dyson.remote.ui.common.ErrorRow
import kotlinx.coroutines.launch

/**
 * Renders whichever of the file viewer (S13), directory sheet (S13.dir) and scratch sheet (S13.scratch) the [vm] has open. The conversation
 * route calls `vm.open(route)` for a phone action and places this once. [media] draws `audio` / `video` files (the streaming player plugs in
 * here); the default is the info card.
 */
@Composable
fun FilesHost(vm: FilesViewModel, media: @Composable (WorkFileDto) -> Unit = { FileInfoCard(it) }) {
    val state by vm.state.collectAsState()
    state.directory?.let { DirectorySheet(it, { dir -> vm.navigate(dir) }, { path -> vm.openFile(path) }, { vm.retryDirectory() }, { vm.closeDirectory() }) }
    state.scratch?.let { ScratchSheet(it, { vm.retryScratch() }, { vm.closeScratch() }) }
    state.file?.let { FileViewer(it, { vm.closeFile() }, { vm.retryFile() }, { file -> vm.loadImage(file) }, media) }
}

/** S13: the full-screen viewer. Back, the close button or an outside tap dismisses it. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
fun FileViewer(
    state: FileViewerState,
    onClose: () -> Unit,
    onRetry: () -> Unit,
    loadImage: suspend (WorkFileDto) -> Bitmap?,
    media: @Composable (WorkFileDto) -> Unit = { FileInfoCard(it) },
) {
    var showSource by rememberSaveable(state.path) { mutableStateOf(false) }
    val file = (state.file as? FilesLoad.Ready)?.value
    Dialog(onDismissRequest = onClose, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
        Surface(Modifier.fillMaxSize().testTag("S13")) {
            Column(Modifier.fillMaxSize()) {
                ViewerHeader(state.path, file, showSource, { showSource = !showSource }, onClose)
                Box(Modifier.weight(1f).fillMaxWidth()) {
                    when (val f = state.file) {
                        FilesLoad.Loading -> CenteredLoading()
                        is FilesLoad.Failed -> ErrorRow(filesErrorText(f.error), onRetry)
                        is FilesLoad.Ready -> FileBody(f.value, showSource, loadImage, media)
                    }
                }
            }
        }
    }
}

private fun isTextKind(file: WorkFileDto?) = file != null && file.text != null && (file.kind == "text" || file.kind == "markdown")

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun ViewerHeader(path: String, file: WorkFileDto?, showSource: Boolean, onToggleSource: () -> Unit, onClose: () -> Unit) {
    val context = LocalContext.current
    val clipboard = LocalClipboard.current
    val scope = rememberCoroutineScope()
    val name = file?.fileName?.ifBlank { null } ?: path.substringAfterLast('/')
    val copied = stringResource(R.string.file_copied)
    Column(Modifier.fillMaxWidth().statusBarsPadding().testTag("S13.a")) {
        Row(Modifier.fillMaxWidth().padding(start = 16.dp, end = 4.dp, top = 4.dp), verticalAlignment = Alignment.CenterVertically) {
            Column(Modifier.weight(1f)) {
                Text(
                    name,
                    style = MaterialTheme.typography.titleMedium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.semantics { heading() }.testTag("S13.name"),
                )
                Text(
                    path,
                    style = MaterialTheme.typography.labelMedium,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.testTag("S13.path"),
                )
                if (file != null) {
                    Text(
                        Formatter.formatShortFileSize(context, file.size),
                        style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        modifier = Modifier.testTag("S13.size"),
                    )
                }
            }
            IconButton(onClick = onClose, modifier = Modifier.testTag("S13.close")) {
                Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.common_close))
            }
        }
        FlowRow(
            Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            PcOnlyButton(stringResource(R.string.open_on_pc), Modifier.testTag("S13.pc"))
            if (file != null && isTextKind(file)) {
                TextButton(
                    onClick = {
                        scope.launch {
                            clipboard.setClipEntry(ClipEntry(ClipData.newPlainText(name, file.text.orEmpty())))
                            Toast.makeText(context, copied, Toast.LENGTH_SHORT).show()
                        }
                    },
                    modifier = Modifier.testTag("S13.copy"),
                ) { Text(stringResource(R.string.file_copy)) }
            }
            if (file != null && file.kind == "markdown" && file.text != null) {
                TextButton(onClick = onToggleSource, modifier = Modifier.testTag("S13.toggle")) {
                    Text(stringResource(if (showSource) R.string.file_show_rendered else R.string.file_show_source))
                }
            }
        }
    }
}

/** S13.b: the body by `kind`. An unknown kind, and every kind the phone cannot show, is the info card. */
@Composable
private fun FileBody(file: WorkFileDto, showSource: Boolean, loadImage: suspend (WorkFileDto) -> Bitmap?, media: @Composable (WorkFileDto) -> Unit) {
    when (file.kind) {
        "text" -> TextFileView(file.text.orEmpty(), file.lineCount, file.textTruncated)
        "markdown" ->
            if (showSource) {
                TextFileView(file.text.orEmpty(), file.lineCount, file.textTruncated)
            } else {
                Column(Modifier.fillMaxSize().testTag("S13.markdown")) {
                    if (file.textTruncated) TruncatedBanner()
                    Box(Modifier.weight(1f).fillMaxWidth().verticalScroll(rememberScrollState()).padding(16.dp)) {
                        LocalMarkdownRenderer.current(file.text.orEmpty(), Modifier)
                    }
                }
            }
        "image" ->
            if (file.mediaToken == null || file.etag == null) {
                FileInfoCard(file)
            } else {
                Box(Modifier.fillMaxSize().background(Color.Black)) {
                    val load = rememberLoadedImage(file.relativePath + "|" + file.etag) { loadImage(file) }
                    ZoomableImageContent(load, file.fileName, stringResource(R.string.media_error), onTap = {}, imageTag = "S13.image")
                }
            }
        "audio", "video" -> media(file)
        "tooLarge" -> FileInfoCard(file, stringResource(R.string.file_too_large))
        else -> FileInfoCard(file)
    }
}

/**
 * S13.b info card: PC icon, an optional [title] (e.g. "Can't play on phone"), the file name, "size · type" and the disabled Open on PC.
 * Used for zip, pdf, binary, tooLarge and unknown kinds, and by the media slice for unplayable audio/video.
 */
@Composable
internal fun FileInfoCard(file: WorkFileDto, title: String? = null, modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val name = file.fileName.ifBlank { file.relativePath.substringAfterLast('/') }
    val type = file.contentType?.ifBlank { null } ?: file.kind
    Column(
        modifier.fillMaxSize().padding(24.dp).testTag("S13.info"),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(12.dp, Alignment.CenterVertically),
    ) {
        PcIcon(Modifier.testTag("S13.info.pc"))
        if (title != null) Text(title, style = MaterialTheme.typography.titleMedium, textAlign = TextAlign.Center, modifier = Modifier.testTag("S13.info.title"))
        Text(name, style = MaterialTheme.typography.bodyLarge, textAlign = TextAlign.Center, modifier = Modifier.testTag("S13.info.name"))
        Text(
            stringResource(R.string.file_info_size_type, Formatter.formatShortFileSize(context, file.size), type),
            style = MaterialTheme.typography.bodyMedium,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            textAlign = TextAlign.Center,
            modifier = Modifier.testTag("S13.info.meta"),
        )
        PcOnlyButton(stringResource(R.string.open_on_pc), Modifier.testTag("S13.info.pcbutton"))
    }
}

/** S0.b text: `feature_unavailable` for an old desktop, "No network connection" offline, else the server's error text (e.g. `file_not_found`). */
@Composable
internal fun filesErrorText(error: FilesError): String = when (error.kind) {
    FilesError.Kind.Unavailable -> stringResource(R.string.feature_unavailable)
    FilesError.Kind.Offline -> stringResource(R.string.banner_offline)
    FilesError.Kind.Server -> error.detail.ifBlank { stringResource(R.string.media_error) }
}
