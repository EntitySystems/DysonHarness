package com.entitysystems.dyson.remote.conversation

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.Send
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.FilledIconButton
import androidx.compose.material3.FilledTonalIconButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedIconButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R

/** Show the character counter from here on. */
internal const val CHAR_COUNT_FROM = 19_000

/**
 * S6.f: stateless. One trailing button: Send when there is text, Stop when busy with an empty field, else a disabled Send.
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
) {
    Column(modifier.fillMaxWidth().imePadding().padding(horizontal = 12.dp, vertical = 8.dp).testTag("S6.f")) {
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.Bottom) {
            OutlinedTextField(
                value = text,
                onValueChange = { onTextChange(it.take(MAX_MESSAGE_CHARS)) },
                enabled = fieldEnabled,
                placeholder = { Text(stringResource(R.string.conv_composer_hint)) },
                maxLines = 6,
                modifier = Modifier.weight(1f).testTag("S6.f.field"),
                supportingText = when {
                    showSendError -> {
                        { Text(stringResource(R.string.conv_send_failed), color = MaterialTheme.colorScheme.error) }
                    }
                    text.length >= CHAR_COUNT_FROM -> {
                        { Text(stringResource(R.string.conv_char_count, text.length, MAX_MESSAGE_CHARS)) }
                    }
                    else -> null
                },
            )
            val hasText = text.isNotBlank()
            if (busy && !hasText) {
                OutlinedIconButton(onClick = onStop, modifier = Modifier.testTag("S6.f.stop")) {
                    Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.conv_stop))
                }
            } else {
                val enabled = hasText && sendEnabled
                val icon = @Composable { Icon(Icons.AutoMirrored.Rounded.Send, contentDescription = stringResource(R.string.conv_send)) }
                if (sendTonal) FilledTonalIconButton(onClick = onSend, enabled = enabled, modifier = Modifier.testTag("S6.f.send"), content = { icon() })
                else FilledIconButton(onClick = onSend, enabled = enabled, modifier = Modifier.testTag("S6.f.send"), content = { icon() })
            }
        }
    }
}
