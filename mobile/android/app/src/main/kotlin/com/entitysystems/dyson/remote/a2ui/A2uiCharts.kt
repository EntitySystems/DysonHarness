@file:OptIn(ExperimentalLayoutApi::class)

package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextMeasurer
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.drawText
import androidx.compose.ui.text.rememberTextMeasurer
import androidx.compose.ui.unit.IntSize
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.entitysystems.dyson.remote.R
import androidx.compose.ui.res.stringResource
import kotlin.math.atan2
import kotlin.math.floor
import kotlin.math.hypot

/**
 * Slice A4 charts (Chart, BarChart, LineChart, AreaChart, PieChart, Sparkline, Gauge). One Compose [Canvas] draws the numbers
 * of [ChartGeometry]. Mobile limits: a tap (not a hover) shows a value; height 120..480 dp; labels are the engine's English text.
 */
internal val chartRenderers: Map<String, A2uiRenderer> = mapOf(
    "Chart" to { n -> ChartView(n) },
    "BarChart" to { n -> ChartView(n) },
    "LineChart" to { n -> ChartView(n) },
    "AreaChart" to { n -> ChartView(n) },
    "PieChart" to { n -> ChartView(n) },
    "Sparkline" to { n -> ChartView(n) },
    "Gauge" to { n -> ChartView(n) },
)

@Composable
private fun chartPalette(): List<Color> {
    val cs = MaterialTheme.colorScheme
    val dc = com.entitysystems.dyson.remote.ui.theme.LocalDysonColors.current
    return listOf(cs.primary, dc.success, dc.warning, cs.error, cs.tertiary, cs.secondary, dc.accentText, cs.inversePrimary)
}

private fun tinted(base: Color, tone: Int): Color = if (tone <= 0) base else lerp(base, Color.White, (0.3f * tone).coerceAtMost(0.6f))

@Composable
private fun ChartView(n: A2uiNode) {
    val g = remember(n.model, n.props, n.scope) { ChartGeometry.fromComponent(n.props, n.model, n.scope) }
    val palette = chartPalette()
    var picked by remember(g) { mutableStateOf<String?>(null) }
    val a11y = g.accessibleName() + (g.centerText?.let { ": $it" } ?: "")
    Column(Modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(4.dp)) {
        g.title?.let { Text(it, style = MaterialTheme.typography.titleSmall) }
        g.subtitle?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        if (g.isEmpty) {
            Text(
                if (g.message == ChartGeometry.NO_DATA) stringResource(R.string.a2ui_no_data) else g.message ?: stringResource(R.string.a2ui_no_data),
                style = MaterialTheme.typography.bodyMedium, color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        } else {
            val measurer = rememberTextMeasurer()
            val label = TextStyle(fontSize = 10.sp, color = MaterialTheme.colorScheme.onSurfaceVariant)
            val grid = MaterialTheme.colorScheme.outlineVariant
            val track = MaterialTheme.colorScheme.surfaceVariant
            val onSurface = MaterialTheme.colorScheme.onSurface
            val gaugeColor = toneColor(n.literal("tone"))
            val shape = when (g.kind) {
                ChartKind.Sparkline -> Modifier.width(120.dp).height(24.dp)
                ChartKind.Gauge -> Modifier.widthIn(max = 280.dp).fillMaxWidth().aspectRatio(200f / 120f)
                ChartKind.Pie, ChartKind.Donut -> Modifier.widthIn(max = g.height.dp).fillMaxWidth().aspectRatio(1f)
                else -> Modifier.fillMaxWidth().height(g.height.dp)
            }
            Canvas(
                shape
                    .semantics { contentDescription = a11y }
                    .pointerInput(g) {
                        detectTapGestures { at -> picked = hit(g, at, size) }
                    },
            ) {
                when (g.kind) {
                    ChartKind.Gauge -> drawGauge(g, measurer, label, gaugeColor, track, onSurface)
                    ChartKind.Pie, ChartKind.Donut -> drawPie(g, palette)
                    else -> drawCartesian(g, palette, measurer, label, grid)
                }
            }
            picked?.let { Text(it, style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.primary) }
            g.caption?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            if (g.showLegend) {
                FlowRow(horizontalArrangement = Arrangement.spacedBy(12.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                    for (item in g.legend) {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
                            androidx.compose.foundation.layout.Box(
                                Modifier.size(10.dp).clip(CircleShape).background(tinted(palette[item.series % palette.size], item.tone)),
                            )
                            Text(item.label, style = MaterialTheme.typography.labelSmall)
                        }
                    }
                }
            }
        }
        g.truncationNote?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
        g.ignoredNote?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
    }
}

/** Draws [text] with the SVG anchor rule: [x] is the start, middle or end of the text and [y] its baseline. */
private fun DrawScope.drawLabel(measurer: TextMeasurer, t: ChartText, style: TextStyle, sx: Float, sy: Float) {
    val layout = measurer.measure(t.text, style, maxLines = 1)
    val x = (t.x * sx).toFloat() - when (t.anchor) { "middle" -> layout.size.width / 2f; "end" -> layout.size.width.toFloat(); else -> 0f }
    drawText(layout, topLeft = Offset(x, (t.y * sy).toFloat() - layout.firstBaseline))
}

private fun DrawScope.drawCartesian(g: ChartGeometry, palette: List<Color>, measurer: TextMeasurer, label: TextStyle, grid: Color) {
    val sx = (size.width / g.viewW).toFloat()
    val sy = (size.height / g.viewH).toFloat()
    val spark = g.kind == ChartKind.Sparkline
    for (l in g.grid) drawLine(grid, Offset(l.x1.toFloat() * sx, l.y1.toFloat() * sy), Offset(l.x2.toFloat() * sx, l.y2.toFloat() * sy), 1.dp.toPx())
    for (r in g.rects) {
        drawRect(palette[r.series % palette.size], Offset(r.x.toFloat() * sx, r.y.toFloat() * sy), Size(r.w.toFloat() * sx, r.h.toFloat() * sy))
    }
    for (p in g.paths) {
        val color = palette[p.series % palette.size]
        for (run in p.runs) {
            if (run.x.size < 2) continue
            val line = Path()
            for (i in run.x.indices) {
                val px = run.x[i].toFloat() * sx
                val py = run.y[i].toFloat() * sy
                if (i == 0) line.moveTo(px, py) else line.lineTo(px, py)
            }
            if (p.filled) {
                val area = Path()
                area.addPath(line)
                for (i in run.x.indices.reversed()) area.lineTo(run.x[i].toFloat() * sx, run.base[i].toFloat() * sy)
                area.close()
                drawPath(area, color.copy(alpha = 0.25f))
            }
            drawPath(line, color, style = Stroke(width = (if (spark) 1.5f else 2f).dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round))
        }
    }
    for (d in g.dots) drawCircle(palette[d.series % palette.size], 3.dp.toPx(), Offset(d.x.toFloat() * sx, d.y.toFloat() * sy))
    for (t in g.labels) drawLabel(measurer, t, label, sx, sy)
}

private fun DrawScope.drawPie(g: ChartGeometry, palette: List<Color>) {
    val s = (size.width / g.viewW).toFloat()
    val centre = Offset(size.width / 2, size.height / 2)
    val r = g.pieRadius.toFloat() * s
    val inner = g.pieInner.toFloat() * s
    for (a in g.arcs) {
        val color = tinted(palette[a.series % palette.size], a.tone)
        val start = a.start.toFloat() - 90f
        val sweep = a.degrees.toFloat().coerceAtMost(359.99f)
        if (inner > 0f) {
            val mid = (r + inner) / 2
            drawArc(color, start, sweep, false, centre - Offset(mid, mid), Size(2 * mid, 2 * mid), style = Stroke(width = r - inner))
        } else {
            drawArc(color, start, sweep, true, centre - Offset(r, r), Size(2 * r, 2 * r))
        }
    }
}

private fun DrawScope.drawGauge(g: ChartGeometry, measurer: TextMeasurer, label: TextStyle, tone: Color, track: Color, onSurface: Color) {
    val s = (size.width / g.viewW).toFloat()
    val stroke = Stroke(width = 14f * s, cap = StrokeCap.Round)
    val topLeft = Offset(20f * s, 20f * s)
    val box = Size(160f * s, 160f * s)
    drawArc(track, 180f, 180f, false, topLeft, box, style = stroke)
    val fill = (180f * g.gaugeFraction.toFloat())
    if (fill > 0f) drawArc(tone, 180f, fill, false, topLeft, box, style = stroke)
    g.centerText?.let { drawLabel(measurer, ChartText(it, 100.0, 92.0, "middle"), TextStyle(fontSize = 20.sp, color = onSurface), s, s) }
    for (t in g.labels) drawLabel(measurer, t, label, s, s)
}

/** A tap on the canvas -> the text of the touched category, slice or nothing. */
private fun hit(g: ChartGeometry, at: Offset, size: IntSize): String? {
    if (g.isEmpty || size.width == 0 || size.height == 0) return null
    val vx = at.x / size.width * g.viewW
    val vy = at.y / size.height * g.viewH
    return when (g.kind) {
        ChartKind.Gauge, ChartKind.Sparkline -> null
        ChartKind.Pie, ChartKind.Donut -> {
            val dx = vx - g.viewW / 2
            val dy = vy - g.viewH / 2
            if (hypot(dx, dy) > g.pieRadius) return null
            var deg = Math.toDegrees(atan2(dx, -dy))
            if (deg < 0) deg += 360.0
            g.arcs.firstOrNull { deg >= it.start && deg < it.start + it.degrees }?.title
        }
        else -> {
            val n = g.tableRows.size
            if (n == 0) return null
            val along = if (g.horizontal) (vy - g.plotTop) / (g.plotH / n) else (vx - g.plotLeft) / (g.plotW / n)
            val idx = floor(along).toInt()
            if (idx !in 0 until n) return null
            val row = g.tableRows[idx]
            if (g.tableHeader.size <= 2) {
                row[0] + ": " + row.getOrElse(1) { "" }
            } else {
                row[0] + ": " + (1 until row.size).filter { row[it].isNotEmpty() }.joinToString(", ") { g.tableHeader[it] + " " + row[it] }
            }
        }
    }
}
