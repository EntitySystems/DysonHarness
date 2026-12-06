package com.entitysystems.dyson.remote.conversation

import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.protocol.CurrentModelDto
import com.entitysystems.dyson.remote.protocol.ModelOptionDto

/** The short composer button text: the alias before " · " in "Alias · Provider / slug", plus the effort when one is set. */
internal fun modelButtonText(m: CurrentModelDto): String {
    val name = m.label.substringBefore(" · ").trim().ifEmpty { m.slug }
    return m.effort?.let { "$name · $it" } ?: name
}

/** What the model sheet lists: the server's models, plus the current one if the list somehow omits it. */
internal fun ModelUiState.options(): List<ModelOptionDto> {
    val cur = current ?: return models
    return if (models.any { it.slug == cur.slug }) models else listOf(ModelOptionDto(cur.slug, cur.label, cur.efforts, cur.defaultEffort)) + models
}

/** S6.h: pick a model (radio rows) and an effort (chips for the selected model), then Apply. Errors show inline. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ModelSheet(
    model: ModelUiState,
    onSelect: (String) -> Unit,
    onEffort: (String) -> Unit,
    onApply: () -> Unit,
    onDismiss: () -> Unit,
) {
    val options = model.options()
    val efforts = options.firstOrNull { it.slug == model.selectedSlug }?.efforts.orEmpty()
    val changed = model.selectedSlug != model.current?.slug || model.selectedEffort != model.current?.effort
    ModalBottomSheet(onDismissRequest = onDismiss, modifier = Modifier.testTag("S6.h")) {
        Column(
            Modifier.fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 16.dp).padding(bottom = 16.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(stringResource(R.string.model_sheet_title), Modifier.semantics { heading() }, style = MaterialTheme.typography.titleLarge)
            Column(Modifier.selectableGroup().testTag("S6.h.models")) {
                options.forEach { m ->
                    val selected = m.slug == model.selectedSlug
                    Row(
                        Modifier.fillMaxWidth().heightIn(min = 48.dp).selectable(selected = selected, role = Role.RadioButton, onClick = { onSelect(m.slug) }),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        RadioButton(selected, onClick = null)
                        Text(m.label, Modifier.padding(start = 8.dp), style = MaterialTheme.typography.bodyLarge)
                    }
                }
            }
            if (efforts.isNotEmpty()) {
                Text(stringResource(R.string.model_effort_title), Modifier.semantics { heading() }, style = MaterialTheme.typography.titleSmall)
                Row(Modifier.horizontalScroll(rememberScrollState()).testTag("S6.h.efforts"), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    efforts.forEach { e -> FilterChip(selected = e == model.selectedEffort, onClick = { onEffort(e) }, label = { Text(e) }) }
                }
            }
            if (model.error) {
                Text(stringResource(R.string.model_apply_failed), Modifier.testTag("S6.h.error"), style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.error)
            }
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
                Button(onClick = onApply, enabled = changed && !model.applying && model.selectedSlug != null, modifier = Modifier.testTag("S6.h.apply")) {
                    Text(stringResource(R.string.model_apply))
                }
            }
        }
    }
}
