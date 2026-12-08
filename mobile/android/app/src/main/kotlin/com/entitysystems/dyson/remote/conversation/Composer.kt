package com.entitysystems.dyson.remote.conversation

import android.net.Uri
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.Send
import androidx.compose.material.icons.rounded.Add
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material3.FilledIconButton
import androidx.compose.material3.FilledTonalIconButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedIconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R

/** Show the character counter from here on. */
internal const val CHAR_COUNT_FROM = 19_000

/** Visible lines of the field: it starts at [COMPOSER_MIN_LINES] and grows to [COMPOSER_MAX_LINES], then scrolls. */
internal const val COMPOSER_MIN_LINES = 2
internal const val COMPOSER_MAX_LINES = 6

/**
 * S6.f: stateless. Rows: attachment thumbnails (when any), then attach button, multi-line field and one trailing
 * Send/Stop slot, then the model button (when the session can switch models). Enter inserts a newline; only the Send
 * button submits. The slot shows Stop when busy with nothing to send, else Send.
 * [sendTonal] is the primary-action rule: an open question card is on screen, so it owns the filled style.
 * [sendEnabled] is false while not connected (or while the feed is loading).
 */
@Composable
fun Composer(
    text: String,
    onTextChange: (String) -> Unit,
    busy: Boolean,
    sendEnabled: Boolean,
    sendTonal: Boolean,
    showSendError: Boolean,
    onSend: () -> Unit,
    onStop: () -> Unit,
    modifier: Modifier = Modifier,
    fieldEnabled: Boolean = true,
    attachments: List<PreparedImage> = emptyList(),
    attachError: Boolean = false,
    onAttach: (List<Uri>) -> Unit = {},
    onRemoveImage: (String) -> Unit = {},
    model: ModelUiState = ModelUiState(),
    onModelClick: () -> Unit = {},
) {
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.PickMultipleVisualMedia(MAX_IMAGES)) { uris ->
        if (uris.isNotEmpty()) onAttach(uris)
    }
    Surface(
        modifier.fillMaxWidth().imePadding().testTag("S6.f"),
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        shape = RoundedCornerShape(topStart = 24.dp, topEnd = 24.dp),
    ) {
        Column(Modifier.padding(horizontal = 8.dp, vertical = 8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            if (attachments.isNotEmpty()) {
                Row(
                    Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = 4.dp).testTag("S6.f.thumbs"),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    attachments.forEachIndexed { i, img -> Thumbnail(img, i + 1) { onRemoveImage(img.id) } }
                }
            }
            Row(horizontalArrangement = Arrangement.spacedBy(4.dp), verticalAlignment = Alignment.Bottom) {
                IconButton(
                    onClick = { picker.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)) },
                    enabled = fieldEnabled && attachments.size < MAX_IMAGES,
                    modifier = Modifier.size(48.dp).testTag("S6.f.attach"),
                ) {
                    Icon(Icons.Rounded.Add, contentDescription = stringResource(R.string.conv_attach))
                }
                OutlinedTextField(
                    value = text,
                    onValueChange = { onTextChange(it.take(MAX_MESSAGE_CHARS)) },
                    enabled = fieldEnabled,
                    placeholder = { Text(stringResource(R.string.conv_composer_hint)) },
                    minLines = COMPOSER_MIN_LINES,
                    maxLines = COMPOSER_MAX_LINES,
                    // Enter is a newline; there is no IME send action.
                    keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Sentences, imeAction = ImeAction.Default),
                    shape = RoundedCornerShape(20.dp),
                    modifier = Modifier.weight(1f).testTag("S6.f.field"),
                    supportingText = when {
                        showSendError -> {
                            { Text(stringResource(R.string.conv_send_failed), color = MaterialTheme.colorScheme.error) }
                        }
                        attachError -> {
                            { Text(stringResource(R.string.conv_attach_failed), color = MaterialTheme.colorScheme.error) }
                        }
                        text.length >= CHAR_COUNT_FROM -> {
                            { Text(stringResource(R.string.conv_char_count, text.length, MAX_MESSAGE_CHARS)) }
                        }
                        else -> null
                    },
                )
                val canSend = text.isNotBlank() || attachments.isNotEmpty()
                if (busy && !canSend) {
                    OutlinedIconButton(onClick = onStop, modifier = Modifier.size(48.dp).testTag("S6.f.stop")) {
                        Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.conv_stop))
                    }
                } else {
                    val enabled = canSend && sendEnabled
                    val icon = @Composable { Icon(Icons.AutoMirrored.Rounded.Send, contentDescription = stringResource(R.string.conv_send)) }
                    if (sendTonal) FilledTonalIconButton(onClick = onSend, enabled = enabled, modifier = Modifier.size(48.dp).testTag("S6.f.send"), content = { icon() })
                    else FilledIconButton(onClick = onSend, enabled = enabled, modifier = Modifier.size(48.dp).testTag("S6.f.send"), content = { icon() })
                }
            }
            val current = model.current
            if (model.supported && current != null) {
                TextButton(onClick = onModelClick, modifier = Modifier.heightIn(min = 48.dp).testTag("S6.f.model")) {
                    Text(modelButtonText(current), maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.padding(end = 4.dp))
                    Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = null)
                }
            }
        }
    }
}

@Composable
private fun Thumbnail(img: PreparedImage, index: Int, onRemove: () -> Unit) {
    Box(Modifier.size(72.dp)) {
        val shape = RoundedCornerShape(12.dp)
        val thumb = img.thumb
        if (thumb != null) {
            Image(
                thumb.asImageBitmap(),
                contentDescription = stringResource(R.string.conv_attach_image, index),
                contentScale = ContentScale.Crop,
                modifier = Modifier.align(Alignment.BottomStart).size(64.dp).clip(shape),
            )
        } else {
            Box(Modifier.align(Alignment.BottomStart).size(64.dp).clip(shape).background(MaterialTheme.colorScheme.surfaceContainerHighest).fillMaxSize())
        }
        IconButton(onClick = onRemove, modifier = Modifier.align(Alignment.TopEnd).size(48.dp).testTag("S6.f.remove")) {
            Surface(shape = CircleShape, color = MaterialTheme.colorScheme.surfaceContainerHighest, modifier = Modifier.size(24.dp)) {
                Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.conv_attach_remove, index), modifier = Modifier.padding(4.dp))
            }
        }
    }
}
