package com.entitysystems.dyson.remote.conversation

import android.net.Uri
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.exclude
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.ime
import androidx.compose.foundation.layout.navigationBars
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.material3.LocalContentColor
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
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
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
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
internal const val COMPOSER_MIN_LINES = 1
internal const val COMPOSER_MAX_LINES = 6

/** The composer's 48 dp touch rows: the pill's buttons, and the model line whose text starts where the field's text starts. */
private val TOUCH = 48.dp

/**
 * S6.f: stateless. Top to bottom: attachment thumbnails (when any), the model line (when the session can switch models; its text
 * lines up with the field's text), then one rounded pill holding the attach button, a borderless multi-line field and one trailing
 * Send/Stop slot (the buttons sit on the bottom row when the field grows). A send error / attach error / char count shows under the
 * pill. Enter inserts a newline; only the Send button submits. The slot shows Stop when busy with nothing to send, else Send.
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
    // The Scaffold above already pads the navigation bar; the IME inset includes it, so take it out once (no double gap over the gesture bar).
    Surface(
        modifier.fillMaxWidth().windowInsetsPadding(WindowInsets.ime.exclude(WindowInsets.navigationBars)).testTag("S6.f"),
        color = MaterialTheme.colorScheme.surfaceContainerLow,
        shape = RoundedCornerShape(topStart = 24.dp, topEnd = 24.dp),
    ) {
        Column(Modifier.padding(start = 12.dp, end = 12.dp, bottom = 8.dp)) {
            if (attachments.isNotEmpty()) {
                Row(
                    Modifier.horizontalScroll(rememberScrollState()).padding(top = 8.dp).testTag("S6.f.thumbs"),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    attachments.forEachIndexed { i, img -> Thumbnail(img, i + 1) { onRemoveImage(img.id) } }
                }
            }
            val current = model.current
            if (model.supported && current != null) {
                // Quiet text row above the pill; its start padding equals the attach button's width, so it lines up with the field text.
                Row(
                    Modifier.padding(start = TOUCH).heightIn(min = TOUCH).clip(RoundedCornerShape(12.dp))
                        .clickable(role = Role.Button, onClick = onModelClick).testTag("S6.f.model"),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        modelButtonText(current), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f, fill = false),
                    )
                    Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = null, Modifier.size(18.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            } else {
                Spacer(Modifier.height(8.dp))
            }
            var focused by remember { mutableStateOf(false) }
            // One pill: the focus ring is always 1 dp (transparent when idle) so focusing never shifts the layout.
            Row(
                Modifier.fillMaxWidth().clip(RoundedCornerShape(24.dp)).background(MaterialTheme.colorScheme.surfaceContainerHigh)
                    .border(1.dp, if (focused) MaterialTheme.colorScheme.primary.copy(alpha = 0.6f) else Color.Transparent, RoundedCornerShape(24.dp)),
                verticalAlignment = Alignment.Bottom,
            ) {
                IconButton(
                    onClick = { picker.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)) },
                    enabled = fieldEnabled && attachments.size < MAX_IMAGES,
                    modifier = Modifier.size(TOUCH).testTag("S6.f.attach"),
                ) {
                    Icon(Icons.Rounded.Add, contentDescription = stringResource(R.string.conv_attach), tint = LocalContentColor.current)
                }
                val hint = stringResource(R.string.conv_composer_hint)
                val fieldColor = MaterialTheme.colorScheme.onSurface.copy(alpha = if (fieldEnabled) 1f else 0.38f)
                BasicTextField(
                    value = text,
                    onValueChange = { onTextChange(it.take(MAX_MESSAGE_CHARS)) },
                    enabled = fieldEnabled,
                    textStyle = MaterialTheme.typography.bodyLarge.copy(color = fieldColor),
                    cursorBrush = SolidColor(MaterialTheme.colorScheme.primary),
                    minLines = COMPOSER_MIN_LINES,
                    maxLines = COMPOSER_MAX_LINES,
                    // Enter is a newline; there is no IME send action.
                    keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Sentences, imeAction = ImeAction.Default),
                    // The hint is drawn by the decoration box, so TalkBack gets it as the field's label while the field is empty.
                    modifier = Modifier.weight(1f).onFocusChanged { focused = it.isFocused }.semantics { if (text.isEmpty()) contentDescription = hint }.testTag("S6.f.field"),
                    decorationBox = { inner ->
                        // 12 dp above and below one 24 sp line = the 48 dp row of the buttons beside it.
                        Box(Modifier.padding(vertical = 12.dp)) {
                            if (text.isEmpty()) Text(hint, style = MaterialTheme.typography.bodyLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            inner()
                        }
                    },
                )
                val canSend = text.isNotBlank() || attachments.isNotEmpty()
                val scheme = MaterialTheme.colorScheme
                if (busy && !canSend) {
                    IconButton(onClick = onStop, modifier = Modifier.size(TOUCH).testTag("S6.f.stop")) {
                        Box(Modifier.size(36.dp).border(1.dp, scheme.outline, CircleShape), contentAlignment = Alignment.Center) {
                            Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.conv_stop), Modifier.size(20.dp), tint = scheme.onSurface)
                        }
                    }
                } else {
                    val enabled = canSend && sendEnabled
                    // Filled accent circle when it can send; sendTonal (an open question owns the filled style) steps down to the tonal pair.
                    val (fill, ink) = when {
                        !enabled -> scheme.onSurface.copy(alpha = 0.12f) to scheme.onSurface.copy(alpha = 0.38f)
                        sendTonal -> scheme.secondaryContainer to scheme.onSecondaryContainer
                        else -> scheme.primary to scheme.onPrimary
                    }
                    IconButton(onClick = onSend, enabled = enabled, modifier = Modifier.size(TOUCH).testTag("S6.f.send")) {
                        Box(Modifier.size(36.dp).background(fill, CircleShape), contentAlignment = Alignment.Center) {
                            Icon(Icons.AutoMirrored.Rounded.Send, contentDescription = stringResource(R.string.conv_send), Modifier.size(20.dp), tint = ink)
                        }
                    }
                }
            }
            val note = when {
                showSendError -> stringResource(R.string.conv_send_failed) to MaterialTheme.colorScheme.error
                attachError -> stringResource(R.string.conv_attach_failed) to MaterialTheme.colorScheme.error
                text.length >= CHAR_COUNT_FROM -> stringResource(R.string.conv_char_count, text.length, MAX_MESSAGE_CHARS) to MaterialTheme.colorScheme.onSurfaceVariant
                else -> null
            }
            if (note != null) Text(note.first, Modifier.padding(start = 16.dp, top = 4.dp), style = MaterialTheme.typography.bodySmall, color = note.second)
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
