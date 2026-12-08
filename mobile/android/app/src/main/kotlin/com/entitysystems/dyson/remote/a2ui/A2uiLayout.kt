@file:OptIn(ExperimentalLayoutApi::class, ExperimentalMaterial3Api::class)

package com.entitysystems.dyson.remote.a2ui

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.pager.HorizontalPager
import androidx.compose.foundation.pager.PageSize
import androidx.compose.foundation.pager.rememberPagerState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ArrowDropDown
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.PrimaryScrollableTabRow
import androidx.compose.material3.Tab
import androidx.compose.material3.Text
import androidx.compose.material3.VerticalDivider
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.flow.drop
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive

/**
 * Slice A2 layout group (Row, Column, List, Card, Divider, Box, Grid, GridItem, Flow, FlowItem, Carousel, CarouselItem,
 * CarouselMediaItem, Spacer, Tabs, Section, Accordion). Mobile limits: gap/padding 0..12 map to a 4 dp scale; GridItem/FlowItem
 * rowSpan is ignored; Carousel shows at most 2 items; a Grid has min(columns, width / max(minChildWidth, 120 dp)) columns.
 */
internal val layoutRenderers: Map<String, A2uiRenderer> = mapOf(
    "Row" to { n -> Linear(n, horizontal = true) },
    "Column" to { n -> Linear(n, horizontal = false) },
    "List" to { n -> Linear(n, horizontal = n.literal("direction") == "horizontal", scroll = true) },
    "Box" to { n -> Linear(n, horizontal = n.literal("direction") == "row", wrap = n.bool("wrap")) },
    "Card" to { n ->
        OutlinedCard(Modifier.fillMaxWidth()) {
            Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) { n.Kids(Modifier.fillMaxWidth()) }
        }
    },
    "Divider" to { n ->
        if (n.literal("axis") == "vertical") VerticalDivider(Modifier.fillMaxHeight().heightIn(min = 16.dp)) else HorizontalDivider()
    },
    "Grid" to { n -> GridLike(n, flow = false) },
    "Flow" to { n -> GridLike(n, flow = true) },
    "GridItem" to { n -> ItemBody(n) },
    "FlowItem" to { n -> ItemBody(n) },
    "CarouselItem" to { n -> ItemBody(n) },
    "CarouselMediaItem" to { n ->
        val title = listOf("title", "alt", "description", "caption").map { n.string(it) }.firstOrNull { it.isNotBlank() } ?: ""
        A2uiImagePlaceholder(title, n.string("caption"))
    },
    "Carousel" to { n -> CarouselView(n) },
    "Spacer" to { n -> Spacer(Modifier.size(((n.literalInt("size") ?: 4).coerceIn(1, 12) * 4).dp)) },
    "Tabs" to { n -> TabsView(n) },
    "Section" to { n -> SectionView(n) },
    "Accordion" to { n -> AccordionView(n) },
)

/** `gap` / `padding` 0..12 -> 4 dp steps; anything else null. */
private fun A2uiNode.step(prop: String): Dp? = literalInt(prop)?.takeIf { it in 0..12 }?.let { (it * 4).dp }

private fun hArrangement(justify: String?, gap: Dp): Arrangement.Horizontal = when (justify) {
    "center" -> Arrangement.spacedBy(gap, Alignment.CenterHorizontally)
    "end" -> Arrangement.spacedBy(gap, Alignment.End)
    "spaceBetween" -> Arrangement.SpaceBetween
    "spaceAround" -> Arrangement.SpaceAround
    "spaceEvenly" -> Arrangement.SpaceEvenly
    else -> Arrangement.spacedBy(gap)
}

private fun vArrangement(justify: String?, gap: Dp): Arrangement.Vertical = when (justify) {
    "center" -> Arrangement.spacedBy(gap, Alignment.CenterVertically)
    "end" -> Arrangement.spacedBy(gap, Alignment.Bottom)
    "spaceBetween" -> Arrangement.SpaceBetween
    "spaceAround" -> Arrangement.SpaceAround
    "spaceEvenly" -> Arrangement.SpaceEvenly
    else -> Arrangement.spacedBy(gap)
}

/** `children` when the component has them, else its single `child`; each in [modifier]. */
@Composable
private fun A2uiNode.Kids(modifier: Modifier = Modifier) {
    if (has("children")) for (r in children()) RenderChild(r, modifier) else RenderChild(child(), modifier)
}

/**
 * Row / Column / List / Box. ponytail: a Row never scrolls (children shrink and wrap their text, overflow is clipped); only a
 * horizontal List scrolls. Upgrade path: measure the intrinsic width and scroll when it exceeds the screen. A Column ignores `weight`
 * (it sits in a non-lazy feed item with unbounded height, where a weight would collapse).
 */
@Composable
private fun Linear(n: A2uiNode, horizontal: Boolean, scroll: Boolean = false, wrap: Boolean = false) {
    val refs = n.children()
    val gap = n.step("gap") ?: 0.dp
    val pad = n.step("padding") ?: 0.dp
    val justify = n.literal("justify")
    val align = n.literal("align")
    if (!horizontal) {
        val fill = align == null || align == "stretch"
        Column(
            Modifier.fillMaxWidth().padding(pad),
            vArrangement(justify, gap),
            when (align) {
                "center" -> Alignment.CenterHorizontally
                "end" -> Alignment.End
                else -> Alignment.Start
            },
        ) { refs.forEach { n.RenderChild(it, if (fill) Modifier.fillMaxWidth() else Modifier) } }
        return
    }
    val vertical = when (align) {
        "center" -> Alignment.CenterVertically
        "end" -> Alignment.Bottom
        else -> Alignment.Top
    }
    if (wrap) {
        FlowRow(Modifier.fillMaxWidth().padding(pad), Arrangement.spacedBy(gap), Arrangement.spacedBy(gap)) { refs.forEach { n.RenderChild(it) } }
        return
    }
    // IntrinsicSize.Min asks every child for its intrinsic height, which a BoxWithConstraints/pager child cannot answer (it throws).
    // ponytail: only direct children are checked, so such a component nested deeper (a Card holding a Table) in a stretch Row still
    // throws; upgrade path: a two-pass SubcomposeLayout row instead of intrinsics.
    val stretch = align == "stretch" && refs.none { BindingProp.literal(n.componentOf(it.id)?.get("component")) in NO_INTRINSICS }
    val weights = refs.map { if (scroll) null else n.weightOf(it.id) }
    var mod = Modifier.fillMaxWidth()
    if (stretch) mod = mod.height(IntrinsicSize.Min)
    val scrollState = rememberScrollState()
    if (scroll) mod = mod.horizontalScroll(scrollState)
    Row(mod.padding(pad), hArrangement(justify, gap), vertical) {
        refs.forEachIndexed { i, r ->
            var m: Modifier = weights[i]?.let { Modifier.weight(it) } ?: Modifier
            if (stretch) m = m.fillMaxHeight()
            n.RenderChild(r, m)
        }
    }
}

/** Components built on BoxWithConstraints or a pager (SubcomposeLayout): they cannot report intrinsic sizes. */
private val NO_INTRINSICS = setOf("Table", "DataTable", "ComparisonTable", "Grid", "Flow", "Carousel", "KeyValueList", "ImageGrid", "ImageGallery")

/** GridItem / FlowItem / CarouselItem: their `children`, else the single `child`. */
@Composable
private fun ItemBody(n: A2uiNode) {
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(8.dp)) { n.Kids(Modifier.fillMaxWidth()) }
}

/** Grid / Flow: effective columns = min(columns, width / max(minChildWidth, 120 dp)); minChildWidth defaults to 160, rowSpan is dropped. */
@Composable
private fun GridLike(n: A2uiNode, flow: Boolean) {
    val refs = n.children()
    val gap = n.step("gap") ?: 8.dp
    val pad = n.step("padding") ?: 0.dp
    val explicit = if (flow) null else n.literalInt("columns")?.coerceIn(1, 12)
    BoxWithConstraints(Modifier.fillMaxWidth().padding(pad)) {
        val minChild = maxOf((n.literalInt("minChildWidth") ?: 160).coerceIn(40, 600), 120)
        val fit = (maxWidth.value / minChild).toInt().coerceAtLeast(1)
        val cols = if (explicit != null) minOf(explicit, fit) else fit
        val colWidth = (maxWidth - gap * (cols - 1)) / cols
        FlowRow(Modifier.fillMaxWidth(), Arrangement.spacedBy(gap), Arrangement.spacedBy(gap), maxItemsInEachRow = cols) {
            refs.forEach { r ->
                val comp = n.componentOf(r.id)
                val isItem = BindingProp.literal(comp?.get("component")).let { it == "GridItem" || it == "FlowItem" }
                val span = (if (isItem) BindingProp.number(comp?.get("span"))?.toInt() else null)?.coerceIn(1, cols) ?: 1
                // 0.5 dp less than the exact share: per-item px rounding must never push the last item of a row onto the next one.
                n.RenderChild(r, Modifier.width(colWidth * span + gap * (span - 1) - 0.5.dp))
            }
        }
    }
}

/** HorizontalPager; 1..2 visible items, dots under it. ponytail: with 2 visible the last page scrolls the final item to the left edge. */
@Composable
private fun CarouselView(n: A2uiNode) {
    val refs = n.children()
    if (refs.isEmpty()) return
    val visible = (n.literalInt("visibleItems") ?: 1).coerceIn(1, 2)
    val gap = n.step("gap") ?: 8.dp
    val last = (refs.size - visible).coerceAtLeast(0)
    val initial = (n.number("activeIndex")?.toInt() ?: 0).coerceIn(0, last)
    BoxWithConstraints(Modifier.fillMaxWidth()) {
        val pageWidth = (maxWidth - gap * (visible - 1)) / visible
        val state = rememberPagerState(initial) { refs.size }
        LaunchedEffect(state) { snapshotFlow { state.settledPage }.drop(1).collect { n.write("activeIndex", JsonPrimitive(it)) } }
        Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
            HorizontalPager(state, Modifier.fillMaxWidth(), pageSize = PageSize.Fixed(pageWidth), pageSpacing = gap, verticalAlignment = Alignment.Top) { i ->
                n.RenderChild(refs.getOrNull(i), Modifier.fillMaxWidth())
            }
            if (refs.size > visible) {
                Row(Modifier.fillMaxWidth(), Arrangement.spacedBy(6.dp, Alignment.CenterHorizontally)) {
                    val current = state.currentPage.coerceAtMost(last)
                    for (i in 0..last) {
                        Spacer(
                            Modifier.size(6.dp).clip(CircleShape)
                                .background(if (i == current) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.outlineVariant),
                        )
                    }
                }
            }
        }
    }
}

/** Literal or bound list of objects under [key], wrong-typed items skipped, capped. */
private fun A2uiNode.objects(key: String, max: Int): List<JsonObject> =
    ((props[key] as? JsonArray) ?: (valueOf(props[key]) as? JsonArray))?.filterIsInstance<JsonObject>()?.take(max) ?: emptyList()

@Composable
private fun TabsView(n: A2uiNode) {
    val tabs = n.objects("tabs", 20)
    if (tabs.isEmpty()) return
    var selected by remember(n.host) { mutableIntStateOf((n.number("selectedIndex")?.toInt() ?: 0).coerceIn(0, tabs.lastIndex)) }
    val index = selected.coerceIn(0, tabs.lastIndex)
    Column(Modifier.fillMaxWidth()) {
        PrimaryScrollableTabRow(selectedTabIndex = index, edgePadding = 0.dp) {
            tabs.forEachIndexed { i, t ->
                Tab(
                    selected = i == index,
                    onClick = {
                        selected = i
                        n.write("selectedIndex", JsonPrimitive(i))
                    },
                    text = { Text(n.str(t["title"]), maxLines = 1) },
                )
            }
        }
        Column(Modifier.fillMaxWidth().padding(top = 8.dp)) { n.RenderChild(A2uiBinding.asString(tabs[index]["child"]), Modifier.fillMaxWidth()) }
    }
}

@Composable
private fun SectionView(n: A2uiNode) {
    val gap = n.step("gap") ?: 8.dp
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        if (n.has("eyebrow")) n.string("eyebrow").takeIf { it.isNotEmpty() }?.let {
            Text(it, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.primary)
        }
        Text(n.string("title"), Modifier.semantics { heading() }, style = MaterialTheme.typography.titleMedium)
        if (n.has("description")) n.string("description").takeIf { it.isNotEmpty() }?.let {
            Text(it, style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
        Column(Modifier.fillMaxWidth(), Arrangement.spacedBy(gap)) { n.RenderChildren() }
    }
}

/** Expandable rows. `multiple` false: opening one row closes the others. */
@Composable
private fun AccordionView(n: A2uiNode) {
    val items = n.objects("items", 50)
    val multiple = n.bool("multiple")
    var open by remember(n.host) { mutableStateOf(emptySet<Int>()) }
    Column(Modifier.fillMaxWidth()) {
        items.forEachIndexed { i, item ->
            val expanded = i in open
            Row(
                Modifier.fillMaxWidth().clickable(role = Role.Button) {
                    open = if (expanded) open - i else if (multiple) open + i else setOf(i)
                }.padding(vertical = 12.dp),
                Arrangement.SpaceBetween,
                Alignment.CenterVertically,
            ) {
                Text(n.str(item["title"]), Modifier.weight(1f), style = MaterialTheme.typography.titleSmall)
                Icon(Icons.Filled.ArrowDropDown, null, Modifier.rotate(if (expanded) 180f else 0f))
            }
            AnimatedVisibility(expanded) {
                Column(Modifier.fillMaxWidth().padding(bottom = 12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (item.containsKey("text")) Text(n.str(item["text"]), style = MaterialTheme.typography.bodyMedium)
                    n.RenderChild(A2uiBinding.asString(item["child"]), Modifier.fillMaxWidth())
                }
            }
            if (i < items.lastIndex) HorizontalDivider()
        }
    }
}
