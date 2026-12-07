package com.entitysystems.dyson.remote.a2ui

import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import java.math.BigDecimal
import java.math.RoundingMode
import kotlin.math.PI
import kotlin.math.ceil
import kotlin.math.cos
import kotlin.math.floor
import kotlin.math.log10
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow

/*
 * Kotlin port of the engine's DysonA2uiChart (data extraction, caps), DysonA2uiChartGeometry (scales, ticks, geometry summary)
 * and DysonA2uiMapPlot. Pure and never throws; checked against mobile/contract-fixtures/v1/a2ui-chart-cases.json (same file as C#).
 * The renderer draws these numbers on a Compose Canvas instead of SVG.
 */

enum class ChartKind { Bar, Line, Area, Pie, Donut, Sparkline, Gauge }

/** One plotted series; [values] lines up with [ChartData.categories] (null = no value). */
data class ChartSeries(val key: String, val label: String, val values: List<Double?>)

/** Normalised chart input. [dropped] counts non-finite or non-numeric values; [truncated] is set when a cap cut data. */
data class ChartData(
    val categories: List<String>,
    val series: List<ChartSeries>,
    val dropped: Int,
    val truncated: Boolean,
    val rowsCut: Boolean = false,
    val seriesCut: Boolean = false,
) {
    val isEmpty: Boolean get() = categories.isEmpty() || series.isEmpty() || series.all { s -> s.values.all { it == null } }
}

/** Data extraction and caps (port of `DysonA2uiChart`). */
object A2uiChart {
    const val DEFAULT_SERIES = "value"
    const val MAX_SERIES = 8
    const val MAX_POINTS_PER_SERIES = 500
    const val MAX_POINTS = 2000
    const val MAX_PIE_SLICES = 24

    private val NUMBER = Regex("""[+-]?(\d+\.?\d*|\.\d+)([eE][+-]?\d+)?""")

    /** Series list from a literal `series` array (names or `{key, label?}`); null when absent, bound or empty. */
    fun parseSeries(node: JsonElement?): List<Pair<String, String>>? {
        val array = node as? JsonArray ?: return null
        val list = ArrayList<Pair<String, String>>()
        for (item in array) {
            val key = A2uiBinding.asString(item)
            if (key != null) {
                list.add(key to key)
            } else if (item is JsonObject) {
                val k = A2uiBinding.asString(item["key"]) ?: continue
                list.add(k to (A2uiBinding.asString(item["label"]) ?: k))
            }
        }
        return list.ifEmpty { null }
    }

    /**
     * Index of the first element of a literal data array that breaks a cap (points per series, total points), or null.
     * Counts the points [normalize] would plot: finite values of the selected series only, at most 8 series.
     */
    fun capViolation(data: JsonArray, xKey: String? = null, series: List<Pair<String, String>>? = null): Int? {
        val rows = data.filterIsInstance<JsonObject>()
        if (rows.isEmpty()) return null
        val x = xKey?.takeIf { it.isNotBlank() }
        val playground = series == null && x == null && isPlayground(rows[0])
        val keys = if (playground) emptyList() else selectedKeys(rows, xKeyOf(rows, x), series).take(MAX_SERIES)
        val perSeries = HashMap<String, Int>()
        var total = 0

        fun over(key: String): Boolean {
            if (!perSeries.containsKey(key) && perSeries.size >= MAX_SERIES) return false
            total++
            val n = (perSeries[key] ?: 0) + 1
            perSeries[key] = n
            return n > MAX_POINTS_PER_SERIES || total > MAX_POINTS
        }

        for ((i, el) in data.withIndex()) {
            val row = el as? JsonObject ?: continue
            if (playground) {
                if (number(row["y"]) != null && over(text(row["series"]) ?: DEFAULT_SERIES)) return i
                continue
            }
            for (key in keys) {
                if (row.containsKey(key) && number(row[key]) != null && over(key)) return i
            }
        }
        return null
    }

    /** Pivots [data] (playground `{x,y,series?}` or standard `xKey` + `series`); [pie] reads `{label|name, value}` (max 24 slices). */
    fun normalize(data: JsonElement?, xKey: String? = null, series: List<Pair<String, String>>? = null, pie: Boolean = false): ChartData {
        val rows = (data as? JsonArray)?.filterIsInstance<JsonObject>().orEmpty()
        if (rows.isEmpty()) return ChartData(emptyList(), emptyList(), 0, false)
        var rowsCut = false
        var seriesCut = false
        var dropped = 0
        val categories = ArrayList<String>()
        val byKey = HashMap<String, MutableList<Double?>>()
        val order = ArrayList<String>()
        val labels = HashMap<String, String>()
        val categoryIndex = HashMap<String, Int>()

        fun put(category: String, seriesKey: String, value: Double?) {
            if (value == null) {
                dropped++
                return
            }
            var at = categoryIndex[category]
            if (at == null) {
                if (categories.size >= (if (pie) MAX_PIE_SLICES else MAX_POINTS_PER_SERIES)) {
                    rowsCut = true
                    return
                }
                at = categories.size
                categoryIndex[category] = at
                categories.add(category)
                byKey.values.forEach { it.add(null) }
            }
            var values = byKey[seriesKey]
            if (values == null) {
                if (byKey.size >= MAX_SERIES) {
                    seriesCut = true
                    return
                }
                values = MutableList(categories.size) { null }
                byKey[seriesKey] = values
                order.add(seriesKey)
            }
            values[at] = value
        }

        if (pie) {
            for (row in rows) put(text(row["label"]) ?: text(row["name"]) ?: text(row[xKey ?: "label"]) ?: "", DEFAULT_SERIES, number(row["value"]))
        } else if (series == null && xKey == null && isPlayground(rows[0])) {
            for (row in rows) put(text(row["x"]) ?: "", text(row["series"]) ?: DEFAULT_SERIES, number(row["y"]))
        } else {
            val x = xKeyOf(rows, xKey)
            val keys = selectedKeys(rows, x, series)
            series?.forEach { (key, label) -> labels[key] = label }
            for (row in rows) {
                val category = text(row[x]) ?: ""
                for (key in keys) if (row.containsKey(key)) put(category, key, number(row[key]))
            }
        }

        var total = 0
        val result = ArrayList<ChartSeries>()
        for (key in order) {
            val values = byKey.getValue(key)
            while (values.size < categories.size) values.add(null)
            val count = values.count { it != null }
            if (total + count > MAX_POINTS) {
                seriesCut = true
                break
            }
            total += count
            result.add(ChartSeries(key, labels[key] ?: key, values))
        }
        return ChartData(categories, result, dropped, rowsCut || seriesCut, rowsCut, seriesCut)
    }

    private fun isPlayground(row: JsonObject) = row.containsKey("x") && row.containsKey("y")

    private fun xKeyOf(rows: List<JsonObject>, xKey: String?): String =
        xKey ?: rows[0].entries.firstOrNull { A2uiBinding.asString(it.value) != null }?.key ?: "x"

    private fun selectedKeys(rows: List<JsonObject>, x: String, series: List<Pair<String, String>>?): List<String> =
        if (series != null) series.map { it.first }.distinct() else numericKeys(rows, x)

    private fun numericKeys(rows: List<JsonObject>, xKey: String): List<String> {
        val keys = ArrayList<String>()
        for (row in rows) for ((key, value) in row) if (key != xKey && key !in keys && isNumberKind(value)) keys.add(key)
        return keys
    }

    private fun isNumberKind(e: JsonElement?): Boolean =
        e is JsonPrimitive && e !is JsonNull && !e.isString && e.content != "true" && e.content != "false"

    internal fun text(node: JsonElement?): String? {
        val p = node as? JsonPrimitive ?: return null
        if (p is JsonNull) return null
        return if (p.isString || isNumberKind(p)) p.content else null
    }

    /** Finite double from a JSON number or numeric string; null for NaN, Infinity and everything else. */
    internal fun number(node: JsonElement?): Double? {
        val p = node as? JsonPrimitive ?: return null
        if (p is JsonNull) return null
        val s = p.content.trim()
        if (!p.isString && !isNumberKind(p)) return null
        if (!NUMBER.matches(s)) return null
        return s.toDoubleOrNull()?.takeIf { it.isFinite() }
    }
}

data class ChartAxis(val min: Double, val max: Double, val step: Double, val ticks: List<Double>)
data class ChartLine(val x1: Double, val y1: Double, val x2: Double, val y2: Double)

/** [anchor] is start, middle or end. */
data class ChartText(val text: String, val x: Double, val y: Double, val anchor: String)

/** One unbroken stretch of a line; [base] is the lower edge for filled charts (area, sparkline). */
class ChartRun(val x: DoubleArray, val y: DoubleArray, val base: DoubleArray)
data class ChartPath(val series: Int, val runs: List<ChartRun>, val filled: Boolean)
data class ChartDot(val series: Int, val x: Double, val y: Double, val title: String)
data class ChartRect(val series: Int, val x: Double, val y: Double, val w: Double, val h: Double, val title: String)

/** [start] is degrees clockwise from 12 o'clock; [tone] 0..2 repeats the palette lighter past 8 slices. */
data class ChartArc(val series: Int, val tone: Int, val start: Double, val degrees: Double, val title: String)
data class ChartLegendItem(val series: Int, val tone: Int, val label: String)

/** Map without tiles: markers fitted equirectangular into a 240x140 box (port of `DysonA2uiMapPlot`). */
class MapPlot(val points: List<Pair<Double, Double>>) {
    /** The polyline in input order, as the engine's `x,y x,y` text. */
    val routePoints: String get() = points.joinToString(" ") { ChartGeometry.f(it.first) + "," + ChartGeometry.f(it.second) }

    companion object {
        const val WIDTH = 240
        const val HEIGHT = 140
        private const val PAD = 14.0

        fun build(markers: List<Pair<Double, Double>>): MapPlot {
            if (markers.isEmpty()) return MapPlot(emptyList())
            val minLat = markers.minOf { it.first }
            val maxLat = markers.maxOf { it.first }
            val minLng = markers.minOf { it.second }
            val maxLng = markers.maxOf { it.second }
            // Degrees of longitude shrink with latitude; keep the aspect so the plot is not stretched.
            val scaleX = cos((minLat + maxLat) / 2 * PI / 180)
            val spanX = max((maxLng - minLng) * scaleX, 1e-9)
            val spanY = max(maxLat - minLat, 1e-9)
            val scale = min((WIDTH - 2 * PAD) / spanX, (HEIGHT - 2 * PAD) / spanY)
            val offX = (WIDTH - spanX * scale) / 2
            val offY = (HEIGHT - spanY * scale) / 2
            return MapPlot(markers.map { (lat, lng) ->
                val x = if (maxLng == minLng) WIDTH / 2.0 else offX + (lng - minLng) * scaleX * scale
                val y = if (maxLat == minLat) HEIGHT / 2.0 else offY + (maxLat - lat) * scale
                x to y
            })
        }
    }
}

/**
 * Resolved chart geometry in view-box units ([viewW] x [viewH]); the renderer scales to the canvas. Mirrors the engine record
 * field for field (counts and texts are what the shared fixture compares); coordinates stay numbers.
 */
data class ChartGeometry(
    val kind: ChartKind = ChartKind.Bar,
    val viewW: Double = 480.0,
    val viewH: Double = DEFAULT_HEIGHT.toDouble(),
    val title: String? = null,
    val subtitle: String? = null,
    val isEmpty: Boolean = false,
    val height: Int = DEFAULT_HEIGHT,
    /** Gauge caption (the `label` prop). */
    val caption: String? = null,
    val message: String? = null,
    val truncated: Boolean = false,
    val truncationNote: String? = null,
    val dropped: Int = 0,
    val ignoredNote: String? = null,
    /** Sparkline only: text summary for the accessible name. */
    val description: String? = null,
    val showDots: Boolean = false,
    val showLegend: Boolean = false,
    val grid: List<ChartLine> = emptyList(),
    val labels: List<ChartText> = emptyList(),
    val paths: List<ChartPath> = emptyList(),
    val dots: List<ChartDot> = emptyList(),
    val rects: List<ChartRect> = emptyList(),
    val arcs: List<ChartArc> = emptyList(),
    val legend: List<ChartLegendItem> = emptyList(),
    val tableHeader: List<String> = emptyList(),
    val tableRows: List<List<String>> = emptyList(),
    /** Gauge: filled fraction 0..1 and the centre text. */
    val gaugeFraction: Double = 0.0,
    val centerText: String? = null,
    /** Cartesian plot box and orientation (tap -> category). */
    val plotLeft: Double = 0.0,
    val plotTop: Double = 0.0,
    val plotW: Double = 0.0,
    val plotH: Double = 0.0,
    val horizontal: Boolean = false,
    /** Pie/donut: outer radius, inner radius (0 = pie), centre. */
    val pieRadius: Double = 0.0,
    val pieInner: Double = 0.0,
) {
    /** The aria-label text of the desktop: the title or a fixed kind name, plus the sparkline description. */
    fun accessibleName(): String {
        val name = title ?: when (kind) {
            ChartKind.Pie, ChartKind.Donut -> "Pie chart"
            ChartKind.Gauge -> "Gauge"
            ChartKind.Sparkline -> "Sparkline"
            ChartKind.Line -> "Line chart"
            ChartKind.Area -> "Area chart"
            ChartKind.Bar -> "Bar chart"
        }
        return if (description == null) name else "$name: $description"
    }

    companion object {
        const val PALETTE_SIZE = 8
        const val DEFAULT_HEIGHT = 240
        const val MIN_HEIGHT = 120
        const val MAX_HEIGHT = 480
        const val NO_DATA = "No data"
        private const val WIDTH = 480.0
        private const val SPARK_W = 120.0
        private const val SPARK_H = 24.0
        private const val PIE_SIZE = 200.0
        private const val MAX_LABEL_CHARS = 14

        fun clampHeight(height: Int): Int = height.coerceIn(MIN_HEIGHT, MAX_HEIGHT)

        /** Invariant coordinate text: up to 2 decimals, never "-0", never NaN (the engine's `F`). */
        fun f(v: Double): String {
            if (!v.isFinite()) return "0"
            val r = Math.rint(v * 100) / 100
            if (r == 0.0) return "0"
            return BigDecimal(r).setScale(2, RoundingMode.HALF_UP).stripTrailingZeros().toPlainString()
        }

        /** Chart kind for a component name (and `chartType` for `Chart`); null for non-chart names. */
        fun kindOf(component: String?, chartType: String?): ChartKind? = when (component) {
            "Chart" -> when (chartType) { "line" -> ChartKind.Line; "area" -> ChartKind.Area; "pie" -> ChartKind.Pie; "donut" -> ChartKind.Donut; else -> ChartKind.Bar }
            "BarChart" -> ChartKind.Bar
            "LineChart" -> ChartKind.Line
            "AreaChart" -> ChartKind.Area
            "PieChart" -> ChartKind.Pie
            "Sparkline" -> ChartKind.Sparkline
            "Gauge" -> ChartKind.Gauge
            else -> null
        }

        /** Component JSON + data model to geometry. `data` may be bound. Unknown names give an empty geometry. */
        fun fromComponent(c: JsonObject, model: JsonElement, scope: String): ChartGeometry {
            fun str(p: String) = A2uiBinding.resolveString(c[p], model, scope).takeIf { it.isNotBlank() }
            fun num(p: String) = A2uiBinding.resolveNumber(c[p], model, scope)
            fun flag(p: String) = A2uiBinding.resolveBool(c[p], model, scope)
            var kind = kindOf(A2uiBinding.asString(c["component"]), A2uiBinding.resolveString(c["chartType"], model, scope))
                ?: return empty(ChartKind.Bar, DEFAULT_HEIGHT, null, false, 0)
            val format = str("format")
            val unit = str("unit")
            val title = str("title")
            val subtitle = str("subtitle")
            if (kind == ChartKind.Gauge) {
                return buildGauge(num("value") ?: Double.NaN, num("min") ?: 0.0, num("max") ?: 100.0, format, unit, str("label"))
                    .copy(title = title, subtitle = subtitle)
            }
            val pie = kind == ChartKind.Pie || kind == ChartKind.Donut
            val xKey = str("xKey")
            val series = A2uiChart.parseSeries(A2uiBinding.resolveValue(c["series"], model, scope))
            var raw = A2uiBinding.resolveValue(c["data"], model, scope)
            if (pie) raw = pieRows(raw, xKey, series?.get(0)?.first)
            if (kind == ChartKind.Pie && (num("innerRadius") ?: 0.0) > 0) kind = ChartKind.Donut
            val height = num("height")?.let { Math.rint(it).coerceIn(-1e9, 1e9).toInt() } ?: DEFAULT_HEIGHT
            val options = Options(
                kind, flag("stacked"), A2uiBinding.resolveString(c["layout"], model, scope) == "horizontal", flag("showDots"),
                height, format, unit, if (c.containsKey("showLegend")) flag("showLegend") else null,
            )
            return build(A2uiChart.normalize(raw, xKey, series, pie), options).copy(title = title, subtitle = subtitle)
        }

        class Options(
            val kind: ChartKind,
            val stacked: Boolean = false,
            val horizontal: Boolean = false,
            val showDots: Boolean = false,
            val height: Int = DEFAULT_HEIGHT,
            val format: String? = null,
            val unit: String? = null,
            val showLegend: Boolean? = null,
        )

        fun build(data: ChartData, o: Options): ChartGeometry {
            val height = clampHeight(o.height)
            if (data.isEmpty || o.kind == ChartKind.Gauge) return empty(o.kind, height, data, o.kind == ChartKind.Sparkline, data.dropped)
            return if (o.kind == ChartKind.Pie || o.kind == ChartKind.Donut) pieChart(data, o) else cartesian(data, o, height)
        }

        /** Nice-number axis (Heckbert): about 5 ticks, ends rounded outwards. Non-finite input gives 0..1. */
        fun niceTicks(min: Double, max: Double, maxTicks: Int = 5): ChartAxis {
            var lo0 = min
            var hi0 = max
            if (!lo0.isFinite() || !hi0.isFinite()) { lo0 = 0.0; hi0 = 1.0 }
            if (hi0 < lo0) { val t = lo0; lo0 = hi0; hi0 = t }
            if (hi0 == lo0) {
                if (lo0 == 0.0) hi0 = 1.0 else {
                    val pad = abs(lo0) * 0.5
                    lo0 -= pad
                    hi0 += pad
                }
            }
            val range = niceNum(hi0 - lo0, false)
            val step = niceNum(range / max(1, maxTicks - 1), true)
            val lo = floor(lo0 / step) * step
            val hi = ceil(hi0 / step) * step
            val count = Math.rint((hi - lo) / step).toInt().coerceIn(1, 50)
            val ticks = (0..count).map { Math.rint((lo + it * step) * 1e10) / 1e10 }
            return ChartAxis(ticks.first(), ticks.last(), step, ticks)
        }

        private fun abs(v: Double) = Math.abs(v)

        private fun niceNum(x: Double, round: Boolean): Double {
            val exp = floor(log10(x))
            val fr = x / 10.0.pow(exp)
            val nf = if (round) { if (fr < 1.5) 1 else if (fr < 3) 2 else if (fr < 7) 5 else 10 } else { if (fr <= 1) 1 else if (fr <= 2) 2 else if (fr <= 5) 5 else 10 }
            return nf * 10.0.pow(exp)
        }

        private fun fmt(v: Double, o: Options) = A2uiFormat.number(v, o.format, o.unit)

        private fun short(s: String): String {
            if (s.length <= MAX_LABEL_CHARS) return s
            var cut = MAX_LABEL_CHARS - 1
            if (s[cut - 1].isHighSurrogate()) cut--
            return s.substring(0, cut) + "…"
        }

        private fun tickLabel(v: Double, format: String?): String = when (format) {
            "currency" -> (if (v < 0) "-$" else "$") + A2uiFormat.compact(abs(v))
            "percent" -> A2uiFormat.number(v, "percent")
            else -> A2uiFormat.compact(v)
        }

        /** Standard-shape pie data (`xKey` + a numeric field) becomes `{label, value}` rows; rows that already have `value` pass through. */
        private fun pieRows(data: JsonElement?, xKey: String?, seriesKey: String?): JsonElement? {
            val rows = data as? JsonArray ?: return data
            val first = rows.filterIsInstance<JsonObject>().firstOrNull()
            if (first == null || first.containsKey("value")) return data
            val labelKey = xKey ?: first.entries.firstOrNull { A2uiBinding.asString(it.value) != null }?.key ?: "label"
            val valueKey = seriesKey ?: first.entries.firstOrNull { it.key != labelKey && A2uiChart.number(it.value) != null && !(it.value as JsonPrimitive).isString }?.key
                ?: return data
            return JsonArray(rows.filterIsInstance<JsonObject>().map { JsonObject(mapOf("label" to (it[labelKey] ?: JsonNull), "value" to (it[valueKey] ?: JsonNull))) })
        }

        private fun empty(kind: ChartKind, height: Int, data: ChartData?, spark: Boolean, dropped: Int): ChartGeometry {
            val pie = kind == ChartKind.Pie || kind == ChartKind.Donut
            return ChartGeometry(
                kind = kind, height = height,
                viewW = if (spark) SPARK_W else WIDTH, viewH = if (spark) SPARK_H else height.toDouble(),
                isEmpty = true, message = NO_DATA,
                truncated = data?.truncated ?: false, truncationNote = data?.let { note(it, pie) },
                dropped = dropped, ignoredNote = ignored(dropped, pie),
            )
        }

        private fun ignored(count: Int, pie: Boolean): String? =
            if (count <= 0) null else "$count ${if (count == 1) "value" else "values"} ignored (not a finite number${if (pie) " above zero" else ""})"

        /** What a cap cut: rows past the per-series/slice limit, and/or series past the series/total-point limit. */
        private fun note(data: ChartData, pie: Boolean = false): String? {
            val parts = ArrayList<String>()
            if (data.rowsCut) {
                val n = data.categories.size
                parts.add(if (pie) "only the first $n slices were read" else "showing first $n points")
            }
            if (data.seriesCut) parts.add("series or points beyond the limits (${A2uiChart.MAX_SERIES} series, ${A2uiChart.MAX_POINTS} points) were omitted")
            return if (parts.isEmpty()) null else parts.joinToString("; ")
        }

        private fun cartesian(data: ChartData, o: Options, height: Int): ChartGeometry {
            val kind = o.kind
            val spark = kind == ChartKind.Sparkline
            val series = if (spark) data.series.take(1) else data.series
            val cats = data.categories
            val n = cats.size
            val count = series.size
            val horizontal = kind == ChartKind.Bar && o.horizontal
            val stacked = o.stacked && count > 1 && (kind == ChartKind.Bar || kind == ChartKind.Area)
            val filled = kind == ChartKind.Area || spark

            // lower/upper edge per series and category; null = no value (a gap).
            val lower = Array(count) { arrayOfNulls<Double>(n) }
            val upper = Array(count) { arrayOfNulls<Double>(n) }
            for (i in 0 until n) {
                var pos = 0.0
                var neg = 0.0
                for (s in 0 until count) {
                    val v = series[s].values[i]
                    if (stacked) {
                        val x = v ?: 0.0
                        if (x >= 0) { lower[s][i] = pos; upper[s][i] = pos + x; pos += x } else { lower[s][i] = neg; upper[s][i] = neg + x; neg += x }
                    } else if (v != null) {
                        lower[s][i] = 0.0
                        upper[s][i] = v
                    }
                }
            }
            var lo = Double.MAX_VALUE
            var hi = -Double.MAX_VALUE
            for (row in upper) for (v in row) if (v != null) { lo = min(lo, v); hi = max(hi, v) }
            if (stacked) for (row in lower) for (v in row) if (v != null) { lo = min(lo, v); hi = max(hi, v) }
            if (lo > hi) return empty(kind, height, data, spark, data.dropped)
            if (kind != ChartKind.Line && !spark) { lo = min(lo, 0.0); hi = max(hi, 0.0) }
            val axis = if (spark) ChartAxis(lo, if (hi == lo) lo + 1 else hi, 0.0, emptyList()) else niceTicks(lo, hi)
            val span = axis.max - axis.min

            val w = if (spark) SPARK_W else WIDTH
            val h = if (spark) SPARK_H else height.toDouble()
            val left = if (spark) 2.0 else if (horizontal) 84.0 else 44.0
            val right = if (spark) 2.0 else 12.0
            val top = if (spark) 2.0 else 12.0
            val bottom = if (spark) 2.0 else if (horizontal) 20.0 else 28.0
            val pw = w - left - right
            val ph = h - top - bottom
            fun valueY(v: Double) = top + ph - (v - axis.min) / span * ph
            fun valueX(v: Double) = left + (v - axis.min) / span * pw
            fun catX(i: Int) = left + (i + 0.5) * pw / n
            fun catY(i: Int) = top + (i + 0.5) * ph / n

            val grid = ArrayList<ChartLine>()
            val labels = ArrayList<ChartText>()
            if (!spark) {
                for (t in axis.ticks) {
                    val text = tickLabel(t, o.format)
                    if (horizontal) {
                        val x = valueX(t)
                        grid.add(ChartLine(x, top, x, top + ph))
                        labels.add(ChartText(text, x, h - 6, "middle"))
                    } else {
                        val y = valueY(t)
                        grid.add(ChartLine(left, y, left + pw, y))
                        labels.add(ChartText(text, left - 6, y + 4, "end"))
                    }
                }
                val room = if (horizontal) ph / 16 else pw / 56
                val every = max(1, ceil(n / max(1.0, floor(room))).toInt())
                var i = 0
                while (i < n) {
                    labels.add(if (horizontal) ChartText(short(cats[i]), left - 6, catY(i) + 4, "end") else ChartText(short(cats[i]), catX(i), h - 8, "middle"))
                    i += every
                }
            }

            fun pointTitle(s: Int, i: Int, v: Double) = if (count > 1) "${cats[i]}: ${series[s].label} ${fmt(v, o)}" else "${cats[i]}: ${fmt(v, o)}"

            val paths = ArrayList<ChartPath>()
            val dots = ArrayList<ChartDot>()
            val rects = ArrayList<ChartRect>()
            if (kind == ChartKind.Bar) {
                val band = (if (horizontal) ph else pw) / n
                val group = band * 0.8
                val barW = if (stacked) group else group / count
                for (s in 0 until count) for (i in 0 until n) {
                    val b = upper[s][i] ?: continue
                    val a = lower[s][i] ?: continue
                    if (a == b) continue
                    val along = i * band + (band - group) / 2 + (if (stacked) 0.0 else s * barW)
                    val title = pointTitle(s, i, series[s].values[i] ?: 0.0)
                    val thick = max(0.5, barW - (if (stacked) 0.0 else 1.0))
                    if (horizontal) {
                        val x1 = valueX(a)
                        val x2 = valueX(b)
                        rects.add(ChartRect(s % PALETTE_SIZE, min(x1, x2), top + along, abs(x2 - x1), thick, title))
                    } else {
                        val y1 = valueY(a)
                        val y2 = valueY(b)
                        rects.add(ChartRect(s % PALETTE_SIZE, left + along, min(y1, y2), thick, abs(y2 - y1), title))
                    }
                }
            } else {
                val dotted = o.showDots && !spark && kind == ChartKind.Line
                for (s in 0 until count) {
                    val runs = ArrayList<ChartRun>()
                    val run = ArrayList<Int>()
                    fun flush() {
                        if (run.isEmpty()) return
                        // A one-point run has no segment: draw it as a dot so isolated points stay visible.
                        if (run.size == 1 && !dotted) {
                            val only = run[0]
                            dots.add(ChartDot(s % PALETTE_SIZE, catX(only), valueY(upper[s][only]!!), pointTitle(s, only, series[s].values[only] ?: 0.0)))
                        }
                        runs.add(ChartRun(
                            DoubleArray(run.size) { catX(run[it]) },
                            DoubleArray(run.size) { valueY(upper[s][run[it]]!!) },
                            DoubleArray(run.size) { if (!filled) 0.0 else if (spark) top + ph else valueY(lower[s][run[it]]!!) },
                        ))
                        run.clear()
                    }
                    for (i in 0 until n) {
                        if (upper[s][i] == null) { flush(); continue }
                        run.add(i)
                        if (dotted) dots.add(ChartDot(s % PALETTE_SIZE, catX(i), valueY(upper[s][i]!!), pointTitle(s, i, series[s].values[i] ?: 0.0)))
                    }
                    flush()
                    if (runs.isNotEmpty()) paths.add(ChartPath(s % PALETTE_SIZE, runs, filled))
                }
            }

            val header = listOf("Category") + series.map { it.label }
            val rows = (0 until n).map { i -> listOf(cats[i]) + series.map { s -> s.values[i]?.let { fmt(it, o) } ?: "" } }
            return ChartGeometry(
                kind = kind, viewW = w, viewH = h, height = if (spark) SPARK_H.toInt() else height,
                truncated = data.truncated, truncationNote = note(data), dropped = data.dropped, ignoredNote = ignored(data.dropped, false),
                description = if (spark) sparkDescription(series[0], cats, o) else null,
                showDots = o.showDots, showLegend = !spark && (o.showLegend ?: (count > 1)),
                grid = grid, labels = labels, paths = paths, dots = dots, rects = rects,
                legend = series.mapIndexed { i, s -> ChartLegendItem(i % PALETTE_SIZE, 0, s.label) },
                tableHeader = header, tableRows = rows,
                plotLeft = left, plotTop = top, plotW = pw, plotH = ph, horizontal = horizontal,
            )
        }

        private fun sparkDescription(s: ChartSeries, cats: List<String>, o: Options): String {
            val plotted = s.values.filterNotNull()
            val lastIndex = s.values.indexOfLast { it != null }
            return "${plotted.size} ${if (plotted.size == 1) "point" else "points"}, from ${fmt(plotted.min(), o)} to ${fmt(plotted.max(), o)}, " +
                "last ${cats[lastIndex]}: ${fmt(s.values[lastIndex]!!, o)}"
        }

        private fun pct1(v: Double): String {
            val bd = BigDecimal(v).setScale(1, RoundingMode.HALF_UP)
            return if (bd.signum() == 0) "0" else bd.stripTrailingZeros().toPlainString()
        }

        private fun pieChart(data: ChartData, o: Options): ChartGeometry {
            val radius = PIE_SIZE / 2 - 8
            val inner = radius * 0.58
            val values = data.series[0].values
            val slices = ArrayList<Pair<String, Double>>()
            var dropped = data.dropped
            for (i in values.indices) {
                val v = values[i] ?: continue
                if (v > 0) slices.add(data.categories[i] to v) else dropped++
            }
            val total = slices.sumOf { it.second }
            if (slices.isEmpty() || total <= 0) {
                return empty(o.kind, DEFAULT_HEIGHT, data, false, dropped).copy(height = clampHeight(o.height), viewW = PIE_SIZE, viewH = PIE_SIZE)
            }
            val donut = o.kind == ChartKind.Donut
            val arcs = ArrayList<ChartArc>()
            val legend = ArrayList<ChartLegendItem>()
            val rows = ArrayList<List<String>>()
            var start = 0.0
            for ((k, slice) in slices.withIndex()) {
                val (label, value) = slice
                val degrees = value / total * 360
                val pct = pct1(value / total * 100)
                val text = fmt(value, o)
                arcs.add(ChartArc(k % PALETTE_SIZE, k / PALETTE_SIZE, start, degrees, "$label: $text ($pct%)"))
                legend.add(ChartLegendItem(k % PALETTE_SIZE, k / PALETTE_SIZE, label))
                rows.add(listOf(label, text, "$pct%"))
                start += degrees
            }
            return ChartGeometry(
                kind = o.kind, viewW = PIE_SIZE, viewH = PIE_SIZE, height = clampHeight(o.height),
                truncated = data.truncated, truncationNote = note(data, true), dropped = dropped, ignoredNote = ignored(dropped, true),
                showLegend = o.showLegend ?: true, arcs = arcs, legend = legend,
                tableHeader = listOf("Slice", "Value", "Share"), tableRows = rows,
                pieRadius = radius, pieInner = if (donut) inner else 0.0,
            )
        }

        /** Half-ring gauge (value between min and max). A non-finite value gives the "No data" geometry. */
        fun buildGauge(value: Double, min: Double, max: Double, format: String?, unit: String?, caption: String?): ChartGeometry {
            if (!value.isFinite()) return empty(ChartKind.Gauge, 120, null, false, 1).copy(viewW = 200.0, viewH = 120.0, height = 120)
            val lo = if (min.isFinite()) min else 0.0
            val hi = if (max.isFinite() && max > lo) max else lo + 1
            val fraction = ((value - lo) / (hi - lo)).coerceIn(0.0, 1.0)
            val o = Options(ChartKind.Gauge, format = format, unit = unit)
            return ChartGeometry(
                kind = ChartKind.Gauge, viewW = 200.0, viewH = 120.0, height = 120,
                gaugeFraction = fraction, centerText = fmt(value, o), caption = caption,
                labels = listOf(ChartText(fmt(lo, o), 20.0, 116.0, "middle"), ChartText(fmt(hi, o), 180.0, 116.0, "middle")),
                tableHeader = listOf("Value", "Min", "Max"), tableRows = listOf(listOf(fmt(value, o), fmt(lo, o), fmt(hi, o))),
            )
        }
    }
}
