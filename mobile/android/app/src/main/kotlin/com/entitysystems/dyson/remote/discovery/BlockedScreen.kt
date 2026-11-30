package com.entitysystems.dyson.remote.discovery

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Lock
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material.icons.rounded.Warning
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.nav.BlockReason

/**
 * S8.a / S8.b / S8.c: icon, title, body, primary, secondary. Stateless: the caller runs the primary action
 * ([onPrimary]; for IdentityChanged it runs after the confirm dialog) and [onBackToHosts].
 */
@Composable
fun BlockedScreen(reason: BlockReason, onPrimary: () -> Unit, onBackToHosts: () -> Unit, modifier: Modifier = Modifier) {
    var confirming by rememberSaveable { mutableStateOf(false) }
    val tag = when (reason) {
        BlockReason.Revoked -> "S8.a"
        BlockReason.IdentityChanged -> "S8.b"
        BlockReason.UpdateApp, BlockReason.UpdateDesktop -> "S8.c"
    }
    val (title, body) = when (reason) {
        BlockReason.Revoked -> R.string.blocked_revoked_title to R.string.blocked_revoked_body
        BlockReason.IdentityChanged -> R.string.blocked_identity_title to R.string.blocked_identity_body
        BlockReason.UpdateApp -> R.string.blocked_update_app_title to R.string.blocked_update_app_body
        BlockReason.UpdateDesktop -> R.string.blocked_update_desktop_title to R.string.blocked_update_desktop_body
    }
    val primary = when (reason) {
        BlockReason.Revoked -> R.string.blocked_pair_again
        BlockReason.IdentityChanged -> R.string.blocked_forget_and_pair
        BlockReason.UpdateApp -> R.string.blocked_update_app
        BlockReason.UpdateDesktop -> null
    }
    Column(
        modifier = modifier.fillMaxSize().safeDrawingPadding().padding(32.dp).testTag(tag),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(12.dp, Alignment.CenterVertically),
    ) {
        Icon(
            when (reason) {
                BlockReason.Revoked -> Icons.Rounded.Lock
                BlockReason.IdentityChanged -> Icons.Rounded.Warning
                else -> Icons.Rounded.Refresh
            },
            contentDescription = null,
            modifier = Modifier.size(48.dp),
            tint = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        Text(stringResource(title), style = MaterialTheme.typography.titleLarge, textAlign = TextAlign.Center)
        Text(stringResource(body), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
        if (primary != null) {
            Button(
                onClick = { if (reason == BlockReason.IdentityChanged) confirming = true else onPrimary() },
                modifier = Modifier.fillMaxWidth().testTag("$tag.primary"),
            ) { Text(stringResource(primary)) }
        }
        TextButton(onClick = onBackToHosts, modifier = Modifier.testTag("$tag.secondary")) { Text(stringResource(R.string.blocked_back_hosts)) }
    }
    if (confirming) {
        AlertDialog(
            onDismissRequest = { confirming = false },
            title = { Text(stringResource(R.string.hosts_forget_confirm_title)) },
            text = { Text(stringResource(R.string.hosts_forget_confirm_body)) },
            confirmButton = {
                TextButton(onClick = { confirming = false; onPrimary() }, modifier = Modifier.testTag("S8.b.confirm")) {
                    Text(stringResource(R.string.blocked_forget_and_pair), color = MaterialTheme.colorScheme.error)
                }
            },
            dismissButton = { TextButton(onClick = { confirming = false }) { Text(stringResource(R.string.common_cancel)) } },
        )
    }
}
