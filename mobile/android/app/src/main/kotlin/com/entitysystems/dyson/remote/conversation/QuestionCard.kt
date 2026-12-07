package com.entitysystems.dyson.remote.conversation

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.selection.toggleable
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.Checkbox
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.QuestionDto

/** A question with no answer yet and nothing in flight: the only kind that can be the primary action. */
internal fun QuestionDto.isOpen() = answer == null

/**
 * S6.d4 / S7: a Meta Agent question. [primary] makes Submit a filled Button (the lowest visible open card); other open
 * cards use a tonal one. Single-select: typing a custom answer clears the choice and picking a choice clears the custom text;
 * multi-select keeps both (the server accepts choices plus custom). A change to the choices or flags (a TurnUpserted) resets the in-progress selection.
 */
@Composable
fun QuestionCard(
    question: QuestionDto,
    submitting: Boolean,
    hasError: Boolean,
    primary: Boolean,
    onSubmit: (selected: List<String>, customText: String?) -> Unit,
    modifier: Modifier = Modifier,
    /** False in an agent's read-only log (S10): an open card is shown disabled, with no Submit. */
    interactive: Boolean = true,
) {
    Card(modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 4.dp).testTag("S7")) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text(
                stringResource(R.string.question_label),
                Modifier.testTag("S7.a"),
                style = MaterialTheme.typography.labelMedium,
                color = MaterialTheme.colorScheme.primary,
            )
            LocalMarkdownRenderer.current(question.question, Modifier.testTag("S7.b"))
            val answer = question.answer
            if (answer != null) {
                AnsweredBody(question, answer.selected, answer.customText)
            } else {
                OpenBody(question, submitting, hasError, primary, onSubmit, interactive)
            }
        }
    }
}

@Composable
private fun AnsweredBody(question: QuestionDto, selected: List<String>, customText: String?) {
    Column(Modifier.testTag("S7.f"), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Text(stringResource(R.string.question_answered), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.primary)
        // Read-only: every choice stays listed with the chosen one(s) selected (control state + bold text, not colour alone).
        question.choices.forEach { choice ->
            val chosen = choice in selected
            Row(
                Modifier.fillMaxWidth().heightIn(min = 48.dp).semantics(mergeDescendants = true) {
                    this.selected = chosen
                    role = if (question.multiSelect) Role.Checkbox else Role.RadioButton
                },
                verticalAlignment = Alignment.CenterVertically,
            ) {
                if (question.multiSelect) Checkbox(chosen, onCheckedChange = null) else RadioButton(chosen, onClick = null)
                Text(
                    choice, Modifier.padding(start = 8.dp), style = MaterialTheme.typography.bodyLarge,
                    fontWeight = if (chosen) FontWeight.SemiBold else FontWeight.Normal,
                )
            }
        }
        // A selection the card no longer lists, and the free-text answer.
        selected.filter { it !in question.choices }.forEach { Text("• $it", style = MaterialTheme.typography.bodyMedium) }
        if (!customText.isNullOrBlank()) Text("• $customText", Modifier.testTag("S7.f.custom"), style = MaterialTheme.typography.bodyMedium)
    }
}

@Composable
private fun OpenBody(
    question: QuestionDto,
    submitting: Boolean,
    hasError: Boolean,
    primary: Boolean,
    onSubmit: (List<String>, String?) -> Unit,
    interactive: Boolean,
) {
    var selected by remember(question.id, question.choices, question.multiSelect, question.allowCustomAnswer) { mutableStateOf(emptyList<String>()) }
    var custom by remember(question.id, question.choices, question.multiSelect, question.allowCustomAnswer) { mutableStateOf("") }
    val enabled = interactive && !submitting
    Column(Modifier.selectableGroup().testTag("S7.c")) {
        question.choices.forEach { choice ->
            val checked = choice in selected
            val rowMod = Modifier.fillMaxWidth().heightIn(min = 48.dp)
            Row(
                if (question.multiSelect) {
                    rowMod.toggleable(
                        value = checked,
                        enabled = enabled,
                        role = Role.Checkbox,
                        onValueChange = { on -> selected = if (on) selected + choice else selected - choice },
                    )
                } else {
                    rowMod.selectable(selected = checked, enabled = enabled, role = Role.RadioButton, onClick = { selected = listOf(choice); custom = "" })
                },
                verticalAlignment = Alignment.CenterVertically,
            ) {
                // The row owns the click and semantics; the control is purely visual.
                if (question.multiSelect) Checkbox(checked, onCheckedChange = null, enabled = enabled)
                else RadioButton(checked, onClick = null, enabled = enabled)
                Text(choice, Modifier.padding(start = 8.dp), style = MaterialTheme.typography.bodyLarge)
            }
        }
    }
    if (question.allowCustomAnswer) {
        OutlinedTextField(
            value = custom,
            onValueChange = {
                custom = it.take(MAX_MESSAGE_CHARS)
                // Single-select takes a choice or a custom answer, never both (the server rejects both): typing drops the choice.
                if (!question.multiSelect && custom.isNotBlank()) selected = emptyList()
            },
            enabled = enabled,
            label = { Text(stringResource(R.string.question_other)) },
            modifier = Modifier.fillMaxWidth().testTag("S7.d"),
        )
    }
    if (hasError && !submitting) {
        Text(stringResource(R.string.question_error), Modifier.testTag("S7.f"), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.error)
    }
    if (submitting) {
        Text(stringResource(R.string.question_submitting), Modifier.testTag("S7.f"), style = MaterialTheme.typography.bodyMedium)
    }
    if (!interactive) return
    val canSubmit = enabled && (selected.isNotEmpty() || custom.isNotBlank())
    val submit = { onSubmit(selected, custom.takeIf { it.isNotBlank() }) }
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
        val label = @Composable { Text(stringResource(R.string.question_submit)) }
        if (primary) Button(onClick = submit, enabled = canSubmit, modifier = Modifier.testTag("S7.e"), content = { label() })
        else FilledTonalButton(onClick = submit, enabled = canSubmit, modifier = Modifier.testTag("S7.e"), content = { label() })
    }
}
