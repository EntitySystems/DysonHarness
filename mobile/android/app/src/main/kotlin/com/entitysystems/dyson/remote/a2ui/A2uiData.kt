@file:OptIn(ExperimentalLayoutApi::class)

package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.ui.platform.testTag
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.GenericShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Star
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.clearAndSetSemantics
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.entitysystems.dyson.remote.R
import com.entitysystems.dyson.remote.ui.theme.LocalDysonColors
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import java.math.BigDecimal
import java.math.RoundingMode
import kotlin.math.hypot

/**
 * Slice A4 data group (ListItem, Stat, StatGroup, KeyValueList, Timeline, Progress, RadialProgress, Rating, TagList, Avatar,
 * AvatarGroup, Agenda, Map). Mobile limits: avatar images are never loaded (initials only); Map draws the relative positions of the
 * markers without tiles; a Timeline icon is a small glyph next to the title; KeyValueList uses 1 column below 600 dp.
 */
internal val dataRenderers: Map<String, A2uiRenderer> = mapOf(
    "ListItem" to { n -> ListItemView(n) },
    "Stat" to { n -> StatCard(n, n.props) },
    "StatGroup" to { n -> StatGroupView(n) },
    "KeyValueList" to { n -> KeyValueListView(n) },
    "Timeline" to { n -> TimelineView(n) },
    "Progress" to { n -> ProgressView(n) },
    "RadialProgress" to { n -> RadialProgressView(n) },
    "Rating" to { n -> RatingView(n) },
    "TagList" to { n -> TagListView(n) },
    "Avatar" to { n -> AvatarView(n) },
    "AvatarGroup" to { n -> AvatarGroupView(n) },
    "Agenda" to { n -> AgendaView(n) },
    "Map" to { n -> MapView(n) },
)

// ---- shared helpers (also used by A2uiTables.kt and A2uiCharts.kt) ----------------------------------------------------------

/** Tone name -> theme colour; [fallback] for no or an unknown tone. */
@Composable
internal fun toneColor(tone: String?, fallback: Color = MaterialTheme.colorScheme.primary): Color = when (tone) {
    "positive", "success" -> LocalDysonColors.current.success
    "negative", "danger", "error" -> MaterialTheme.colorScheme.error
    "warning" -> LocalDysonColors.current.warning
    "info", "accent" -> MaterialTheme.colorScheme.primary
    "discovery", "secondary" -> MaterialTheme.colorScheme.tertiary
    else -> fallback
}

/** Text of a nested value, shown like a table cell (numbers grouped, bools Yes/No). */
internal fun A2uiNode.show(dyn: JsonElement?): String = display(valueOf(dyn), null).text

private fun A2uiNode.objects(prop: String, max: Int): List<JsonObject> =
    (value(prop) as? JsonArray)?.filterIsInstance<JsonObject>()?.take(max).orEmpty()

private fun A2uiNode.shown(prop: String): String = display(value(prop), null).text

/** First letter or digit of each of the first two words, upper-cased; "?" if none. */
internal fun initials(name: String): String {
    val s = name.trim().split(Regex("\\s+")).filter { it.isNotEmpty() }.take(2)
        .mapNotNull { w -> w.firstOrNull { it.isLetterOrDigit() } }.joinToString("") { it.uppercaseChar().toString() }
    return s.ifEmpty { "?" }
}

/** FNV-1a 32-bit over the trimmed, lower-cased name, modulo 6 (same colour as the desktop avatar). */
internal fun colorIndex(name: String): Int {
    var hash = 2166136261L
    for (ch in name.trim().lowercase()) hash = ((hash xor ch.code.toLong()) * 16777619L) and 0xFFFFFFFFL
    return (hash % 6).toInt()
}

internal fun clampNum(v: Double, lo: Double, hi: Double): Double = if (v.isNaN()) lo else v.coerceIn(lo, hi)

/** Per star 0 empty, 1 half, 2 full (half stars round half away from zero on the doubled value). */
internal fun stars(value: Double): List<Int> {
    val halves = Math.floor(clampNum(value, 0.0, 5.0) * 2 + 0.5).toInt()
    return List(5) { i -> if (halves >= (i + 1) * 2) 2 else if (halves == 2 * i + 1) 1 else 0 }
}

private fun normalizeStatus(raw: String): String = when (raw.trim().lowercase()) {
    "done", "complete", "completed", "success" -> "done"
    "active", "current", "running", "in_progress" -> "active"
    "pending", "upcoming", "todo" -> "pending"
    "error", "failed", "failure" -> "error"
    "warning" -> "warning"
    else -> "default"
}

@Composable
private fun Heading(text: String) {
    if (text.isNotBlank()) Text(text, style = MaterialTheme.typography.titleSmall, modifier = Modifier.semantics { heading() })
}

@Composable
private fun muted() = MaterialTheme.colorScheme.onSurfaceVariant

// ---- ListItem / Stat / StatGroup / KeyValueList --------------------------------------------------------------------------

@Composable
private fun ListItemView(n: A2uiNode) {
    Row(Modifier.fillMaxWidth().padding(vertical = 6.dp), horizontalArrangement = Arrangement.spacedBy(12.dp), verticalAlignment = Alignment.CenterVertically) {
        if (n.has("icon")) Icon(A2uiIcons.get(n.string("icon")), null, Modifier.size(20.dp), tint = MaterialTheme.colorScheme.primary)
        Column(Modifier.weight(1f)) {
            Text(n.string("label"), style = MaterialTheme.typography.bodyLarge)
            val description = n.string("description")
            if (description.isNotBlank()) Text(description, style = MaterialTheme.typography.bodySmall, color = muted())
            n.RenderChildren()
        }
        val value = n.shown("value")
        if (value.isNotBlank()) Text(value, style = MaterialTheme.typography.bodyMedium, color = muted())
    }
}

/** One stat; [o] is the component itself (Stat) or an item of a StatGroup. */
@Composable
private fun StatCard(n: A2uiNode, o: JsonObject, modifier: Modifier = Modifier) {
    val trend = n.str(o["trend"])
    val tone = n.str(o["tone"]).ifBlank { null }
    val delta = n.str(o["delta"])
    val caption = n.str(o["caption"])
    val trendColor = toneColor(tone, when (trend) { "up" -> LocalDysonColors.current.success; "down" -> MaterialTheme.colorScheme.error; else -> muted() })
    OutlinedCard(modifier.testTag("a2ui:StatCard")) {
        // No fillMaxWidth: the frame's propagateMinConstraints already hands a pinned cell width down; in a StatGroup FlowRow it would
        // take the whole row.
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                if (o.containsKey("icon")) Icon(A2uiIcons.get(n.str(o["icon"])), null, Modifier.size(16.dp), tint = toneColor(tone))
                Text(n.str(o["label"]), style = MaterialTheme.typography.labelMedium, color = muted())
            }
            Text(n.show(o["value"]), style = MaterialTheme.typography.headlineSmall)
            if (delta.isNotBlank() || trend.isNotBlank()) {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(2.dp)) {
                    val arrow = when (trend) { "up" -> "arrow-up"; "down" -> "arrow-down"; else -> "minus" }
                    Icon(A2uiIcons.get(arrow), null, Modifier.size(14.dp), tint = trendColor)
                    Text(delta, style = MaterialTheme.typography.labelMedium, color = trendColor)
                }
            }
            if (caption.isNotBlank()) Text(caption, style = MaterialTheme.typography.bodySmall, color = muted())
        }
    }
}

@Composable
private fun StatGroupView(n: A2uiNode) {
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Heading(n.string("title"))
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            for (o in n.objects("items", 12)) StatCard(n, o, Modifier.widthIn(min = 140.dp))
        }
    }
}

@Composable
private fun KeyValueListView(n: A2uiNode) {
    val items = n.objects("items", 100)
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Heading(n.string("title"))
        BoxWithConstraints(Modifier.fillMaxWidth()) {
            val columns = if (maxWidth < 600.dp) 1 else (n.literalInt("columns") ?: 1).coerceIn(1, 3)
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                for (rowItems in items.chunked(columns)) {
                    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                        for (o in rowItems) {
                            Column(Modifier.weight(1f)) {
                                Text(n.str(o["label"]), style = MaterialTheme.typography.labelMedium, color = muted())
                                Text(n.show(o["value"]), style = MaterialTheme.typography.bodyMedium)
                                val hint = n.str(o["hint"])
                                if (hint.isNotBlank()) Text(hint, style = MaterialTheme.typography.bodySmall, color = muted())
                            }
                        }
                        repeat(columns - rowItems.size) { Spacer(Modifier.weight(1f)) }
                    }
                }
            }
        }
    }
}

// ---- Timeline -----------------------------------------------------------------------------------------------------------------

@Composable
private fun TimelineView(n: A2uiNode) {
    val items = n.objects("items", 100)
    val rail = MaterialTheme.colorScheme.outlineVariant
    val dc = LocalDysonColors.current
    val cs = MaterialTheme.colorScheme
    Column {
        Heading(n.string("title"))
        items.forEachIndexed { i, o ->
            val status = normalizeStatus(n.str(o["status"]))
            val dot = when (status) {
                "done" -> dc.success
                "active" -> cs.primary
                "error" -> cs.error
                "warning" -> dc.warning
                else -> cs.outline
            }
            val last = i == items.lastIndex
            Row(Modifier.fillMaxWidth().height(IntrinsicSize.Min), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Box(
                    Modifier.width(16.dp).fillMaxHeight().drawBehind {
                        val x = size.width / 2
                        val y = 10.dp.toPx()
                        if (!last) drawLine(rail, Offset(x, y), Offset(x, size.height), 2.dp.toPx())
                        drawCircle(dot, if (status == "active") 6.dp.toPx() else 5.dp.toPx(), Offset(x, y), style = if (status == "pending") Stroke(2.dp.toPx()) else androidx.compose.ui.graphics.drawscope.Fill)
                    },
                )
                Column(Modifier.weight(1f).padding(bottom = if (last) 0.dp else 12.dp)) {
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                        if (o.containsKey("icon")) Icon(A2uiIcons.get(n.str(o["icon"])), null, Modifier.size(16.dp), tint = dot)
                        Text(n.str(o["title"]), style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Medium)
                    }
                    val time = n.str(o["time"])
                    if (time.isNotBlank()) Text(time, style = MaterialTheme.typography.labelSmall, color = muted())
                    val description = n.str(o["description"])
                    if (description.isNotBlank()) Text(description, style = MaterialTheme.typography.bodySmall, color = muted())
                }
            }
        }
    }
}

// ---- Progress / RadialProgress / Rating -------------------------------------------------------------------------------------

@Composable
private fun ProgressView(n: A2uiNode) {
    val v = clampNum(n.number("value") ?: 0.0, 0.0, 100.0)
    val color = toneColor(n.string("tone").ifBlank { null })
    Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) {
            Text(n.string("label"), style = MaterialTheme.typography.labelLarge)
            Text(A2uiFormat.number(v, "percent"), style = MaterialTheme.typography.labelLarge, color = muted())
        }
        LinearProgressIndicator(progress = { (v / 100).toFloat() }, Modifier.fillMaxWidth(), color = color, trackColor = MaterialTheme.colorScheme.surfaceVariant)
        val caption = n.string("caption")
        if (caption.isNotBlank()) Text(caption, style = MaterialTheme.typography.bodySmall, color = muted())
    }
}

@Composable
private fun RadialProgressView(n: A2uiNode) {
    val v = clampNum(n.number("value") ?: 0.0, 0.0, 100.0)
    val text = n.string("display").ifBlank { A2uiFormat.number(v, "percent") }
    Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(4.dp)) {
        Box(Modifier.size(72.dp), contentAlignment = Alignment.Center) {
            CircularProgressIndicator(
                progress = { (v / 100).toFloat() }, modifier = Modifier.fillMaxSize(), color = toneColor(n.string("tone").ifBlank { null }),
                trackColor = MaterialTheme.colorScheme.surfaceVariant, strokeWidth = 6.dp,
            )
            Text(text, style = MaterialTheme.typography.labelLarge)
        }
        val label = n.string("label")
        if (label.isNotBlank()) Text(label, style = MaterialTheme.typography.labelMedium, color = muted())
    }
}

private val LeftHalf = GenericShape { size, _ -> addRect(Rect(0f, 0f, size.width / 2, size.height)) }

@Composable
private fun RatingView(n: A2uiNode) {
    val v = clampNum(n.number("value") ?: 0.0, 0.0, 5.0)
    val text = A2uiFormat.number(v, null)
    val count = n.number("count")?.takeIf { it >= 0 }
    val star = LocalDysonColors.current.warning
    val off = MaterialTheme.colorScheme.outlineVariant
    Row(
        Modifier.semantics(mergeDescendants = false) { }.clearAndSetSemantics { contentDescription = "$text out of 5" },
        verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(2.dp),
    ) {
        for (s in stars(v)) {
            Box(Modifier.size(20.dp)) {
                Icon(Icons.Filled.Star, null, Modifier.fillMaxSize(), tint = if (s == 2) star else off)
                if (s == 1) Icon(Icons.Filled.Star, null, Modifier.fillMaxSize().clip(LeftHalf), tint = star)
            }
        }
        Text(text, style = MaterialTheme.typography.labelLarge, modifier = Modifier.padding(start = 4.dp))
        if (count != null) Text("(${A2uiFormat.number(count, null)})", style = MaterialTheme.typography.labelMedium, color = muted())
        val label = n.string("label")
        if (label.isNotBlank()) Text(label, style = MaterialTheme.typography.labelMedium, color = muted())
    }
}

// ---- TagList / Avatar / AvatarGroup --------------------------------------------------------------------------------------------

@Composable
private fun TagListView(n: A2uiNode) {
    val base = toneColor(n.string("tone").ifBlank { null }, muted())
    FlowRow(horizontalArrangement = Arrangement.spacedBy(6.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
        for (tag in n.stringList("tags").take(50)) {
            Surface(shape = RoundedCornerShape(50), color = base.copy(alpha = 0.16f)) {
                Text(tag, Modifier.padding(horizontal = 10.dp, vertical = 4.dp), style = MaterialTheme.typography.labelMedium, color = base)
            }
        }
    }
}

@Composable
private fun AvatarCircle(name: String, dp: Int, status: String? = null, ring: Boolean = false) {
    val cs = MaterialTheme.colorScheme
    val dc = LocalDysonColors.current
    val bg = listOf(cs.primary, dc.success, dc.warning, cs.error, cs.tertiary, cs.secondary)[colorIndex(name)]
    val fg = if (bg.luminance() > 0.5f) Color.Black else Color.White
    Box(Modifier.size(dp.dp)) {
        Box(
            Modifier.fillMaxSize().clip(CircleShape).background(bg).then(if (ring) Modifier.border(2.dp, cs.surface, CircleShape) else Modifier),
            contentAlignment = Alignment.Center,
        ) { Text(initials(name), color = fg, fontSize = (dp * 0.38f).sp, fontWeight = FontWeight.SemiBold) }
        if (status != null) {
            val dot = when (status) { "online" -> dc.success; "away" -> dc.warning; else -> cs.outline }
            Box(Modifier.size((dp / 4).coerceAtLeast(8).dp).align(Alignment.BottomEnd).clip(CircleShape).background(dot).border(1.5.dp, cs.surface, CircleShape))
        }
    }
}

@Composable
private fun AvatarView(n: A2uiNode) {
    val name = n.string("name")
    val dp = when (n.string("size")) { "sm" -> 28; "lg" -> 56; else -> 40 }
    val status = n.string("status").takeIf { it == "online" || it == "away" || it == "offline" }
    val subtitle = n.string("subtitle")
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
        AvatarCircle(name, dp, status)
        if (name.isNotBlank() || subtitle.isNotBlank()) {
            Column {
                if (name.isNotBlank()) Text(name, style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                if (subtitle.isNotBlank()) Text(subtitle, style = MaterialTheme.typography.bodySmall, color = muted())
            }
        }
    }
}

@Composable
private fun AvatarGroupView(n: A2uiNode) {
    val people = n.objects("people", 50).map { n.str(it["name"]) }
    val max = (n.literalInt("max") ?: 4).coerceIn(1, 20)
    val label = n.string("label")
    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        Row(horizontalArrangement = Arrangement.spacedBy((-10).dp)) {
            for (name in people.take(max)) AvatarCircle(name, 32, ring = true)
            if (people.size > max) {
                Box(Modifier.size(32.dp).clip(CircleShape).background(MaterialTheme.colorScheme.surfaceVariant).border(2.dp, MaterialTheme.colorScheme.surface, CircleShape), contentAlignment = Alignment.Center) {
                    Text("+${people.size - max}", style = MaterialTheme.typography.labelSmall)
                }
            }
        }
        if (label.isNotBlank()) Text(label, style = MaterialTheme.typography.bodySmall, color = muted())
    }
}

// ---- Agenda -------------------------------------------------------------------------------------------------------------------------

@Composable
private fun AgendaView(n: A2uiNode) {
    Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Heading(n.string("title"))
        for (day in n.objects("days", 31)) {
            val label = n.str(day["label"])
            val date = A2uiFormat.date(n.str(day["date"]))
            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.Bottom) {
                    Text(label.ifBlank { date }, style = MaterialTheme.typography.titleSmall, color = MaterialTheme.colorScheme.primary)
                    if (label.isNotBlank() && date.isNotBlank()) Text(date, style = MaterialTheme.typography.labelSmall, color = muted())
                }
                for (e in ((day["events"] as? JsonArray)?.filterIsInstance<JsonObject>()?.take(50)).orEmpty()) {
                    Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        Text(n.str(e["time"]), Modifier.width(56.dp), style = MaterialTheme.typography.labelMedium, color = muted())
                        Column(Modifier.weight(1f)) {
                            Text(n.str(e["title"]), style = MaterialTheme.typography.bodyMedium)
                            val description = n.str(e["description"])
                            if (description.isNotBlank()) Text(description, style = MaterialTheme.typography.bodySmall, color = muted())
                            val location = n.str(e["location"])
                            if (location.isNotBlank()) Text(location, style = MaterialTheme.typography.labelSmall, color = muted())
                        }
                    }
                }
            }
        }
    }
}

// ---- Map ------------------------------------------------------------------------------------------------------------------------------

private class Marker(val label: String, val lat: Double, val lng: Double, val category: String, val description: String)

private fun coord(d: Double): String = BigDecimal(d).setScale(4, RoundingMode.HALF_UP).stripTrailingZeros().toPlainString()

@Composable
private fun MapView(n: A2uiNode) {
    val markers = n.objects("markers", 100).mapNotNull { o ->
        val lat = n.num(o["lat"]) ?: return@mapNotNull null
        val lng = n.num(o["lng"]) ?: return@mapNotNull null
        if (lat !in -90.0..90.0 || lng !in -180.0..180.0) return@mapNotNull null
        Marker(n.str(o["label"]), lat, lng, n.str(o["category"]), n.str(o["description"]))
    }
    val selected = n.string("selected")
    val cs = MaterialTheme.colorScheme
    val plot = MapPlot.build(markers.map { it.lat to it.lng })
    val plotDescription = stringResource(R.string.a2ui_map_plot)
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Heading(n.string("title"))
        if (markers.isEmpty()) {
            Text(stringResource(R.string.a2ui_map_no_places), style = MaterialTheme.typography.bodyMedium, color = muted())
            return@Column
        }
        val route = n.bool("route")
        if (markers.size >= 2) {
            Canvas(
                Modifier.fillMaxWidth().widthIn(max = 480.dp).aspectRatio(MapPlot.WIDTH.toFloat() / MapPlot.HEIGHT)
                    .clip(RoundedCornerShape(8.dp)).background(cs.surfaceVariant)
                    .semantics { contentDescription = plotDescription }
                    .pointerInput(markers) {
                        detectTapGestures { at ->
                            val sx = size.width / MapPlot.WIDTH.toFloat()
                            val sy = size.height / MapPlot.HEIGHT.toFloat()
                            val best = plot.points.indices.minByOrNull { hypot(plot.points[it].first * sx - at.x, plot.points[it].second * sy - at.y) }
                            if (best != null && hypot(plot.points[best].first * sx - at.x, plot.points[best].second * sy - at.y) <= 32.dp.toPx()) {
                                n.write("selected", JsonPrimitive(markers[best].label))
                            }
                        }
                    },
            ) {
                val sx = size.width / MapPlot.WIDTH
                val sy = size.height / MapPlot.HEIGHT
                if (route) {
                    val line = Path()
                    plot.points.forEachIndexed { i, p -> if (i == 0) line.moveTo(p.first.toFloat() * sx, p.second.toFloat() * sy) else line.lineTo(p.first.toFloat() * sx, p.second.toFloat() * sy) }
                    drawPath(line, cs.primary.copy(alpha = 0.6f), style = Stroke(2.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round))
                }
                plot.points.forEachIndexed { i, p ->
                    val on = markers[i].label == selected
                    drawCircle(if (on) cs.tertiary else cs.primary, (if (on) 6 else 4).dp.toPx(), Offset(p.first.toFloat() * sx, p.second.toFloat() * sy))
                }
            }
        }
        Column {
            for (m in markers) {
                val on = m.label == selected
                Column(
                    Modifier.fillMaxWidth().clip(RoundedCornerShape(6.dp))
                        .background(if (on) cs.primaryContainer.copy(alpha = 0.4f) else Color.Transparent)
                        .selectable(selected = on, role = Role.Button) { n.write("selected", JsonPrimitive(m.label)) }
                        .padding(horizontal = 8.dp, vertical = 6.dp),
                ) {
                    Text(m.label, style = MaterialTheme.typography.bodyMedium, fontWeight = if (on) FontWeight.SemiBold else FontWeight.Normal)
                    val sub = listOf(m.category, coord(m.lat) + ", " + coord(m.lng)).filter { it.isNotBlank() }.joinToString(" · ")
                    Text(sub, style = MaterialTheme.typography.labelSmall, color = muted())
                    if (m.description.isNotBlank()) Text(m.description, style = MaterialTheme.typography.bodySmall, color = muted())
                }
            }
        }
    }
}
