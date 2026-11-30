package com.entitysystems.dyson.remote.pairing

import androidx.annotation.StringRes
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.rounded.ArrowBack
import androidx.compose.material.icons.rounded.CheckCircle
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material.icons.rounded.Info
import androidx.compose.material.icons.rounded.Refresh
import androidx.compose.material.icons.rounded.Warning
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.ui.theme.LocalDysonColors

/** "123456" -> "123 456". */
fun groupCode(code: String): String = code.chunked(3).joinToString(" ")

/** TalkBack reads the code digit by digit: "1 2 3, 4 5 6". */
fun spokenCode(code: String): String = code.chunked(3).joinToString(", ") { it.toList().joinToString(" ") }

/** S3: stateless. [onBack] pops; Cancel/Back while pending must call [onCancel] first (the ViewModel sends the DELETE). */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun PairingScreen(
    state: PairingState,
    onNameChange: (String) -> Unit,
    onRequest: () -> Unit,
    onRetry: () -> Unit,
    onCancel: () -> Unit,
    onBack: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val haptics = LocalHapticFeedback.current
    LaunchedEffect(state.ui) {
        when (state.ui) {
            PairingUiState.Accepted -> haptics.performHapticFeedback(HapticFeedbackType.Confirm)
            PairingUiState.Denied -> haptics.performHapticFeedback(HapticFeedbackType.Reject)
            else -> Unit
        }
    }
    Scaffold(
        modifier = modifier,
        topBar = {
            TopAppBar(
                title = { Text(stringResource(R.string.pair_title, state.hostName)) },
                navigationIcon = {
                    IconButton(onClick = { if (state.ui is PairingUiState.Waiting) onCancel(); onBack() }) {
                        Icon(Icons.AutoMirrored.Rounded.ArrowBack, contentDescription = stringResource(R.string.common_back))
                    }
                },
            )
        },
    ) { padding ->
        Column(
            modifier = Modifier.fillMaxSize().padding(padding).padding(horizontal = 24.dp, vertical = 16.dp).verticalScroll(rememberScrollState()),
            verticalArrangement = Arrangement.spacedBy(16.dp),
        ) {
            when (val ui = state.ui) {
                PairingUiState.Editing, PairingUiState.Requesting, is PairingUiState.RateLimited ->
                    RequestBody(state, ui, onNameChange, onRequest)
                is PairingUiState.Waiting -> WaitingBody(state.hostName, state.deviceName, ui, onCancel = { onCancel(); onBack() })
                PairingUiState.Accepted -> CenterProgress()
                PairingUiState.Denied -> Outcome(Icons.Rounded.Close, R.string.pair_denied_title, stringResource(R.string.pair_denied_body), R.string.pair_request_again, onRequest, onBack)
                PairingUiState.Expired -> Outcome(Icons.Rounded.Refresh, R.string.pair_expired_title, stringResource(R.string.pair_expired_body), R.string.pair_request_again, onRequest, onBack)
                PairingUiState.Ended -> Outcome(Icons.Rounded.Info, R.string.pair_ended_title, stringResource(R.string.pair_ended_body), R.string.pair_request_again, onRequest, onBack)
                PairingUiState.Unreachable -> Outcome(
                    Icons.Rounded.Warning, null, stringResource(R.string.pair_unreachable_body), R.string.common_retry, onRetry, onBack,
                    title = stringResource(R.string.pair_unreachable_title, state.hostName),
                )
                is PairingUiState.Error -> Outcome(
                    Icons.Rounded.Warning, R.string.pair_error_title, ui.message ?: stringResource(R.string.common_server_error), R.string.common_retry, onRetry, onBack,
                )
            }
        }
    }
}

/** S3.a */
@Composable
private fun RequestBody(state: PairingState, ui: PairingUiState, onNameChange: (String) -> Unit, onRequest: () -> Unit) {
    val requesting = ui is PairingUiState.Requesting || ui is PairingUiState.RateLimited
    Column(Modifier.testTag("S3.a"), verticalArrangement = Arrangement.spacedBy(16.dp)) {
        OutlinedTextField(
            value = state.deviceName,
            onValueChange = onNameChange,
            modifier = Modifier.fillMaxWidth().testTag("S3.a.name"),
            label = { Text(stringResource(R.string.pair_device_name)) },
            supportingText = { Text(stringResource(R.string.pair_device_name_help)) },
            isError = state.nameInvalid,
            singleLine = true,
            enabled = !requesting,
        )
        if (ui is PairingUiState.RateLimited) {
            Text(
                if (ui.tooManyPending) stringResource(R.string.pair_too_many_pending, ui.retryInS)
                else stringResource(R.string.pair_rate_limited, ui.retryInS),
                style = MaterialTheme.typography.bodyMedium,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.testTag("S3.a.rate"),
            )
        }
        Button(
            onClick = onRequest,
            enabled = !requesting && state.deviceName.isNotBlank(),
            modifier = Modifier.fillMaxWidth().testTag("S3.a.request"),
        ) {
            if (requesting) {
                CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp, color = MaterialTheme.colorScheme.onPrimary)
                Text(stringResource(R.string.pair_requesting), Modifier.padding(start = 8.dp))
            } else {
                Text(stringResource(R.string.pair_request))
            }
        }
    }
}

/** S3.b */
@Composable
private fun WaitingBody(hostName: String, deviceName: String, ui: PairingUiState.Waiting, onCancel: () -> Unit) {
    Column(
        Modifier.fillMaxWidth().testTag("S3.b"),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(16.dp),
    ) {
        Text(stringResource(R.string.pair_waiting_title, hostName), style = MaterialTheme.typography.headlineSmall, textAlign = TextAlign.Center)
        Text(deviceName, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        Column(horizontalAlignment = Alignment.CenterHorizontally, modifier = Modifier.testTag("S3.b.code")) {
            Text(stringResource(R.string.pair_code_label), style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(
                groupCode(ui.pairingCode),
                style = MaterialTheme.typography.displaySmall,
                fontFamily = FontFamily.Monospace,
                modifier = Modifier.semantics { contentDescription = spokenCode(ui.pairingCode) },
            )
            Text(stringResource(R.string.pair_code_hint), style = MaterialTheme.typography.bodyMedium, textAlign = TextAlign.Center)
        }
        LinearProgressIndicator(Modifier.fillMaxWidth())
        Text(stringResource(R.string.pair_elapsed, ui.elapsedS), style = MaterialTheme.typography.bodyMedium, modifier = Modifier.testTag("S3.b.elapsed"))
        ui.rateLimitedInS?.let {
            Text(stringResource(R.string.pair_rate_limited, it), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        TextButton(onClick = onCancel, modifier = Modifier.testTag("S3.b.cancel")) { Text(stringResource(R.string.common_cancel)) }
    }
}

@Composable
private fun CenterProgress() {
    Column(Modifier.fillMaxWidth().testTag("S3.c"), horizontalAlignment = Alignment.CenterHorizontally) {
        Icon(Icons.Rounded.CheckCircle, contentDescription = null, tint = LocalDysonColors.current.success, modifier = Modifier.size(48.dp))
    }
}

/** S3.c: icon, title, body, primary, secondary (secondary Back always pops). */
@Composable
private fun Outcome(
    icon: ImageVector,
    @StringRes titleRes: Int?,
    body: String,
    @StringRes primaryRes: Int,
    onPrimary: () -> Unit,
    onBack: () -> Unit,
    title: String = titleRes?.let { stringResource(it) } ?: "",
) {
    Column(
        Modifier.fillMaxWidth().testTag("S3.c"),
        horizontalAlignment = Alignment.CenterHorizontally,
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Icon(icon, contentDescription = null, modifier = Modifier.size(48.dp), tint = MaterialTheme.colorScheme.onSurfaceVariant)
        Text(title, style = MaterialTheme.typography.titleLarge, textAlign = TextAlign.Center)
        Text(body, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
        Button(onClick = onPrimary, modifier = Modifier.fillMaxWidth().testTag("S3.c.primary")) { Text(stringResource(primaryRes)) }
        TextButton(onClick = onBack, modifier = Modifier.testTag("S3.c.secondary")) { Text(stringResource(R.string.common_back)) }
    }
}
