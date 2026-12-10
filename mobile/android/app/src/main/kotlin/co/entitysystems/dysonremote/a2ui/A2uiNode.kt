package co.entitysystems.dysonremote.a2ui

import androidx.compose.animation.core.Animatable
import androidx.compose.animation.core.tween
import androidx.compose.foundation.layout.Box
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.Stable
import androidx.compose.runtime.State
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import kotlinx.coroutines.delay
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/** The surface's mutable local data model, reset when the agent publishes a new revision (desktop: `remember(revision)`). */
@Stable
class A2uiSurfaceState(initialModel: JsonObject) {
    /** The local data model. Reading it in a composable subscribes to every later write. */
    var model: JsonObject by mutableStateOf(initialModel)
        private set

    /** True after a local edit since the last agent revision: `@checks` messages show only then. */
    var dirty: Boolean by mutableStateOf(false)
        private set

    /**
     * Writes [value] at the absolute JSON [pointer] (A2uiBinding.write rules). [couple]: the C34c single-select question coupling
     * ([A2uiBinding.questionCoupling]). Returns false when the write was rejected.
     */
    fun write(pointer: String, value: JsonElement?, couple: Boolean = false): Boolean {
        val r = if (couple) A2uiBinding.questionCoupling(model, pointer, value, multiSelect = false, hasCustom = true) else A2uiBinding.write(model, pointer, value)
        val result = r as? A2uiWriteResult.Ok ?: return false
        model = result.model
        dirty = true
        return true
    }
}

/** Per-surface data every node shares. Not for renderers; they use [A2uiNode]. */
internal class A2uiHost(
    val data: A2uiSurfaceData,
    val state: A2uiSurfaceState,
    val turnId: String,
    private val ctxState: State<A2uiContext>,
    val renderers: Map<String, A2uiRenderer>,
    val enterDelays: Map<String, Int>,
) {
    val ctx: A2uiContext get() = ctxState.value
}

/**
 * One rendered component and the whole API a group renderer needs. A renderer is `@Composable (A2uiNode) -> Unit`
 * ([A2uiRenderer]); it reads props through the helpers below (which resolve `@path` bindings and functions against this node's
 * template scope and subscribe to the local data model), renders children with [RenderChild] / [RenderChildren], and writes input
 * values with [write]. The frame around it (test tag `a2ui:<Component>`, `@accessibility`, entrance fade, unknown-component card) is
 * added by the host, never by the renderer.
 *
 * Security: prop values are agent strings. Draw them as text only; route funcs through [openFunc]; never build an Intent, URL or
 * file path from them.
 */
@Stable
class A2uiNode internal constructor(
    /** The component id, unique per surface (a template item shares its id with its siblings; tell them apart by [scope]). */
    val id: String,
    /** The raw component JSON: `{ id, component, ...props }`. */
    val props: JsonObject,
    /** Absolute JSON pointer of the current template item, "" outside a template. */
    val scope: String,
    internal val depth: Int,
    /** Rendered inside a Button/Pressable label: a Text draws inline (no block margins). */
    val inline: Boolean,
    internal val host: A2uiHost,
) {
    /** The catalog name, e.g. "Row" (`props["component"]`). */
    val name: String get() = BindingProp.literal(props["component"]) ?: ""

    /** Host callbacks and screen data ([A2uiContext]). */
    val ctx: A2uiContext get() = host.ctx

    /** Turn that holds the surface. */
    val turnId: String get() = host.turnId

    val surfaceId: String get() = host.data.surfaceId

    /** The local data model (snapshot state: reading it subscribes). Do not mutate; use [write]. */
    val model: JsonObject get() = host.state.model

    /** True after a local edit since the last agent revision. */
    val dirty: Boolean get() = host.state.dirty

    /** Inputs and Buttons are disabled: the bound question was answered (here or on the desktop) or an action is in flight. */
    val readOnly: Boolean get() = ctx.answered || ctx.busy

    // ---- props: bindings resolved against this node's scope ----------------------------------------------------------

    /** True when the component has [prop] at all. */
    fun has(prop: String): Boolean = props.containsKey(prop)

    /** Literal or bound string; "" when absent or unresolved. Numbers and booleans give their JSON text. */
    fun string(prop: String): String = str(props[prop])

    /** Literal or bound number (numeric strings parse); null when absent, not a number or not finite. */
    fun number(prop: String): Double? = num(props[prop])

    /** Literal or bound boolean; false when absent or not true. */
    fun bool(prop: String): Boolean = flag(props[prop])

    /** Literal or bound string list (a single string gives one entry). */
    fun stringList(prop: String): List<String> = list(props[prop])

    /** Literal or bound value of any type (a clone-free JSON element), null when unresolved. */
    fun value(prop: String): JsonElement? = A2uiBinding.resolveValue(props[prop], model, scope)

    /** Same as [string] for a nested value (an option's `label`, a table cell, a chart datum). Resolves against this node's scope. */
    fun str(dyn: JsonElement?): String = A2uiBinding.resolveString(dyn, model, scope)
    fun num(dyn: JsonElement?): Double? = A2uiBinding.resolveNumber(dyn, model, scope)
    fun flag(dyn: JsonElement?): Boolean = A2uiBinding.resolveBool(dyn, model, scope)
    fun list(dyn: JsonElement?): List<String> = A2uiBinding.resolveStringList(dyn, model, scope)
    fun valueOf(dyn: JsonElement?): JsonElement? = A2uiBinding.resolveValue(dyn, model, scope)

    /** A plain string literal (an enum prop such as `variant`, `axis`, `tone`), or null when absent or a binding. */
    fun literal(prop: String): String? = BindingProp.literal(props[prop])

    /** A literal finite number prop (`gap`, `padding`, `columns`), or null. */
    fun literalNumber(prop: String): Double? = BindingProp.number(props[prop])

    /** A literal integer prop, or null when absent, not integral or out of Int range. */
    fun literalInt(prop: String): Int? = literalNumber(prop)?.takeIf { it == Math.floor(it) && it >= Int.MIN_VALUE && it <= Int.MAX_VALUE }?.toInt()

    /** A literal boolean prop, or null. */
    fun literalBool(prop: String): Boolean? = BindingProp.bool(props[prop])

    // ---- children ----------------------------------------------------------------------------------------------------

    /**
     * The expanded children under [key] (`children` by default): a static id list inherits this node's [scope]; a template
     * `{componentId, path}` gives one entry per array item (max 200) or object key, each with the item's pointer as scope.
     */
    fun children(key: String = "children"): List<A2uiChildRef> = A2uiBinding.expandChildren(props[key], model, scope)

    /** The single child under [key] (`child` by default: Card, Button, Modal ...), in this node's scope; null when absent. */
    fun child(key: String = "child"): A2uiChildRef? = BindingProp.literal(props[key])?.let { A2uiChildRef(it, scope) }

    /** The component JSON of [childId] (to read its `weight`, `component` ...), or null when it does not exist. */
    fun componentOf(childId: String): JsonObject? = host.data.components[childId]

    /** A direct Row/Column child's validated `weight` (> 0, max 1000), or null. */
    fun weightOf(childId: String): Float? = BindingProp.number(componentOf(childId)?.get("weight"))?.takeIf { it > 0 && it.isFinite() }?.coerceAtMost(1000.0)?.toFloat()

    /**
     * Renders component [id] under [scope] (default: this node's scope). A missing id, or a tree deeper than 16, draws nothing.
     * [modifier] goes on the node frame (use `Modifier.weight(w)` from inside a RowScope/ColumnScope). A known name without a
     * renderer shows the "Shown on desktop" card.
     */
    @Composable
    fun RenderChild(id: String?, modifier: Modifier = Modifier, inline: Boolean = false, scope: String = this.scope) {
        if (id == null || depth >= MAX_DEPTH) return
        val component = host.data.components[id] ?: return
        key(id, scope) {
            val node = remember(host, id, scope, component, inline, depth) { A2uiNode(id, component, scope, depth + 1, inline, host) }
            A2uiNodeFrame(node, modifier)
        }
    }

    @Composable
    fun RenderChild(ref: A2uiChildRef?, modifier: Modifier = Modifier, inline: Boolean = false) {
        if (ref != null) RenderChild(ref.id, modifier, inline, ref.scope)
    }

    /** Renders every entry of [children]`(key)` in order, without a layout of its own (call it inside your Row/Column). */
    @Composable
    fun RenderChildren(key: String = "children") {
        for (ref in children(key)) RenderChild(ref)
    }

    // ---- input writes and checks -------------------------------------------------------------------------------------

    /**
     * Two-way binding: writes [value] at the `@path` of [prop] (relative paths under [scope]) in the local data model and sets
     * [dirty]. No round trip. A literal (unbound) prop is not written; [readOnly] blocks the write. Returns true when written.
     */
    fun write(prop: String, value: JsonElement?): Boolean = writeBinding(props[prop], value)

    /** [write] for a nested binding (e.g. a per-option binding). */
    fun writeBinding(binding: JsonElement?, value: JsonElement?): Boolean {
        if (value == null || readOnly) return false
        val path = A2uiBinding.asString((binding as? JsonObject)?.get("@path")) ?: return false
        return host.state.write(A2uiBinding.absolute(path, scope), value, couple = ctx.questionBound && host.data.singleSelectCustom)
    }

    /** String convenience for text fields. */
    fun write(prop: String, value: String): Boolean = write(prop, JsonPrimitive(value))

    /** Messages of this component's failing `@checks`, in order (empty when all pass). Buttons disable on a non-empty list. */
    fun checks(): List<String> = A2uiBinding.failedChecks(props, model, scope)

    /** [checks] only once the user edited something ([dirty]): what an input shows under itself (S6.k3). */
    fun visibleChecks(): List<String> = if (dirty) checks() else emptyList()

    // ---- actions and context shortcuts -------------------------------------------------------------------------------

    /** The surface answers a question the phone may still answer (C35). False: a Button shows the `a2ui_not_bound` note (S6.k4). */
    val questionBound: Boolean get() = ctx.questionBound

    /** A Button/Pressable may fire now: bound, open, idle, hub wired, no failing `@check` on this component. */
    val actionEnabled: Boolean get() = ctx.onAction != null && ctx.questionBound && !readOnly && checks().isEmpty()

    /** Sends C35 for this component (id + a copy of the local data model). No-op when [actionEnabled] is false. */
    fun performAction() {
        if (actionEnabled) ctx.onAction?.invoke(id, model)
    }

    /** Routes a built-in func key (`open_plan:7`, `open_url:...`) through the host's FuncRouter. Agent strings go nowhere else. */
    fun openFunc(func: String) = ctx.onFunc(func)

    /** QuestionSlot target for a question id: the surface's `embeddedQuestions` entry (C34); null = unknown. */
    fun embeddedQuestion(questionId: String): A2uiEmbeddedQuestion? = host.data.embedded[questionId]

    companion object {
        /** Desktop `DysonA2uiProtocol.MaxTreeDepth`. */
        const val MAX_DEPTH = 16
    }
}

/** Literal-prop readers shared by [A2uiNode] (no binding resolution). */
internal object BindingProp {
    fun literal(node: JsonElement?): String? = A2uiBinding.asString(node)
    fun number(node: JsonElement?): Double? = (node as? JsonPrimitive)?.takeIf { !it.isString }?.content?.toDoubleOrNull()?.takeIf { it.isFinite() }
    fun bool(node: JsonElement?): Boolean? = (node as? JsonPrimitive)?.takeIf { !it.isString }?.content?.let { if (it == "true") true else if (it == "false") false else null }
}

/** The shared frame: `a2ui:<Component>` tag, `@accessibility`, entrance fade, then the renderer or the unknown card. */
@Composable
internal fun A2uiNodeFrame(node: A2uiNode, modifier: Modifier) {
    val render = node.host.renderers[node.name]
    val delayMs = if (node.ctx.live) node.host.enterDelays[node.id] else null
    val animate = rememberA2uiAnimationsEnabled()
    val alpha = remember(node.id) { Animatable(if (delayMs == null || !animate) 1f else 0f) }
    if (delayMs != null && animate) {
        LaunchedEffect(node.id) {
            delay(delayMs.toLong())
            alpha.animateTo(1f, tween(ENTER_MS))
        }
    }
    val a11y = node.props["@accessibility"] as? JsonObject
    var frame = modifier.testTag("a2ui:${node.name}")
    if (alpha.value < 1f) frame = frame.graphicsLayer { this.alpha = alpha.value }
    if (a11y != null) {
        frame = if (node.flag(a11y["hidden"])) {
            frame.clearAndSetSemantics { }
        } else {
            frame.semantics {
                if (a11y.containsKey("label")) contentDescription = node.str(a11y["label"])
                if (a11y.containsKey("description")) stateDescription = node.str(a11y["description"])
                when (BindingProp.literal(a11y["live"])) {
                    "polite" -> liveRegion = LiveRegionMode.Polite
                    "assertive" -> liveRegion = LiveRegionMode.Assertive
                }
            }
        }
    }
    // propagateMinConstraints: a block frame that the parent pins to a width (Grid cell, fillMaxWidth, Row weight) hands that width on
    // to the component, so a Stat/Card/Table fills its cell instead of sizing to its content (desktop: block children stretch).
    // Inline things (Badge, Button, Chip, Text ...) keep their own width.
    Box(frame, propagateMinConstraints = node.name in FILL_BLOCKS) {
        if (render != null) render(node) else A2uiUnknown(node.name)
    }
}

private const val ENTER_MS = 250

/** Containers and cards that stretch to the width their parent gives them unless the spec says otherwise. */
private val FILL_BLOCKS = setOf(
    "Stat", "StatGroup", "Card", "Section", "Column", "Tabs", "Accordion", "Grid", "Flow", "GridItem", "FlowItem", "CarouselItem",
    "Table", "DataTable", "ComparisonTable", "KeyValueList",
)
