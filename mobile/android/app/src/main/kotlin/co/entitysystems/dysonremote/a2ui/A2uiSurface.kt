package co.entitysystems.dysonremote.a2ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.protocol.DysonJson
import co.entitysystems.dysonremote.protocol.QuestionDto
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/** A parsed C34 surface: components by id, the initial local data model, and the embedded questions. */
internal data class A2uiSurfaceData(
    val surfaceId: String,
    val revision: Int,
    val components: Map<String, JsonObject>,
    val dataModel: JsonObject,
    val lastError: String?,
    val embedded: Map<String, A2uiEmbeddedQuestion>,
    /** C34c single-select question shape: a mutuallyExclusive ChoicePicker at `/selected` plus a TextField at `/custom`. */
    val singleSelectCustom: Boolean = false,
)

/** Parses `TurnDto.a2ui`. Never throws: malformed parts are skipped (a surface without "root" renders nothing). */
internal fun parseA2uiSurface(dto: JsonObject): A2uiSurfaceData {
    val components = LinkedHashMap<String, JsonObject>()
    (dto["components"] as? JsonArray)?.forEach { c ->
        val obj = c as? JsonObject ?: return@forEach
        A2uiBinding.asString(obj["id"])?.let { components[it] = obj }
    }
    val embedded = LinkedHashMap<String, A2uiEmbeddedQuestion>()
    (dto["embeddedQuestions"] as? JsonArray)?.forEach { e ->
        val obj = e as? JsonObject ?: return@forEach
        val id = A2uiBinding.asString(obj["id"]) ?: return@forEach
        val withdrawn = (obj["withdrawn"] as? JsonPrimitive)?.content == "true"
        if (withdrawn) {
            embedded[id] = A2uiEmbeddedQuestion.Withdrawn
        } else {
            runCatching { DysonJson.decodeFromJsonElement(QuestionDto.serializer(), obj) }
                .getOrNull()?.let { embedded[id] = A2uiEmbeddedQuestion.Present(it, obj["card"] as? JsonObject) }
        }
    }
    return A2uiSurfaceData(
        surfaceId = A2uiBinding.asString(dto["surfaceId"]) ?: "",
        revision = (dto["revision"] as? JsonPrimitive)?.content?.toIntOrNull() ?: 0,
        components = components,
        dataModel = dto["dataModel"] as? JsonObject ?: JsonObject(emptyMap()),
        lastError = A2uiBinding.asString(dto["lastError"])?.takeIf { it.isNotBlank() },
        embedded = embedded,
        singleSelectCustom = components.values.any { it.boundAt("ChoicePicker", "/selected") && BindingProp.literal(it["variant"]) == "mutuallyExclusive" } &&
            components.values.any { it.boundAt("TextField", "/custom") },
    )
}

private fun JsonObject.boundAt(name: String, pointer: String) =
    BindingProp.literal(this["component"]) == name && A2uiBinding.asString((this["value"] as? JsonObject)?.get("@path")) == pointer

/**
 * Entrance schedule of one live surface (port of the desktop `A2uiEnter`): component ids in depth-first order from "root", 350 ms
 * apart, at most 40 staggered (later ones appear with the 40th). Button/Pressable/Tabs/Accordion/Carousel/Modal/Popover content
 * is not walked; table sections, rows and cells take no slot.
 */
internal fun a2uiEnterDelays(components: Map<String, JsonObject>): Map<String, Int> {
    val delays = HashMap<String, Int>()
    val visited = HashSet<String>()
    var slots = 0
    fun visit(id: String) {
        val component = components[id]
        if (component == null || !visited.add(id)) return
        val name = BindingProp.literal(component["component"])
        if (name != "TableSection" && name != "TableRow" && name != "TableCell") {
            delays[id] = minOf(slots, MAX_STAGGERED - 1) * STEP_MS
            slots++
        }
        if (name == "Button" || name == "Pressable" || name == "Tabs" || name == "Accordion" ||
            name == "Carousel" || name == "Modal" || name == "Popover"
        ) {
            return
        }
        a2uiChildIds(component).forEach(::visit)
    }
    visit("root")
    return delays
}

private const val STEP_MS = 350
private const val MAX_STAGGERED = 40

/** Every component id [component] references (desktop `DysonA2uiSurfaces.Children`): child, children, tabs, items, Modal parts, Table cells. */
internal fun a2uiChildIds(component: JsonObject): List<String> {
    val ids = ArrayList<String>()
    fun add(e: JsonElement?) = A2uiBinding.asString(e)?.let(ids::add)
    when (BindingProp.literal(component["component"])) {
        "Tabs" -> (component["tabs"] as? JsonArray)?.forEach { add((it as? JsonObject)?.get("child")) }
        "Accordion" -> (component["items"] as? JsonArray)?.forEach { add((it as? JsonObject)?.get("child")) }
        "Modal" -> {
            add(component["trigger"])
            add(component["content"])
        }
        "Table" -> {
            (component["cellComponents"] as? JsonArray)?.forEach(::add)
            (component["columns"] as? JsonArray)?.forEach { add((it as? JsonObject)?.get("componentId")) }
            (component["rows"] as? JsonArray)?.forEach { row ->
                (row as? JsonArray)?.forEach { add((it as? JsonObject)?.get("componentId")) }
            }
        }
    }
    add(component["child"])
    when (val children = component["children"]) {
        is JsonArray -> children.forEach(::add)
        is JsonObject -> add(children["componentId"])
        else -> Unit
    }
    return ids
}

/**
 * Renders one agent-built surface (C34 `TurnDto.a2ui`): root component "root", the local data model (reset on a new revision),
 * the error strip. Tags: `S6.k` the surface, `S6.k2` the error strip. [renderers] defaults to the full registry; tests pass a
 * small map. The host (A1) supplies [ctx] per surface.
 */
@Composable
fun A2uiSurface(
    dto: JsonObject,
    turnId: String,
    ctx: A2uiContext,
    modifier: Modifier = Modifier,
    renderers: Map<String, A2uiRenderer> = A2uiRegistry.renderers,
) {
    val data = remember(dto) { parseA2uiSurface(dto) }
    val state = remember(data.surfaceId, data.revision) { A2uiSurfaceState(data.dataModel) }
    val ctxState = rememberUpdatedState(ctx)
    val delays = remember(data.components) { a2uiEnterDelays(data.components) }
    val host = remember(data, state, turnId, renderers, delays) { A2uiHost(data, state, turnId, ctxState, renderers, delays) }
    val error = data.lastError ?: ctx.error?.takeIf { it.isNotBlank() }
    Column(modifier.testTag("S6.k"), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        if (error != null) {
            Text(
                stringResource(R.string.a2ui_error) + ": " + error,
                Modifier.testTag("S6.k2"),
                color = MaterialTheme.colorScheme.error,
                style = MaterialTheme.typography.bodySmall,
            )
        }
        data.components["root"]?.let { root ->
            val node = remember(host, root) { A2uiNode("root", root, "", 1, false, host) }
            A2uiNodeFrame(node, Modifier)
        }
    }
}

/** A catalog name this build does not draw yet (or an unknown name): a quiet card; the name is agent text, drawn as text only. */
@Composable
internal fun A2uiUnknown(name: String) {
    Column(Modifier.testTag("S6.k1").padding(vertical = 4.dp)) {
        Text(name, style = MaterialTheme.typography.labelMedium)
        Text(
            stringResource(R.string.a2ui_unsupported),
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
    }
}
