package com.entitysystems.dyson.remote.discovery

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.nav.Route

/** S2 (sheet over S1). Stateless: [state] + lambdas. [onNavigate] receives the consumed pendingNav. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ManualHostSheet(
    state: ManualState,
    onHostChange: (String) -> Unit,
    onPortChange: (String) -> Unit,
    onConnect: () -> Unit,
    onFingerprintMatches: () -> Unit,
    onDismiss: () -> Unit,
    onNavigate: (Route) -> Unit,
    onNavHandled: () -> Unit,
) {
    LaunchedEffect(state.pendingNav) {
        state.pendingNav?.let { onNavigate(it); onNavHandled() }
    }
    ModalBottomSheet(onDismissRequest = onDismiss) {
        val step = state.step
        if (step == null) AddressStep(state, onHostChange, onPortChange, onConnect, onDismiss)
        else FingerprintStepContent(step, onFingerprintMatches, onDismiss)
    }
}

/** S2.a */
@Composable
private fun AddressStep(
    state: ManualState,
    onHostChange: (String) -> Unit,
    onPortChange: (String) -> Unit,
    onConnect: () -> Unit,
    onCancel: () -> Unit,
) {
    Column(
        Modifier.testTag("S2.a").fillMaxWidth().navigationBarsPadding().padding(horizontal = 24.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text(stringResource(R.string.manual_title), style = MaterialTheme.typography.titleLarge)
        OutlinedTextField(
            value = state.host,
            onValueChange = onHostChange,
            modifier = Modifier.fillMaxWidth().testTag("S2.a.host"),
            label = { Text(stringResource(R.string.manual_host)) },
            placeholder = { Text(stringResource(R.string.manual_host_hint)) },
            singleLine = true,
            enabled = !state.loading,
            isError = state.error != null,
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri),
        )
        OutlinedTextField(
            value = state.port,
            onValueChange = onPortChange,
            modifier = Modifier.fillMaxWidth().testTag("S2.a.port"),
            label = { Text(stringResource(R.string.manual_port)) },
            singleLine = true,
            enabled = !state.loading,
            isError = state.error != null,
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
        )
        state.error?.let {
            Text(
                stringResource(
                    when (it) {
                        ManualError.Unreachable -> R.string.manual_error_unreachable
                        ManualError.NotDyson -> R.string.manual_error_not_dyson
                        ManualError.FingerprintMismatch -> R.string.manual_error_fingerprint_mismatch
                    },
                ),
                color = MaterialTheme.colorScheme.error,
                style = MaterialTheme.typography.bodyMedium,
                modifier = Modifier.testTag("S2.a.error"),
            )
        }
        Button(
            onClick = onConnect,
            enabled = !state.loading && state.host.isNotBlank(),
            modifier = Modifier.fillMaxWidth().testTag("S2.a.connect"),
        ) {
            if (state.loading) CircularProgressIndicator(Modifier.size(18.dp), strokeWidth = 2.dp, color = MaterialTheme.colorScheme.onPrimary)
            else Text(stringResource(R.string.manual_connect))
        }
        TextButton(onClick = onCancel, enabled = !state.loading, modifier = Modifier.testTag("S2.a.cancel")) {
            Text(stringResource(R.string.common_cancel))
        }
    }
}

/** S2.b */
@Composable
private fun FingerprintStepContent(step: FingerprintStep, onMatches: () -> Unit, onNoMatch: () -> Unit) {
    Column(
        Modifier.testTag("S2.b").fillMaxWidth().navigationBarsPadding().padding(horizontal = 24.dp, vertical = 8.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Text(stringResource(R.string.manual_fp_title), style = MaterialTheme.typography.titleLarge)
        Text(stringResource(R.string.manual_fp_body), style = MaterialTheme.typography.bodyMedium)
        Text("${step.info.name} · ${step.info.ver}", style = MaterialTheme.typography.titleMedium)
        Column(Modifier.testTag("S2.b.fingerprint")) {
            fingerprintLines(step.info.fingerprint).forEach {
                Text(it, fontFamily = FontFamily.Monospace, style = MaterialTheme.typography.bodyLarge)
            }
        }
        Button(onClick = onMatches, modifier = Modifier.fillMaxWidth().testTag("S2.b.matches")) {
            Text(stringResource(R.string.manual_fp_matches))
        }
        TextButton(onClick = onNoMatch, modifier = Modifier.testTag("S2.b.nomatch")) {
            Text(stringResource(R.string.manual_fp_no_match))
        }
    }
}
