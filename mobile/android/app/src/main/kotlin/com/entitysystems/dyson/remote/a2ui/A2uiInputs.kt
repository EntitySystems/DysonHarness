@file:OptIn(ExperimentalLayoutApi::class, ExperimentalMaterial3Api::class)

package com.entitysystems.dyson.remote.a2ui

import android.text.format.DateFormat
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Checkbox
import androidx.compose.material3.DatePicker
import androidx.compose.material3.DatePickerDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExposedDropdownMenuAnchorType
import androidx.compose.material3.ExposedDropdownMenuBox
import androidx.compose.material3.ExposedDropdownMenuDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SelectableDates
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Slider
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TimePicker
import androidx.compose.material3.rememberDatePickerState
import androidx.compose.material3.rememberTimePickerState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import java.time.Instant
import java.time.LocalDate
import java.time.LocalDateTime
import java.time.LocalTime
import java.time.ZoneOffset
import java.util.Locale
import kotlin.math.abs
import kotlin.math.floor
import kotlin.math.roundToInt
import kotlin.math.roundToLong
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/**
 * Slice A3 (inputs). Every input writes straight into the local data model through [A2uiNode.write] (no round trip), disables on
 * [A2uiNode.readOnly] and shows its first failing `@check` under itself once the user edited something (S6.k3). Button/Pressable
 * fire C35 only when the surface is question-bound (S6.k4 caption otherwise). Option values are never put in semantics or tags.
 * Inner test tags (`a2ui:<Component>.<part>`) sit next to the frame's `a2ui:<Component>`.
 */
internal val inputRenderers: Map<String, A2uiRenderer> = mapOf(
    "Button" to { n -> InputButton(n) },
    "Pressable" to { n -> InputPressable(n) },
    "TextField" to { n -> InputText(n, n.literal("variant") == "longText", 2, n.literal("variant")) },
    "TextArea" to { n -> InputText(n, true, (n.literalInt("rows") ?: 3).coerceIn(2, 12), null) },
    "CheckBox" to { n -> InputCheckBox(n) },
    "ChoicePicker" to { n -> InputChoicePicker(n) },
    "Select" to { n -> InputSelect(n) },
    "RadioGroup" to { n -> InputRadioGroup(n) },
    "Radio" to { n -> InputRadio(n) },
    "SegmentedControl" to { n -> InputSegmented(n) },
    "Slider" to { n -> InputSlider(n) },
    "DateTimeInput" to { n -> InputDateTime(n) },
    "Form" to { n -> InputForm(n) },
)

private const val MAX_OPTIONS = 50 // DysonA2uiProtocol.MaxOptions
private const val MAX_MARKS = 12
private const val MAX_TICKS = 100 // ponytail: more tick dots than this is noise; the value is still snapped to `step` when written

private data class Opt(val value: String, val label: String, val description: String?)

/** `options`: strings or `{value, label?, description?}`, literal or bound, at most [MAX_OPTIONS]. */
private fun A2uiNode.options(): List<Opt> {
    val array = valueOf(props["options"]) as? JsonArray ?: return emptyList()
    val out = ArrayList<Opt>()
    for (item in array) {
        if (out.size >= MAX_OPTIONS) break
        when {
            item is JsonObject -> {
                val value = str(item["value"])
                val label = if (item.containsKey("label")) str(item["label"]) else value
                val hint = if (item.containsKey("description")) str(item["description"]) else ""
                out += Opt(value, label.ifEmpty { value }, hint.ifEmpty { null })
            }
            item is JsonPrimitive && item.isString -> out += Opt(item.content, item.content, null)
        }
    }
    return out
}

/** The first failing `@check` message, once dirty (S6.k3). */
@Composable
private fun CheckMessage(n: A2uiNode) {
    n.visibleChecks().firstOrNull()?.let {
        Text(it, Modifier.testTag("S6.k3"), color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
    }
}

/** Under a Button/Pressable: the "answer in the desktop" note when the surface is not question-bound (S6.k4), else check messages. */
@Composable
private fun ActionNote(n: A2uiNode) {
    if (n.questionBound) {
        CheckMessage(n)
    } else {
        Text(
            stringResource(R.string.a2ui_not_bound),
            Modifier.testTag("S6.k4"),
            color = MaterialTheme.colorScheme.onSurfaceVariant,
            style = MaterialTheme.typography.bodySmall,
        )
    }
}

/** Label above a group (RadioGroup, SegmentedControl, ChoicePicker, Slider), the group's checks below. */
@Composable
private fun Group(n: A2uiNode, content: @Composable () -> Unit) {
    Column(Modifier.fillMaxWidth().selectableGroup()) {
        if (n.has("label")) Text(n.string("label"), style = MaterialTheme.typography.labelLarge)
        content()
        CheckMessage(n)
    }
}

@Composable
private fun InputButton(n: A2uiNode) {
    val label: @Composable RowScope.() -> Unit = { n.RenderChild(n.child(), inline = true) }
    val onClick = { n.performAction() }
    val tag = Modifier.testTag("a2ui:Button.btn")
    Column {
        when (n.literal("variant")) {
            "primary" -> Button(onClick, tag, n.actionEnabled, content = label)
            "borderless" -> TextButton(onClick, tag, n.actionEnabled, content = label)
            else -> FilledTonalButton(onClick, tag, n.actionEnabled, content = label)
        }
        ActionNote(n)
    }
}

@Composable
private fun InputPressable(n: A2uiNode) {
    Column {
        Surface(
            onClick = { n.performAction() },
            modifier = Modifier.testTag("a2ui:Pressable.hit"),
            enabled = n.actionEnabled,
            shape = MaterialTheme.shapes.small,
            color = Color.Transparent,
        ) { n.RenderChild(n.child(), inline = true) }
        ActionNote(n)
    }
}

/** TextField (variants shortText/longText/number/obscured) and TextArea (multi-line, `rows`). */
@Composable
private fun InputText(n: A2uiNode, multiline: Boolean, minLines: Int, variant: String?) {
    val message = n.visibleChecks().firstOrNull()
    val label = n.string("label")
    OutlinedTextField(
        value = n.string("value"),
        onValueChange = { n.write("value", it) },
        modifier = Modifier.fillMaxWidth().testTag("a2ui:${n.name}.input"),
        enabled = !n.readOnly,
        label = if (label.isNotEmpty()) { { Text(label) } } else null,
        placeholder = if (n.has("placeholder")) { { Text(n.string("placeholder")) } } else null,
        isError = message != null,
        supportingText = if (message != null) { { Text(message, Modifier.testTag("S6.k3")) } } else null,
        singleLine = !multiline,
        minLines = if (multiline) minLines else 1,
        visualTransformation = if (variant == "obscured") PasswordVisualTransformation() else VisualTransformation.None,
        keyboardOptions = KeyboardOptions(
            keyboardType = when (variant) {
                "number" -> KeyboardType.Decimal
                "obscured" -> KeyboardType.Password
                else -> KeyboardType.Text
            },
        ),
    )
}

/** One radio/checkbox row (the whole row is the touch target; the control itself is not clickable). */
@Composable
private fun OptionRow(selected: Boolean, enabled: Boolean, radio: Boolean, opt: Opt, onClick: () -> Unit) {
    val select = if (radio) {
        Modifier.selectable(selected = selected, enabled = enabled, role = Role.RadioButton, onClick = onClick)
    } else {
        Modifier.toggleable(selected, enabled, Role.Checkbox) { onClick() }
    }
    Row(Modifier.fillMaxWidth().then(select).padding(vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
        if (radio) RadioButton(selected, null, enabled = enabled) else Checkbox(selected, null, enabled = enabled)
        Column(Modifier.padding(start = 8.dp)) {
            Text(opt.label, style = MaterialTheme.typography.bodyMedium)
            opt.description?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        }
    }
}

@Composable
private fun InputCheckBox(n: A2uiNode) {
    Column {
        OptionRow(n.bool("value"), !n.readOnly, false, Opt("", n.string("label"), null)) { n.write("value", JsonPrimitive(!n.bool("value"))) }
        CheckMessage(n)
    }
}

/** `value` is a string list; `variant` multipleSelection toggles entries, anything else is single choice (a one-entry list). */
@Composable
private fun InputChoicePicker(n: A2uiNode) {
    val multi = n.literal("variant") == "multipleSelection"
    val selected = n.stringList("value")
    val enabled = !n.readOnly
    val pick = { value: String ->
        val next = if (!multi) listOf(value) else if (value in selected) selected - value else selected + value
        n.write("value", JsonArray(next.map(::JsonPrimitive)))
    }
    Group(n) {
        if (n.literal("displayStyle") == "chips") {
            FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                for (o in n.options()) FilterChip(o.value in selected, { pick(o.value) }, { Text(o.label) }, enabled = enabled)
            }
        } else {
            for (o in n.options()) OptionRow(o.value in selected, enabled, !multi, o) { pick(o.value) }
        }
    }
}

@Composable
private fun InputSelect(n: A2uiNode) {
    val options = n.options()
    val current = n.string("value")
    val message = n.visibleChecks().firstOrNull()
    val label = n.string("label")
    var expanded by remember { mutableStateOf(false) }
    ExposedDropdownMenuBox(expanded && !n.readOnly, { expanded = it }, Modifier.fillMaxWidth()) {
        OutlinedTextField(
            value = options.firstOrNull { it.value == current }?.label ?: "", // no match: the placeholder shows
            onValueChange = {},
            readOnly = true,
            enabled = !n.readOnly,
            modifier = Modifier.menuAnchor(ExposedDropdownMenuAnchorType.PrimaryNotEditable, !n.readOnly).fillMaxWidth().testTag("a2ui:Select.input"),
            label = if (label.isNotEmpty()) { { Text(label) } } else null,
            placeholder = if (n.has("placeholder")) { { Text(n.string("placeholder")) } } else null,
            trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded) },
            isError = message != null,
            supportingText = if (message != null) { { Text(message, Modifier.testTag("S6.k3")) } } else null,
        )
        DropdownMenu(expanded && !n.readOnly, { expanded = false }) { // ponytail: menu width is wrap-content, not the field width
            for (o in options) {
                DropdownMenuItem(
                    text = { Text(o.description?.let { "${o.label} \u2014 $it" } ?: o.label) },
                    onClick = {
                        n.write("value", o.value)
                        expanded = false
                    },
                )
            }
        }
    }
}

@Composable
private fun InputRadioGroup(n: A2uiNode) {
    val current = n.string("value")
    Group(n) {
        for (o in n.options()) OptionRow(o.value == current, !n.readOnly, true, o) { n.write("value", o.value) }
    }
}

@Composable
private fun InputRadio(n: A2uiNode) {
    val option = n.string("option")
    Column {
        OptionRow(n.string("value") == option, !n.readOnly, true, Opt(option, n.string("label"), null)) { n.write("value", option) }
        CheckMessage(n)
    }
}

/** Up to 4 options: a segmented button row; more become horizontally scrolling filter chips. */
@Composable
private fun InputSegmented(n: A2uiNode) {
    val options = n.options()
    val current = n.string("value")
    val enabled = !n.readOnly
    Group(n) {
        if (options.size <= 4) {
            SingleChoiceSegmentedButtonRow(Modifier.fillMaxWidth()) {
                options.forEachIndexed { i, o ->
                    SegmentedButton(
                        selected = o.value == current,
                        onClick = { n.write("value", o.value) },
                        shape = SegmentedButtonDefaults.itemShape(i, options.size),
                        enabled = enabled,
                        label = { Text(o.label, maxLines = 1) },
                    )
                }
            }
        } else {
            Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                for (o in options) FilterChip(o.value == current, { n.write("value", o.value) }, { Text(o.label) }, enabled = enabled)
            }
        }
    }
}

private fun jsonNumber(d: Double): JsonElement = if (d == floor(d) && abs(d) < 1e15) JsonPrimitive(d.toLong()) else JsonPrimitive(d)

private fun formatNumber(d: Double): String =
    if (d == floor(d) && abs(d) < 1e15) d.toLong().toString() else String.format(Locale.ROOT, "%.6f", d).trimEnd('0').trimEnd('.')

@Composable
private fun InputSlider(n: A2uiNode) {
    val min = n.number("min") ?: 0.0
    val max = (n.number("max") ?: 100.0).let { if (it <= min) min + 1 else it }
    val step = (n.number("step") ?: 1.0).let { if (it <= 0) 1.0 else it }
    val value = (n.number("value") ?: min).coerceIn(min, max)
    val ticks = ((max - min) / step).roundToInt() - 1
    val marks = (n.valueOf(n.props["marks"]) as? JsonArray).orEmpty().take(MAX_MARKS).mapNotNull { m ->
        val o = m as? JsonObject ?: return@mapNotNull null
        n.str(o["label"]).ifEmpty { n.num(o["value"])?.let(::formatNumber) ?: "" }.ifEmpty { null }
    }
    Column(Modifier.fillMaxWidth()) {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            Text(n.string("label"), Modifier.weight(1f), style = MaterialTheme.typography.labelLarge)
            Text(formatNumber(value) + n.string("unit"), Modifier.testTag("a2ui:Slider.value"), style = MaterialTheme.typography.labelLarge)
        }
        Slider(
            value = value.toFloat(),
            onValueChange = { v -> n.write("value", jsonNumber((min + ((v - min) / step).roundToLong() * step).coerceIn(min, max))) },
            modifier = Modifier.testTag("a2ui:Slider.input"),
            enabled = !n.readOnly,
            valueRange = min.toFloat()..max.toFloat(),
            steps = if (ticks in 1..MAX_TICKS) ticks else 0,
        )
        if (marks.isNotEmpty()) {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
                for (m in marks) Text(m, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
        CheckMessage(n)
    }
}

/** Lenient ISO read of `yyyy-MM-dd`, `yyyy-MM-ddTHH:mm[:ss]` or `HH:mm[:ss]` (the desktop's accepted formats); null when it does not parse. */
internal fun a2uiParseIso(iso: String): LocalDateTime? = runCatching {
    when {
        iso.contains('T') -> LocalDateTime.parse(iso)
        iso.contains(':') -> LocalTime.parse(iso).atDate(LocalDate.ofEpochDay(0))
        else -> LocalDate.parse(iso).atStartOfDay()
    }
}.getOrNull()

/** The ISO text a native input of the same kind writes on desktop: `yyyy-MM-dd`, `yyyy-MM-ddTHH:mm` or `HH:mm`. */
internal fun a2uiFormatIso(date: LocalDate?, time: LocalTime?): String {
    val t = time?.let { String.format(Locale.ROOT, "%02d:%02d", it.hour, it.minute) }
    return when {
        date != null && t != null -> "${date}T$t"
        date != null -> date.toString()
        else -> t ?: ""
    }
}

/**
 * Read-only field (tap) + Material 3 date and/or time dialogs. enableDate defaults on, enableTime off (desktop: date, datetime-local
 * or time). min/max limit the selectable days; ponytail: the time part of min/max is not enforced (upgrade path: validate in the time dialog).
 */
@Composable
private fun InputDateTime(n: A2uiNode) {
    val date = !n.has("enableDate") || n.bool("enableDate")
    val time = n.has("enableTime") && n.bool("enableTime")
    val current = a2uiParseIso(n.string("value"))
    val min = a2uiParseIso(n.string("min"))?.toLocalDate()
    val max = a2uiParseIso(n.string("max"))?.toLocalDate()
    val label = n.string("label")
    val message = n.visibleChecks().firstOrNull()
    var step by remember { mutableIntStateOf(0) } // 0 closed, 1 date dialog, 2 time dialog
    var picked by remember { mutableStateOf<LocalDate?>(null) }
    fun finish(d: LocalDate?, t: LocalTime?) {
        n.write("value", a2uiFormatIso(d, t))
        step = 0
    }
    Box(Modifier.fillMaxWidth()) {
        OutlinedTextField(
            value = if (current == null) "" else a2uiFormatIso(if (date) current.toLocalDate() else null, if (time) current.toLocalTime() else null),
            onValueChange = {},
            readOnly = true,
            enabled = !n.readOnly,
            modifier = Modifier.fillMaxWidth().testTag("a2ui:DateTimeInput.input"),
            label = if (label.isNotEmpty()) { { Text(label) } } else null,
            isError = message != null,
            supportingText = if (message != null) { { Text(message, Modifier.testTag("S6.k3")) } } else null,
        )
        Box(
            Modifier.matchParentSize().testTag("a2ui:DateTimeInput.open")
                .clickable(enabled = !n.readOnly, role = Role.Button) { step = if (date) 1 else 2 },
        )
    }
    if (step == 1) {
        val state = rememberDatePickerState(
            initialSelectedDateMillis = current?.toLocalDate()?.atStartOfDay(ZoneOffset.UTC)?.toInstant()?.toEpochMilli(),
            selectableDates = object : SelectableDates {
                override fun isSelectableDate(utcTimeMillis: Long): Boolean {
                    val d = Instant.ofEpochMilli(utcTimeMillis).atZone(ZoneOffset.UTC).toLocalDate()
                    return (min == null || !d.isBefore(min)) && (max == null || !d.isAfter(max))
                }
            },
        )
        DatePickerDialog(
            onDismissRequest = { step = 0 },
            confirmButton = {
                TextButton(
                    onClick = {
                        val d = state.selectedDateMillis?.let { Instant.ofEpochMilli(it).atZone(ZoneOffset.UTC).toLocalDate() }
                        if (d == null) step = 0 else if (time) { picked = d; step = 2 } else finish(d, null)
                    },
                ) { Text(stringResource(R.string.a2ui_input_ok)) }
            },
            dismissButton = { TextButton({ step = 0 }) { Text(stringResource(R.string.common_cancel)) } },
        ) { DatePicker(state) }
    }
    if (step == 2) {
        val state = rememberTimePickerState(current?.hour ?: 0, current?.minute ?: 0, DateFormat.is24HourFormat(LocalContext.current))
        AlertDialog(
            onDismissRequest = { step = 0 },
            confirmButton = { TextButton({ finish(if (date) picked else null, LocalTime.of(state.hour, state.minute)) }) { Text(stringResource(R.string.a2ui_input_ok)) } },
            dismissButton = { TextButton({ step = 0 }) { Text(stringResource(R.string.common_cancel)) } },
            text = { TimePicker(state) },
        )
    }
}

@Composable
private fun InputForm(n: A2uiNode) {
    val gap = (n.literalInt("gap") ?: 2).coerceIn(0, 12) * 4
    val title = n.string("title")
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(gap.dp)) {
        if (title.isNotEmpty()) Text(title, style = MaterialTheme.typography.titleSmall)
        n.RenderChildren()
    }
}
