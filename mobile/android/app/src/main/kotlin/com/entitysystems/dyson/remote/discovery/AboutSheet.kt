package com.entitysystems.dyson.remote.discovery

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R

/** Main open-source libraries the app ships (proper nouns, not translated) with their licenses. */
internal val OPEN_SOURCE_LICENSES = listOf(
    "AndroidX (Core, Lifecycle, Navigation 3, DataStore) · Apache-2.0",
    "Jetpack Compose and Material 3 · Apache-2.0",
    "Kotlin, kotlinx.coroutines, kotlinx.serialization · Apache-2.0",
    "OkHttp and Okio · Apache-2.0",
    "Microsoft SignalR Java client · MIT",
    "RxJava · Apache-2.0",
    "Gson · Apache-2.0",
    "multiplatform-markdown-renderer (mikepenz) · Apache-2.0",
)

/** S9 (sheet from S1). The licenses row opens a plain dialog listing [OPEN_SOURCE_LICENSES]. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AboutSheet(versionName: String, apiMajor: Int, onClose: () -> Unit) {
    var showLicenses by rememberSaveable { mutableStateOf(false) }
    ModalBottomSheet(onDismissRequest = onClose) {
        Column(
            Modifier.testTag("S9").fillMaxWidth().navigationBarsPadding().padding(horizontal = 24.dp, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(stringResource(R.string.about_title), style = MaterialTheme.typography.titleLarge)
            Text(stringResource(R.string.about_version, versionName, apiMajor.toString()), style = MaterialTheme.typography.bodyMedium)
            TextButton(onClick = { showLicenses = true }, modifier = Modifier.testTag("S9.licenses")) {
                Text(stringResource(R.string.about_licenses))
            }
            TextButton(onClick = onClose) { Text(stringResource(R.string.common_close)) }
        }
    }
    if (showLicenses) {
        AlertDialog(
            onDismissRequest = { showLicenses = false },
            title = { Text(stringResource(R.string.about_licenses)) },
            text = {
                Column(Modifier.testTag("S9.list").verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OPEN_SOURCE_LICENSES.forEach { Text(it, style = MaterialTheme.typography.bodyMedium) }
                }
            },
            confirmButton = { TextButton(onClick = { showLicenses = false }) { Text(stringResource(R.string.common_close)) } },
        )
    }
}
