package com.entitysystems.dyson.remote.a2ui

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlin.math.ceil

/** [color] is the fixed word red, green or accent. */
internal data class TreeTag(val label: String, val color: String)

/** One drawn card; [x] / [y] are dp (= the desktop's px). [level] is the 0-based depth. */
internal data class TreeCard(val id: String, val level: Int, val title: String, val text: String?, val tags: List<TreeTag>, val x: Double, val y: Double)

/** [message] ("Empty tree.") replaces the diagram when set. [links] are polylines in the same space as the cards. */
internal data class TreeLayout(
    val message: String?,
    val horizontal: Boolean,
    val width: Int,
    val height: Int,
    val cards: List<TreeCard>,
    val links: List<List<Pair<Double, Double>>>,
)

/**
 * Port of `DysonA2uiTreeDiagram.Build`: one slot per leaf in preorder, parents centred over their first and last child, fixed
 * 200x112 cards. Never throws: malformed or over-cap input is cut short (the server validated it already).
 * ponytail: unbalanced trees waste width (upgrade: Reingold-Tilford); node cap 100, depth 12, same as desktop.
 */
internal object TreeLayoutBuilder {
    const val MAX_NODES = 100
    const val MAX_DEPTH = 12
    const val MAX_TAGS = 6
    const val CARD_W = 200
    const val CARD_H = 112
    const val GAP_MAIN = 40
    const val GAP_CROSS = 16
    const val EMPTY = "Empty tree."

    private class Flat(val id: String, val level: Int, val title: String, val text: String?, val tags: List<TreeTag>, val parent: Int) {
        var firstChild = -1
        var lastChild = -1
        var slot = 0.0
    }

    fun build(nodes: JsonElement?, horizontal: Boolean): TreeLayout {
        val flat = ArrayList<Flat>()
        if (nodes is JsonArray) visit(nodes, 0, -1, flat)
        if (flat.isEmpty()) return TreeLayout(EMPTY, horizontal, 0, 0, emptyList(), emptyList())

        var next = 0
        for (n in flat) if (n.firstChild < 0) n.slot = (next++).toDouble()
        for (i in flat.indices.reversed()) {
            val n = flat[i]
            if (n.firstChild >= 0) n.slot = (flat[n.firstChild].slot + flat[n.lastChild].slot) / 2
        }

        val xs = DoubleArray(flat.size)
        val ys = DoubleArray(flat.size)
        for (i in flat.indices) {
            val along = flat[i].level * (if (horizontal) CARD_W + GAP_MAIN else CARD_H + GAP_MAIN).toDouble()
            val across = flat[i].slot * (if (horizontal) CARD_H + GAP_CROSS else CARD_W + GAP_CROSS)
            if (horizontal) { xs[i] = along; ys[i] = across } else { xs[i] = across; ys[i] = along }
        }

        val cards = ArrayList<TreeCard>(flat.size)
        val links = ArrayList<List<Pair<Double, Double>>>()
        for (i in flat.indices) {
            val n = flat[i]
            cards += TreeCard(n.id, n.level, n.title, n.text, n.tags, xs[i], ys[i])
            val p = n.parent
            if (p < 0) continue
            links += if (horizontal) {
                val mid = xs[p] + CARD_W + GAP_MAIN / 2.0
                listOf(xs[p] + CARD_W to ys[p] + CARD_H / 2.0, mid to ys[p] + CARD_H / 2.0, mid to ys[i] + CARD_H / 2.0, xs[i] to ys[i] + CARD_H / 2.0)
            } else {
                val mid = ys[p] + CARD_H + GAP_MAIN / 2.0
                listOf(xs[p] + CARD_W / 2.0 to ys[p] + CARD_H, xs[p] + CARD_W / 2.0 to mid, xs[i] + CARD_W / 2.0 to mid, xs[i] + CARD_W / 2.0 to ys[i])
            }
        }
        return TreeLayout(null, horizontal, ceil(xs.max()).toInt() + CARD_W, ceil(ys.max()).toInt() + CARD_H, cards, links)
    }

    private fun visit(list: JsonArray, level: Int, parent: Int, flat: MutableList<Flat>) {
        if (level >= MAX_DEPTH) return
        for (item in list) {
            if (flat.size >= MAX_NODES) return
            val node = item as? JsonObject ?: continue
            val tags = (node["tags"] as? JsonArray).orEmpty().filterIsInstance<JsonObject>().take(MAX_TAGS).map { t ->
                val color = A2uiBinding.asString(t["color"])
                TreeTag(A2uiBinding.asString(t["label"]).orEmpty(), if (color == "red" || color == "green") color else "accent")
            }
            val text = A2uiBinding.asString(node["text"])?.takeIf { it.isNotBlank() }
            val index = flat.size
            flat += Flat(A2uiBinding.asString(node["id"]).orEmpty(), level, A2uiBinding.asString(node["title"]).orEmpty(), text, tags, parent)
            if (parent >= 0) {
                val p = flat[parent]
                if (p.firstChild < 0) p.firstChild = index
                p.lastChild = index
            }
            (node["children"] as? JsonArray)?.let { visit(it, level + 1, index, flat) }
        }
    }
}
