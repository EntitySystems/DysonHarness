package co.entitysystems.dysonremote.settings

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Check
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ListItem
import androidx.compose.material3.ListItemColors
import androidx.compose.material3.ListItemDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.storage.AppSettings
import co.entitysystems.dysonremote.storage.INTERVAL_CHOICES
import co.entitysystems.dysonremote.ui.common.CenteredLoading
import kotlinx.coroutines.launch

/**
 * System state the rows depend on, read by the route on every resume. Plain Booleans keep [SettingsScreen] testable.
 * [showExactAlarm] is API 31+ with exact alarms not granted (S12.b4); [showBattery] is "not exempt from battery optimization" (S12.c3).
 */
data class SettingsSystem(
    val notificationsOn: Boolean = true,
    val showExactAlarm: Boolean = false,
    val showBattery: Boolean = false,
)

/**
 * S12: stateless. A slide-up bottom sheet like S13.dir / S13.scratch (drag handle, swipe down, back or the scrim dismiss it), always
 * fully expanded and full height like the S13 viewer; the close button slides it down before [onClose].
 * S12.a header (title + close), S12.b Connection, S12.c Notifications. Rows apply immediately; no snackbars. [settings] is null
 * until the DataStore file is read (a loader inside the sheet).
 */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(
    settings: AppSettings?,
    system: SettingsSystem,
    onClose: () -> Unit,
    onKeepConnected: (Boolean) -> Unit,
    onAutoReconnect: (Boolean) -> Unit,
    onInterval: (Int) -> Unit,
    onNotifyAttention: (Boolean) -> Unit,
    onExactAlarm: () -> Unit,
    onNotifications: () -> Unit,
    onBattery: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)
    val scope = rememberCoroutineScope()
    val close: () -> Unit = { scope.launch { sheetState.hide() }.invokeOnCompletion { onClose() } }
    ModalBottomSheet(onDismissRequest = onClose, sheetState = sheetState) {
        Column(modifier.fillMaxSize().testTag("S12"), horizontalAlignment = Alignment.CenterHorizontally) {
            Row(Modifier.widthIn(max = 600.dp).fillMaxWidth().padding(start = 16.dp, end = 4.dp).testTag("S12.a"), verticalAlignment = Alignment.CenterVertically) {
                Text(
                    stringResource(R.string.settings_title),
                    style = MaterialTheme.typography.titleLarge,
                    modifier = Modifier.weight(1f).semantics { heading() },
                )
                IconButton(onClick = close, modifier = Modifier.testTag("S12.a.close")) {
                    Icon(Icons.Rounded.Close, contentDescription = stringResource(R.string.common_close))
                }
            }
            if (settings == null) {
                Box(Modifier.fillMaxWidth().weight(1f)) { CenteredLoading() }
            } else {
                SettingsRows(settings, system, onKeepConnected, onAutoReconnect, onInterval, onNotifyAttention, onExactAlarm, onNotifications, onBattery)
            }
        }
    }
}

@Composable
private fun ColumnScope.SettingsRows(
    settings: AppSettings,
    system: SettingsSystem,
    onKeepConnected: (Boolean) -> Unit,
    onAutoReconnect: (Boolean) -> Unit,
    onInterval: (Int) -> Unit,
    onNotifyAttention: (Boolean) -> Unit,
    onExactAlarm: () -> Unit,
    onNotifications: () -> Unit,
    onBattery: () -> Unit,
) {
    var picking by rememberSaveable { mutableStateOf(false) }
    val intervalRow = remember { FocusRequester() }
    // A disabled row says why: the first switch that is off, in dependency order.
    val intervalOn = settings.keepConnected && settings.autoReconnect
    LazyColumn(Modifier.widthIn(max = 600.dp).fillMaxWidth().weight(1f, fill = false).padding(bottom = 16.dp)) {
        item(key = "h-connection") { SectionHeader(stringResource(R.string.settings_section_connection), "S12.b") }
        item(key = "b1") {
            SwitchRow(
                "S12.b1", stringResource(R.string.settings_keep_connected), stringResource(R.string.settings_keep_connected_body),
                settings.keepConnected, enabled = true, onChange = onKeepConnected,
            )
        }
        item(key = "b2") {
            SwitchRow(
                "S12.b2", stringResource(R.string.settings_auto_reconnect),
                if (settings.keepConnected) stringResource(R.string.settings_auto_reconnect_body) else stringResource(R.string.settings_requires_keep_connected),
                settings.autoReconnect, enabled = settings.keepConnected, onChange = onAutoReconnect,
            )
        }
        item(key = "b3") {
            ListItem(
                colors = sheetRowColors(),
                modifier = Modifier
                    .testTag("S12.b3")
                    .focusRequester(intervalRow)
                    .clickable(enabled = intervalOn, role = Role.Button) { picking = true },
                headlineContent = { Text(stringResource(R.string.settings_reconnect_interval)) },
                supportingContent = {
                    Text(
                        when {
                            !settings.keepConnected -> stringResource(R.string.settings_requires_keep_connected)
                            !settings.autoReconnect -> stringResource(R.string.settings_requires_auto_reconnect)
                            else -> stringResource(R.string.settings_interval_minutes, settings.intervalMin)
                        },
                    )
                },
            )
        }
        if (system.showExactAlarm) {
            item(key = "b4") {
                ListItem(
                    colors = sheetRowColors(),
                    modifier = Modifier.testTag("S12.b4").clickable(role = Role.Button, onClick = onExactAlarm),
                    headlineContent = { Text(stringResource(R.string.settings_exact_alarm)) },
                    supportingContent = { Text(stringResource(R.string.settings_exact_alarm_body)) },
                )
            }
        }
        item(key = "b5") {
            Text(
                stringResource(R.string.settings_idle_note),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("S12.b5"),
            )
        }
        item(key = "h-notifications") { SectionHeader(stringResource(R.string.settings_section_notifications), "S12.c") }
        item(key = "c1") {
            ListItem(
                colors = sheetRowColors(),
                modifier = Modifier.testTag("S12.c1").clickable(role = Role.Button, onClick = onNotifications),
                headlineContent = { Text(stringResource(R.string.settings_notifications)) },
                supportingContent = {
                    Text(stringResource(if (system.notificationsOn) R.string.settings_notifications_on else R.string.settings_notifications_off))
                },
            )
        }
        item(key = "c2") {
            SwitchRow(
                "S12.c2", stringResource(R.string.settings_notify_attention), stringResource(R.string.settings_notify_attention_body),
                settings.notifyAttention, enabled = true, onChange = onNotifyAttention,
            )
        }
        if (system.showBattery) {
            item(key = "c3") {
                ListItem(
                    colors = sheetRowColors(),
                    modifier = Modifier.testTag("S12.c3").clickable(role = Role.Button, onClick = onBattery),
                    headlineContent = { Text(stringResource(R.string.settings_battery)) },
                    supportingContent = { Text(stringResource(R.string.settings_battery_body)) },
                )
            }
        }
    }
    if (picking) {
        IntervalDialog(
            selected = settings.intervalMin,
            onPick = { picking = false; onInterval(it) },
            onDismiss = { picking = false },
        )
        // Focus goes back to the interval row when the dialog closes (best effort: the row may be gone if the screen is leaving).
        DisposableEffect(Unit) { onDispose { runCatching { intervalRow.requestFocus() } } }
    }
}

/** Rows take the sheet's own surface, so the list does not band against the header and footnote. */
@Composable
private fun sheetRowColors(): ListItemColors = ListItemDefaults.colors(containerColor = Color.Transparent)

@Composable
private fun SectionHeader(text: String, tag: String) {
    Text(
        text,
        style = MaterialTheme.typography.titleSmall,
        color = MaterialTheme.colorScheme.primary,
        modifier = Modifier.fillMaxWidth().padding(start = 16.dp, end = 16.dp, top = 16.dp, bottom = 8.dp).testTag(tag).semantics { heading() },
    )
}

/** The whole row toggles (48 dp+ target). The state is spoken as text and drawn as a thumb icon, never color alone. */
@Composable
private fun SwitchRow(tag: String, title: String, body: String, checked: Boolean, enabled: Boolean, onChange: (Boolean) -> Unit) {
    val state = stringResource(if (checked) R.string.settings_switch_on else R.string.settings_switch_off)
    ListItem(
        colors = sheetRowColors(),
        modifier = Modifier
            .testTag(tag)
            .semantics { stateDescription = state }
            .toggleable(value = checked, enabled = enabled, role = Role.Switch, onValueChange = onChange),
        headlineContent = { Text(title) },
        supportingContent = { Text(body) },
        trailingContent = {
            Switch(
                checked = checked,
                onCheckedChange = null,
                enabled = enabled,
                thumbContent = {
                    Icon(
                        if (checked) Icons.Rounded.Check else Icons.Rounded.Close,
                        contentDescription = null,
                        modifier = Modifier.size(SwitchDefaults.IconSize),
                    )
                },
            )
        },
    )
}

/** S12.b3 picker: radio rows in a selectable group; choosing one applies it and closes. */
@Composable
private fun IntervalDialog(selected: Int, onPick: (Int) -> Unit, onDismiss: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss,
        modifier = Modifier.testTag("S12.b3.dialog"),
        title = { Text(stringResource(R.string.settings_reconnect_interval)) },
        text = {
            Column(Modifier.selectableGroup()) {
                INTERVAL_CHOICES.forEach { minutes ->
                    Row(
                        Modifier
                            .fillMaxWidth()
                            .heightIn(min = 48.dp)
                            .selectable(selected = minutes == selected, role = Role.RadioButton, onClick = { onPick(minutes) })
                            .testTag("S12.b3.option.$minutes"),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        RadioButton(selected = minutes == selected, onClick = null)
                        Spacer(Modifier.width(16.dp))
                        Text(stringResource(R.string.settings_interval_minutes, minutes))
                    }
                }
            }
        },
        confirmButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.common_close)) } },
    )
}
