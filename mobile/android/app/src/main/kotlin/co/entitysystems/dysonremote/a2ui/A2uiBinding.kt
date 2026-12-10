package co.entitysystems.dysonremote.a2ui

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/** Result of [A2uiBinding.write]: the new data model, or the validation message (the model is then unchanged). */
sealed interface A2uiWriteResult {
    data class Ok(val model: JsonObject) : A2uiWriteResult
    data class Error(val message: String) : A2uiWriteResult
}

/** One expanded child: the component id and the absolute pointer of its template item ("" outside a template). */
data class A2uiChildRef(val id: String, val scope: String)

/**
 * Kotlin port of the engine's `DysonA2uiBinding` (src/Harness/Harness.Engine/A2ui/DysonA2uiBinding.cs). Pure functions; the
 * shared fixture `mobile/contract-fixtures/v1/a2ui-binding-cases.json` pins both implementations to one behaviour.
 * `scope` is the absolute pointer of the current template item ("" at the surface root); relative `@path` values resolve under it.
 * An unresolved path gives "", false, null or an empty list. JSON null is treated as absent, like the desktop's JsonNode null.
 */
object A2uiBinding {
    /** Template expansion cap (the engine's MaxComponentsPerSurface). */
    const val MAX_TEMPLATE_ITEMS = 200

    fun resolveString(dyn: JsonElement?, model: JsonElement, scope: String): String {
        val v = resolveValue(dyn, model, scope)
        return if (v is JsonPrimitive) v.content else "" // string, number and bool give their JSON text
    }

    /** Number literal or bound number; numeric strings parse invariant. Null when absent or not finite. */
    fun resolveNumber(dyn: JsonElement?, model: JsonElement, scope: String): Double? {
        val v = resolveValue(dyn, model, scope) as? JsonPrimitive ?: return null
        val d = if (v.isString) parseDouble(v.content) else if (isBool(v)) null else v.content.toDoubleOrNull()
        return d?.takeIf { it.isFinite() }
    }

    fun resolveBool(dyn: JsonElement?, model: JsonElement, scope: String): Boolean {
        val v = resolveValue(dyn, model, scope)
        return v is JsonPrimitive && !v.isString && v.content == "true"
    }

    fun resolveStringList(dyn: JsonElement?, model: JsonElement, scope: String): List<String> =
        when (val v = resolveValue(dyn, model, scope)) {
            is JsonArray -> v.mapNotNull { asString(it) }
            is JsonPrimitive -> if (v.isString) listOf(v.content) else emptyList()
            else -> emptyList()
        }

    /** Literal -> itself; `{"@path"}` -> the model value (null when unresolved); `{"@call"}` -> [evaluate]. */
    fun resolveValue(dyn: JsonElement?, model: JsonElement, scope: String): JsonElement? {
        if (dyn is JsonObject) {
            asString(dyn["@path"])?.let { return lookup(model, it, scope) }
            if (dyn.containsKey("@call")) return evaluate(dyn, model, scope)
        }
        return dyn.takeUnless { it is JsonNull }
    }

    /**
     * Static ids inherit [scope]; a template `{componentId, path}` yields one entry per array item (cap [MAX_TEMPLATE_ITEMS]) or
     * object key, with the item's absolute pointer as scope.
     */
    fun expandChildren(children: JsonElement?, model: JsonElement, scope: String = ""): List<A2uiChildRef> {
        when (children) {
            is JsonArray -> return children.mapNotNull { id -> asString(id)?.let { A2uiChildRef(it, scope) } }
            is JsonObject -> {
                val componentId = asString(children["componentId"]) ?: return emptyList()
                val path = asString(children["path"]) ?: return emptyList()
                val base = absolute(path, scope).trimEnd('/')
                return when (val found = lookup(model, path, scope)) {
                    is JsonArray -> (0 until minOf(found.size, MAX_TEMPLATE_ITEMS)).map { A2uiChildRef(componentId, "$base/$it") }
                    is JsonObject -> found.keys.map { A2uiChildRef(componentId, "$base/${escape(it)}") }
                    else -> emptyList()
                }
            }
            else -> return emptyList()
        }
    }

    /**
     * A new model with [value] at [pointer]. Missing intermediate objects are created; null deletes the key; "-" appends to an
     * array. "" or "/" replaces the whole model (must be an object, null clears it).
     */
    fun write(model: JsonObject, pointer: String, value: JsonElement?): A2uiWriteResult {
        if (!isPointer(pointer)) return A2uiWriteResult.Error("path must be an RFC 6901 JSON pointer.")
        val v = value.takeUnless { it is JsonNull }
        if (pointer == "" || pointer == "/") {
            return when (v) {
                null -> A2uiWriteResult.Ok(JsonObject(emptyMap()))
                is JsonObject -> A2uiWriteResult.Ok(v)
                else -> A2uiWriteResult.Error("the whole data model must be an object.")
            }
        }
        return try {
            A2uiWriteResult.Ok(setIn(model, segments(pointer), 0, v) as JsonObject)
        } catch (e: BadIndex) {
            A2uiWriteResult.Error("'${e.key}' is not a valid index into the array.")
        }
    }

    /**
     * C34c coupling (desktop `DysonA2uiQuestionBridge`): [write], then on a single-select question with an Other field, non-blank text
     * at `/custom` empties `/selected` and a non-empty pick at `/selected` empties `/custom`, so the answer is never both.
     */
    fun questionCoupling(model: JsonObject, pointer: String, value: JsonElement?, multiSelect: Boolean, hasCustom: Boolean): A2uiWriteResult {
        val written = write(model, pointer, value)
        if (written !is A2uiWriteResult.Ok || multiSelect || !hasCustom) return written
        val text = (value as? JsonPrimitive)?.takeIf { it.isString }?.content
        return when {
            pointer == "/custom" && !text.isNullOrBlank() -> write(written.model, "/selected", JsonArray(emptyList()))
            pointer == "/selected" && ((value as? JsonArray)?.isNotEmpty() == true || !text.isNullOrBlank()) -> write(written.model, "/custom", JsonPrimitive(""))
            else -> written
        }
    }

    /** Messages of the component's `@checks` whose condition is false, in order. */
    fun failedChecks(component: JsonObject, model: JsonElement, scope: String): List<String> {
        val checks = component["@checks"] as? JsonArray ?: return emptyList()
        val failed = ArrayList<String>()
        for (check in checks) {
            val rule = check as? JsonObject ?: continue
            if (resolveBool(rule["condition"], model, scope)) continue
            failed += asString(rule["message"])?.takeIf { it.isNotEmpty() } ?: "Check failed."
        }
        return failed
    }

    /** Kit function call: formatString gives a string; required, length, email and not give a boolean; unknown gives false. */
    fun evaluate(call: JsonObject, model: JsonElement, scope: String): JsonElement? {
        val args = call["args"] as? JsonObject
        val arg = args?.get("value")
        return when (asString(call["@call"])) {
            "formatString" -> JsonPrimitive(format(resolveString(arg, model, scope), model, scope))
            "required" -> JsonPrimitive(
                when (val v = resolveValue(arg, model, scope)) {
                    null -> false
                    is JsonArray -> v.isNotEmpty()
                    is JsonObject -> v.isNotEmpty()
                    is JsonPrimitive -> if (v.isString) v.content.isNotBlank() else true
                },
            )
            "length" -> {
                val length = resolveString(arg, model, scope).length
                val min = longOf(args?.get("min"))
                val max = longOf(args?.get("max"))
                JsonPrimitive((min == null || length >= min) && (max == null || length <= max))
            }
            "email" -> JsonPrimitive(isEmail(resolveString(arg, model, scope)))
            "not" -> JsonPrimitive(!resolveBool(arg, model, scope))
            else -> JsonPrimitive(false)
        }
    }

    /** RFC 6901 pointer: empty or starting with "/"; "~" only as ~0 / ~1. */
    fun isPointer(value: String): Boolean {
        if (value.isNotEmpty() && value[0] != '/') return false
        for (i in value.indices) {
            if (value[i] == '~' && (i + 1 >= value.length || value[i + 1] != '0' && value[i + 1] != '1')) return false
        }
        return true
    }

    /** The absolute pointer of a binding path under [scope] (what [write] and template expansion use). */
    fun absolute(path: String, scope: String): String =
        if (path.startsWith('/')) path else if (path.isEmpty()) scope else "${scope.trimEnd('/')}/$path"

    /** A string JSON value, else null (the engine's `AsString`). */
    fun asString(node: JsonElement?): String? = (node as? JsonPrimitive)?.takeIf { it.isString }?.content

    private fun format(template: String, model: JsonElement, scope: String): String {
        val sb = StringBuilder()
        var i = 0
        while (i < template.length) {
            if (template[i] == '\\' && i + 2 < template.length && template[i + 1] == '$' && template[i + 2] == '{') {
                sb.append("\${")
                i += 3
                continue
            }
            if (template[i] == '$' && i + 1 < template.length && template[i + 1] == '{') {
                val end = template.indexOf('}', i + 2)
                if (end > 0) {
                    val path = template.substring(i + 2, end).trim()
                    sb.append(resolveString(JsonObject(mapOf("@path" to JsonPrimitive(path))), model, scope))
                    i = end + 1
                    continue
                }
            }
            sb.append(template[i])
            i++
        }
        return sb.toString()
    }

    private fun isEmail(value: String): Boolean {
        val at = value.indexOf('@')
        if (at <= 0 || at != value.lastIndexOf('@') || value.any { it.isWhitespace() }) return false
        val domain = value.substring(at + 1)
        val dot = domain.lastIndexOf('.')
        return dot > 0 && dot < domain.length - 1
    }

    private fun isBool(v: JsonPrimitive) = !v.isString && (v.content == "true" || v.content == "false")

    private val numberText = Regex("""[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?""")

    /** Invariant `NumberStyles.Float`: no hex, no "f"/"d" suffix, no NaN/Infinity words (Kotlin's own parser accepts those). */
    private fun parseDouble(text: String): Double? = text.trim().takeIf { numberText.matches(it) }?.toDoubleOrNull()

    /** `TryGetValue<long>`: an integral JSON number literal only (no strings, no "3.0"). */
    private fun longOf(node: JsonElement?): Long? = (node as? JsonPrimitive)?.takeIf { !it.isString }?.content?.toLongOrNull()

    private fun lookup(model: JsonElement, path: String, scope: String): JsonElement? {
        var cur: JsonElement? = model
        for (key in segments(absolute(path, scope))) {
            val c = cur
            cur = when (c) {
                is JsonObject -> c[key]
                is JsonArray -> indexOf(key)?.takeIf { it < c.size }?.let { c[it] }
                else -> null
            }
            if (cur == null || cur is JsonNull) return null
        }
        return cur
    }

    private fun segments(pointer: String): List<String> =
        if (pointer == "" || pointer == "/") emptyList()
        else pointer.substring(1).split('/').map { it.replace("~1", "/").replace("~0", "~") }

    private fun escape(key: String) = key.replace("~", "~0").replace("/", "~1")

    /** Digits only (`NumberStyles.None`), fits an Int. */
    private fun indexOf(key: String): Int? = if (key.isNotEmpty() && key.all { it in '0'..'9' }) key.toIntOrNull() else null

    private class BadIndex(val key: String) : RuntimeException(null, null, false, false)

    private fun isContainer(e: JsonElement?) = e is JsonObject || e is JsonArray

    private fun setIn(node: JsonElement, keys: List<String>, i: Int, value: JsonElement?): JsonElement {
        val key = keys[i]
        val last = i == keys.size - 1
        when (node) {
            is JsonObject -> {
                val m = LinkedHashMap(node)
                if (last) {
                    if (value == null) m.remove(key) else m[key] = value
                } else {
                    val child = m[key].takeIf { isContainer(it) } ?: JsonObject(emptyMap())
                    m[key] = setIn(child, keys, i + 1, value)
                }
                return JsonObject(m)
            }
            is JsonArray -> {
                val at = if (key == "-") node.size else indexOf(key)?.takeIf { it <= node.size } ?: throw BadIndex(key)
                val l = ArrayList(node)
                if (last) {
                    when {
                        value == null -> if (at < l.size) l.removeAt(at)
                        at == l.size -> l.add(value)
                        else -> l[at] = value
                    }
                } else {
                    if (at == l.size) l.add(JsonObject(emptyMap())) else if (!isContainer(l[at])) l[at] = JsonObject(emptyMap())
                    l[at] = setIn(l[at], keys, i + 1, value)
                }
                return JsonArray(l)
            }
            else -> return node
        }
    }
}
