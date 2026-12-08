package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.ui.theme.LocalDysonColors
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlin.math.ceil
import kotlin.math.floor

/**
 * Slice A4 table group (Table, TableSection, TableRow, TableCell, DataTable, ComparisonTable). Mobile limits: a table fills the width
 * it is given and shares it between the columns in proportion to their content (min 80 dp each, [fitColumnWidths]); only when the
 * columns cannot fit (many columns, or an unbounded parent) do they take a fixed 120 dp and scroll horizontally. `rowSpan` is
 * ignored (the text stays); at most 200 rows and 2000 cells are drawn (not lazy); a header row is styled, not pinned.
 * ponytail: rows are composed eagerly (server caps 200 rows / 2000 cells); upgrade path: LazyColumn inside a bounded height.
 */
internal val tableRenderers: Map<String, A2uiRenderer> = mapOf(
    "Table" to { n -> TableView(n) },
    "TableSection" to { n -> TableSectionView(n) },
    "TableRow" to { n -> TableRowView(n) },
    "TableCell" to { n -> TableCellView(n) },
    "DataTable" to { n -> DataTableView(n) },
    "ComparisonTable" to { n -> ComparisonTableView(n) },
)

private const val MAX_COLUMNS = 20
private const val MAX_ROWS = 200
private const val MAX_CELLS = 2000
private val CELL_W = 120.dp
private val MIN_COL_W = 80.dp

/** Width of one cell unit (a colSpan 1 cell) inside a Table built from TableRow/TableCell children. */
private val LocalCellWidth = compositionLocalOf { CELL_W }

/**
 * Column widths that add up to [avail], each at least [MIN_COL_W] and the rest shared by [weights]; null when the columns cannot fit
 * (the caller then uses fixed widths and scrolls). An empty [weights] gives null.
 */
internal fun fitColumnWidths(avail: Dp, weights: List<Int>): List<Dp>? {
    if (weights.isEmpty()) return null
    // 0.5 dp less than the exact share: per-item px rounding must never push the last column past the edge.
    val spare = avail - 0.5.dp - MIN_COL_W * weights.size
    if (spare < 0.dp) return null
    val total = weights.sum().coerceAtLeast(1)
    return weights.map { MIN_COL_W + spare * (it.toFloat() / total) }
}

/** Share of the width a column asks for: the longest of its texts, 6..40 characters. */
private fun columnWeight(texts: List<String>): Int = (texts.maxOfOrNull { it.length } ?: 0).coerceIn(6, 40)

/** A break opportunity after each underscore, so `NS_MEDIA_RETENTION_FAIL` wraps at `_` and not in the middle of a word. */
internal fun softWrapTokens(text: String): String = if ('_' in text) text.replace("_", "_\u200B") else text

// ---- pure helpers (port of DysonA2uiTable) --------------------------------------------------------------------------------

/** A table cell as shown ([text]) and as sorted ([number], null when not numeric). */
internal data class DCell(val text: String, val number: Double?) {
    companion object { val Empty = DCell("", null) }
}

private val NUMBER = Regex("""[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?""")

private fun parseNumber(s: String): Double? = s.trim().takeIf { NUMBER.matches(it) }?.toDoubleOrNull()?.takeIf { it.isFinite() }

/** JSON value -> cell: formatted numbers, `date` format, Yes/No for booleans; null, objects and arrays are empty. */
internal fun display(node: JsonElement?, format: String?): DCell {
    val p = node as? JsonPrimitive ?: return DCell.Empty
    if (p is JsonNull) return DCell.Empty
    if (p.isString) {
        val s = p.content
        if (format == "date") return DCell(A2uiFormat.date(s), null)
        val parsed = parseNumber(s)
        return if ((format == "number" || format == "currency" || format == "percent" || format == "compact") && parsed != null) {
            DCell(A2uiFormat.number(parsed, format), parsed)
        } else {
            DCell(s, parsed)
        }
    }
    return when (p.content) {
        "true" -> DCell("Yes", null)
        "false" -> DCell("No", null)
        else -> p.content.toDoubleOrNull()?.takeIf { it.isFinite() }?.let { DCell(A2uiFormat.number(it, format), it) } ?: DCell.Empty
    }
}

/** Stable permutation of column positions: numeric when every non-empty cell is numeric, else text; empty cells last. */
internal fun sortCells(column: List<DCell>, descending: Boolean): List<Int> {
    var numeric = false
    var text = false
    for (c in column) if (c.number != null) numeric = true else if (c.text.isNotEmpty()) text = true
    val byNumber = numeric && !text
    fun empty(c: DCell) = c.number == null && c.text.isEmpty()
    return column.indices.sortedWith { a, b ->
        val x = column[a]
        val y = column[b]
        val xe = empty(x)
        val ye = empty(y)
        if (xe || ye) return@sortedWith if (xe && ye) a.compareTo(b) else if (xe) 1 else -1
        var c = if (byNumber) x.number!!.compareTo(y.number!!) else x.text.compareTo(y.text, ignoreCase = true)
        if (descending) c = -c
        if (c != 0) c else a.compareTo(b)
    }
}

/** Indexes of rows where any cell contains [query] (ignore case, trimmed). A blank query keeps all. */
internal fun filterRows(rows: List<List<DCell>>, query: String?): List<Int> {
    val needle = query?.trim().orEmpty()
    return rows.indices.filter { r -> needle.isEmpty() || rows[r].any { it.text.contains(needle, ignoreCase = true) } }
}

internal class TablePage(val rows: List<Int>, val matches: Int, val page: Int, val pageCount: Int)

/** Filter, sort by [sortColumn] (out of range = source order), then one page. [pageSize] <= 0 shows everything. */
internal fun queryRows(rows: List<List<DCell>>, query: String?, sortColumn: Int, descending: Boolean, page: Int, pageSize: Int): TablePage {
    var matches = filterRows(rows, query)
    if (sortColumn >= 0 && matches.size > 1) {
        val column = matches.map { rows[it].getOrElse(sortColumn) { DCell.Empty } }
        matches = sortCells(column, descending).map { matches[it] }
    }
    val size = if (pageSize <= 0) maxOf(1, matches.size) else pageSize
    val pageCount = maxOf(1, ceil(matches.size / size.toDouble()).toInt())
    val current = page.coerceIn(0, pageCount - 1)
    val start = minOf(current * size, matches.size)
    val count = minOf(size, matches.size - start)
    return TablePage(matches.subList(start, start + count), matches.size, current, pageCount)
}

// ---- cell building blocks ------------------------------------------------------------------------------------------------------

private val LocalTableHeader = compositionLocalOf { false }

private fun alignOf(name: String): TextAlign? = when (name) {
    "center" -> TextAlign.Center
    "end", "right" -> TextAlign.End
    "start", "left" -> TextAlign.Start
    else -> null
}

private fun Modifier.rowLine(color: Color): Modifier = drawBehind {
    drawLine(color, Offset(0f, size.height), Offset(size.width, size.height), 1.dp.toPx())
}

@Composable
private fun CellText(text: String, header: Boolean, align: TextAlign?, modifier: Modifier = Modifier, maxLines: Int = Int.MAX_VALUE) {
    // No maxLines/ellipsis by default: a cell grows to show its text (desktop does not truncate either). Fixed-height rows pass maxLines.
    Text(
        softWrapTokens(text), modifier, style = MaterialTheme.typography.bodyMedium,
        fontWeight = if (header) FontWeight.SemiBold else FontWeight.Normal, textAlign = align,
        maxLines = maxLines, overflow = TextOverflow.Ellipsis,
    )
}

/**
 * The scroll frame of a table body. [weights] (one per column) give the widths passed to [content]: they fill the available width
 * when the columns fit, else every column is [CELL_W] and the body scrolls horizontally. An unbounded parent (a horizontal List)
 * already scrolls, so the body does not scroll there (a nested horizontalScroll would crash on the infinite width).
 */
@Composable
private fun FitTable(weights: List<Int>, content: @Composable ColumnScope.(List<Dp>) -> Unit) {
    BoxWithConstraints {
        val fit = if (constraints.hasBoundedWidth) fitColumnWidths(maxWidth, weights) else null
        val widths = fit ?: weights.map { CELL_W }
        val scroll = rememberScrollState()
        Column(Modifier.testTag("a2ui:TableBody").then(if (fit != null) Modifier.fillMaxWidth() else if (constraints.hasBoundedWidth) Modifier.horizontalScroll(scroll) else Modifier)) { content(widths) }
    }
}

/** Columns of a Table made of TableSection/TableRow/TableCell children (a row's `label` is one more); 0 when unknown (templates). */
private fun A2uiNode.structuredColumns(): Int {
    fun ids(e: JsonElement?): List<String> = (e as? JsonArray)?.mapNotNull { BindingProp.literal(it) }.orEmpty()
    fun cells(id: String): Int {
        val c = componentOf(id) ?: return 0
        return when (BindingProp.literal(c["component"])) {
            "TableCell" -> (BindingProp.number(c["colSpan"]) ?: 1.0).let { if (it == floor(it)) it.toInt() else 1 }.coerceIn(1, MAX_COLUMNS)
            "TableRow" -> (if (BindingProp.literal(c["label"])?.isNotBlank() == true) 1 else 0) + ids(c["children"]).sumOf(::cells)
            "TableSection" -> ids(c["children"]).maxOfOrNull(::cells) ?: 0
            else -> 0
        }
    }
    return children().maxOfOrNull { cells(it.id) }?.coerceAtMost(MAX_COLUMNS) ?: 0
}

@Composable
private fun CellBox(width: Dp, background: Color = Color.Transparent, content: @Composable () -> Unit) {
    Box(Modifier.width(width).background(background).padding(horizontal = 8.dp, vertical = 6.dp)) { content() }
}

@Composable
private fun headerFill() = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.6f)

private fun A2uiNode.entries(prop: String, max: Int): List<JsonElement> = (value(prop) as? JsonArray)?.take(max).orEmpty()

@Composable
private fun A2uiNode.emptyLabel(): String = string("emptyLabel").ifBlank { stringResource(R.string.a2ui_no_data) }

private class ColSpec(val label: String, val align: TextAlign?, val componentId: String?, val key: String = "", val format: String? = null)

// ---- Table family ----------------------------------------------------------------------------------------------------------------

@Composable
private fun TableView(n: A2uiNode) {
    val caption = n.string("caption")
    val line = MaterialTheme.colorScheme.outlineVariant
    OutlinedCard(Modifier.fillMaxWidth().let { if (caption.isNotBlank()) it.semantics { contentDescription = caption } else it }) {
        if (n.has("children")) {
            val kids = n.children()
            FitTable(List(n.structuredColumns()) { 1 }) { widths ->
                CompositionLocalProvider(LocalTableHeader provides false, LocalCellWidth provides (widths.firstOrNull() ?: CELL_W)) {
                    for (k in kids) n.RenderChild(k)
                }
                if (kids.isEmpty()) CellBox(CELL_W) { CellText(n.emptyLabel(), false, null) }
            }
        } else {
            run {
                val cols = n.entries("columns", MAX_COLUMNS).map { e ->
                    if (e is JsonObject) ColSpec(n.show(e["label"]), alignOf(n.show(e["align"])), n.str(e["componentId"]).ifBlank { null })
                    else ColSpec(display(e, null).text, null, null)
                }
                val rows = ArrayList<List<JsonElement>>()
                var cells = 0
                for (e in n.entries("rows", MAX_ROWS)) {
                    val row = (e as? JsonArray)?.take(MAX_COLUMNS) ?: continue
                    cells += row.size
                    if (cells > MAX_CELLS) break
                    rows.add(row)
                }
                val count = maxOf(cols.size, rows.maxOfOrNull { it.size } ?: 0)
                val weights = List(count) { c ->
                    columnWeight(listOfNotNull(cols.getOrNull(c)?.label) + rows.mapNotNull { it.getOrNull(c) }.map { display(n.valueOf(it), null).text })
                }
                FitTable(weights) { widths ->
                    if (cols.isNotEmpty()) {
                        Row(Modifier.background(headerFill()).rowLine(line)) {
                            cols.forEachIndexed { i, c ->
                                CellBox(widths.getOrElse(i) { CELL_W }) {
                                    if (c.componentId != null) n.RenderChild(c.componentId) else CellText(c.label, true, c.align, Modifier.semantics { heading() })
                                }
                            }
                        }
                    }
                    if (rows.isEmpty()) CellBox(CELL_W) { CellText(n.emptyLabel(), false, null) }
                    for (row in rows) {
                        Row(Modifier.rowLine(line)) {
                            row.forEachIndexed { c, cell ->
                                CellBox(widths.getOrElse(c) { CELL_W }) {
                                    val id = (cell as? JsonObject)?.let { n.str(it["componentId"]) }?.ifBlank { null }
                                    if (id != null) n.RenderChild(id) else CellText(display(n.valueOf(cell), null).text, false, cols.getOrNull(c)?.align)
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun TableSectionView(n: A2uiNode) {
    CompositionLocalProvider(LocalTableHeader provides n.bool("header")) {
        Column { n.RenderChildren() }
    }
}

@Composable
private fun TableRowView(n: A2uiNode) {
    val header = LocalTableHeader.current || n.bool("header")
    val label = n.string("label")
    CompositionLocalProvider(LocalTableHeader provides header) {
        Row(Modifier.then(if (header) Modifier.background(headerFill()) else Modifier).rowLine(MaterialTheme.colorScheme.outlineVariant)) {
            if (label.isNotBlank()) CellBox(LocalCellWidth.current) { CellText(label, true, null) }
            n.RenderChildren()
        }
    }
}

@Composable
private fun TableCellView(n: A2uiNode) {
    val header = LocalTableHeader.current
    val span = ((n.number("colSpan") ?: 1.0).let { if (it == floor(it)) it.toInt() else 1 }).coerceIn(1, MAX_COLUMNS)
    val inner = n.child()
    CellBox(LocalCellWidth.current * span) {
        if (inner != null) n.RenderChild(inner) else CellText(n.string("text"), header, null)
    }
}

// ---- DataTable -----------------------------------------------------------------------------------------------------------------------

@Composable
private fun DataTableView(n: A2uiNode) {
    val cols = n.entries("columns", MAX_COLUMNS).mapNotNull { e ->
        val o = e as? JsonObject ?: return@mapNotNull null
        val format = n.show(o["format"])
        var align = n.show(o["align"])
        if (align.isEmpty() && (format == "number" || format == "currency" || format == "percent" || format == "compact")) align = "end"
        ColSpec(n.show(o["label"]), alignOf(align), null, n.str(o["key"]), format)
    }
    val rows = n.entries("rows", MAX_ROWS).filterIsInstance<JsonObject>().map { row ->
        cols.map { c -> display(if (c.key.isNotEmpty()) row[c.key] else null, c.format) }
    }
    var query by remember(n.id, n.scope) { mutableStateOf("") }
    var sort by remember(n.id, n.scope) { mutableIntStateOf(-1) }
    var desc by remember(n.id, n.scope) { mutableStateOf(false) }
    var pageIx by remember(n.id, n.scope) { mutableIntStateOf(0) }
    val pageSize = n.number("pageSize")?.takeIf { it == floor(it) }?.toInt()?.coerceIn(1, 100) ?: 0
    val page = queryRows(rows, query, if (sort < cols.size) sort else -1, desc, pageIx, pageSize)
    val line = MaterialTheme.colorScheme.outlineVariant
    val filter = stringResource(R.string.a2ui_filter_rows)
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        val title = n.string("title")
        if (title.isNotBlank()) Text(title, style = MaterialTheme.typography.titleSmall, modifier = Modifier.semantics { heading() })
        if (n.bool("searchable")) {
            OutlinedTextField(
                query, { query = it.take(100); pageIx = 0 }, Modifier.fillMaxWidth(), singleLine = true,
                label = { Text(filter) },
            )
        }
        OutlinedCard(Modifier.fillMaxWidth()) {
            val weights = List(cols.size) { c -> columnWeight(listOf(cols[c].label) + rows.map { it[c].text }) }
            FitTable(weights) { widths ->
                Row(Modifier.background(headerFill()).rowLine(line)) {
                    cols.forEachIndexed { i, c ->
                        CellBox(widths[i]) {
                            val mark = if (sort != i) "" else if (desc) " ▼" else " ▲"
                            CellText(
                                c.label + mark, true, c.align,
                                Modifier.fillMaxWidth().semantics { role = Role.Button }.clickable {
                                    if (sort == i) desc = !desc else { sort = i; desc = false }
                                    pageIx = 0
                                },
                            )
                        }
                    }
                }
                if (page.rows.isEmpty()) {
                    CellBox(widths.fold(0.dp) { a, b -> a + b }.coerceAtLeast(CELL_W)) {
                        CellText(if (query.isNotEmpty()) stringResource(R.string.a2ui_no_rows) else n.emptyLabel(), false, null)
                    }
                }
                for (r in page.rows) {
                    Row(Modifier.rowLine(line)) {
                        cols.forEachIndexed { c, spec -> CellBox(widths[c]) { CellText(rows[r][c].text, false, spec.align) } }
                    }
                }
            }
        }
        if (page.pageCount > 1) {
            Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween, verticalAlignment = Alignment.CenterVertically) {
                TextButton({ pageIx = page.page - 1 }, enabled = page.page > 0) { Text(stringResource(R.string.a2ui_previous)) }
                Text(
                    stringResource(R.string.a2ui_page_of, page.page + 1, page.pageCount, page.matches),
                    style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                TextButton({ pageIx = page.page + 1 }, enabled = page.page < page.pageCount - 1) { Text(stringResource(R.string.a2ui_next)) }
            }
        }
    }
}

// ---- ComparisonTable -------------------------------------------------------------------------------------------------------------------

@Composable
private fun ComparisonTableView(n: A2uiNode) {
    val options = n.stringList("options").take(8)
    val highlight = n.number("highlight")?.takeIf { it == floor(it) }?.toInt()?.takeIf { it >= 0 && it < options.size } ?: -1
    val rows = n.entries("rows", 50).filterIsInstance<JsonObject>()
    val line = MaterialTheme.colorScheme.outlineVariant
    val tint = MaterialTheme.colorScheme.primary.copy(alpha = 0.12f)
    val ok = LocalDysonColors.current.success
    val no = MaterialTheme.colorScheme.error
    val rowH = 56.dp // two bodyMedium lines + 8 dp padding; longer cell text ends in an ellipsis
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        val title = n.string("title")
        if (title.isNotBlank()) Text(title, style = MaterialTheme.typography.titleSmall, modifier = Modifier.semantics { heading() })
        OutlinedCard(Modifier.fillMaxWidth()) {
          BoxWithConstraints {
            // The options share what the frozen feature column leaves; they only scroll when 100 dp each does not fit.
            val bounded = constraints.hasBoundedWidth
            val optW = if (options.isEmpty() || !bounded) 100.dp else maxOf(100.dp, (maxWidth - 112.dp - 0.5.dp) / options.size)
            Row {
                // Frozen feature column; the options scroll beside it. Rows have one fixed height so both sides line up.
                Column(Modifier.width(112.dp)) {
                    Box(Modifier.height(rowH).background(headerFill()).padding(8.dp).rowLine(line), contentAlignment = Alignment.CenterStart) {
                        CellText(stringResource(R.string.a2ui_feature), true, null, maxLines = 2)
                    }
                    for (r in rows) {
                        Box(Modifier.height(rowH).padding(horizontal = 8.dp).rowLine(line), contentAlignment = Alignment.CenterStart) {
                            CellText(n.show(r["feature"]), true, null, maxLines = 2)
                        }
                    }
                }
                val optScroll = rememberScrollState()
                Column(if (bounded) Modifier.horizontalScroll(optScroll) else Modifier) {
                    Row(Modifier.background(headerFill()).rowLine(line)) {
                        options.forEachIndexed { i, o ->
                            Box(Modifier.width(optW).height(rowH).background(if (i == highlight) tint else Color.Transparent).padding(8.dp), contentAlignment = Alignment.CenterStart) {
                                CellText(o, true, null, maxLines = 2)
                            }
                        }
                    }
                    for (r in rows) {
                        val values = n.valueOf(r["values"]) as? JsonArray
                        Row(Modifier.rowLine(line)) {
                            options.forEachIndexed { i, _ ->
                                val v = values?.getOrNull(i)
                                Box(Modifier.width(optW).height(rowH).background(if (i == highlight) tint else Color.Transparent).padding(8.dp), contentAlignment = Alignment.CenterStart) {
                                    val flag = (v as? JsonPrimitive)?.takeIf { !it.isString && it !is JsonNull }?.content
                                    when (flag) {
                                        "true" -> Text("✓", color = ok, fontWeight = FontWeight.Bold, modifier = Modifier.semantics { contentDescription = "Yes" })
                                        "false" -> Text("✕", color = no, fontWeight = FontWeight.Bold, modifier = Modifier.semantics { contentDescription = "No" })
                                        else -> CellText(display(v, null).text, false, null, maxLines = 2)
                                    }
                                }
                            }
                        }
                    }
                }
            }
          }
        }
    }
}
