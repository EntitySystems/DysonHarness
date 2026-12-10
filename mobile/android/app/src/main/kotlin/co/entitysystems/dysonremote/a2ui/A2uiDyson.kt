@file:OptIn(ExperimentalLayoutApi::class)

package co.entitysystems.dysonremote.a2ui

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.statusBarsPadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.Close
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.files.PcOnlyButton
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.protocol.PipelineCardDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryListingDto
import co.entitysystems.dysonremote.protocol.a2uiMedia
import co.entitysystems.dysonremote.protocol.a2uiMediaError
import co.entitysystems.dysonremote.protocol.jobDtos
import co.entitysystems.dysonremote.protocol.runDto
import co.entitysystems.dysonremote.ui.theme.LocalDysonColors
import kotlinx.coroutines.delay
import kotlin.math.roundToInt

/**
 * Dyson-only components: ActionButton, QuestionSlot, LocalVideo, Model3D, DirectoryView, PipelineRun, SubagentTasks, TreeDiagram.
 * Funcs go out through [A2uiNode.openFunc] only. Model3D is an info card (never downloaded); Explorer actions are PC-only buttons.
 */
internal val dysonRenderers: Map<String, A2uiRenderer> = mapOf(
    "ActionButton" to { n -> ActionButtonView(n) },
    "QuestionSlot" to { n -> QuestionSlotView(n) },
    "LocalVideo" to { n -> LocalVideoView(n) },
    "Model3D" to { n -> Model3DView(n) },
    "DirectoryView" to { n -> DirectoryView(n) },
    "PipelineRun" to { n -> PipelineRunView(n) },
    "SubagentTasks" to { n -> SubagentTasksView(n) },
    "TreeDiagram" to { n -> TreeDiagramView(n) },
)

/** How often a PipelineRun asks the host for a new snapshot while its pipeline is active (desktop: 10 s). */
internal const val PIPELINE_POLL_MS = 10_000L

@Composable
private fun ActionButtonView(n: A2uiNode) {
    val func = n.string("func")
    OutlinedButton({ n.openFunc(func) }, enabled = func.isNotBlank()) { Text(n.string("label").ifBlank { stringResource(R.string.a2ui_open) }) }
}

@Composable
private fun QuestionSlotView(n: A2uiNode) {
    val id = n.string("questionId")
    val q = n.embeddedQuestion(id)
    val present = q as? A2uiEmbeddedQuestion.Present
    val card = present?.card
    when {
        // C34c: the slot draws the host-derived card with the generic renderer; its action goes out under the card's own surface id.
        present != null && card != null -> {
            val cardId = A2uiBinding.asString(card["surfaceId"]).orEmpty()
            val ctx = n.ctx
            A2uiSurface(
                card, n.turnId,
                ctx.copy(questionBound = true, answered = present.question.answer != null, error = null, onAction = { src, m -> ctx.onCardAction(cardId, src, m) }),
            )
        }
        // An old server sends no card: the note points at the Questions tab, as in the feed (S6.d4).
        present != null ->
            Text(stringResource(R.string.conv_question_answer_in_panel), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
        else -> Text(stringResource(R.string.a2ui_question_withdrawn), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

// ---- LocalVideo, Model3D -----------------------------------------------------------------------------------------------

@Composable
private fun LocalVideoView(n: A2uiNode) {
    val path = n.string("path")
    val media = n.props.a2uiMedia()
    val error = n.props.a2uiMediaError()
    var playing by remember { mutableStateOf(false) }
    OutlinedCard(Modifier.fillMaxWidth()) {
        Row(Modifier.padding(12.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Column(Modifier.weight(1f)) {
                Text(firstNotBlank(n.string("title"), a2uiFileName(path), stringResource(R.string.a2ui_video)), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                val sub = if (media != null) a2uiMediaSize(media.size) else error ?: stringResource(R.string.media_error)
                Text(sub, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            if (media != null) OutlinedButton({ playing = true }, Modifier.testTag("a2ui:LocalVideo.play")) { Text(stringResource(R.string.media_play)) }
        }
    }
    if (playing && media != null) {
        Dialog(onDismissRequest = { playing = false }, properties = DialogProperties(usePlatformDefaultWidth = false, decorFitsSystemWindows = false)) {
            Box(Modifier.fillMaxSize().background(Color.Black).testTag("a2ui:LocalVideo.player")) {
                n.ctx.media.Player(path, media, Modifier.fillMaxSize())
                IconButton({ playing = false }, Modifier.align(Alignment.TopEnd).statusBarsPadding().padding(4.dp)) {
                    Icon(Icons.Rounded.Close, stringResource(R.string.common_close), tint = Color.White)
                }
            }
        }
    }
}

@Composable
private fun Model3DView(n: A2uiNode) {
    val path = n.string("path")
    val name = a2uiFileName(path)
    val format = name.substringAfterLast('.', "").lowercase().takeIf { it == "glb" || it == "fbx" }?.uppercase()
    val size = n.props.a2uiMedia()?.size
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Text(firstNotBlank(n.string("title"), name), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
            val info = listOfNotNull(name.takeIf { it.isNotBlank() }, format, size?.let { a2uiMediaSize(it) }).joinToString(" · ")
            if (info.isNotEmpty()) Text(info, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            Text(stringResource(R.string.a2ui_model3d_note), style = MaterialTheme.typography.bodySmall)
            PcOnlyButton(stringResource(R.string.open_on_pc))
        }
    }
}

// ---- DirectoryView -----------------------------------------------------------------------------------------------------

/** "." and "/"-wrapped paths are the work root (""); that is how the listing hook names it. */
internal fun a2uiDirKey(path: String): String = path.trim().trim('/').let { if (it == ".") "" else it }

/** Rows that fit a card of [height] dp: `max(1, (clamp(height) - 52) / 28)` (desktop). */
internal fun a2uiDirRows(height: Double?): Int = maxOf(1, ((height?.roundToInt() ?: 240).coerceIn(120, 800) - 52) / 28)

@Composable
private fun DirectoryView(n: A2uiNode) {
    val root = a2uiDirKey(n.string("path"))
    val rows = a2uiDirRows(n.number("height"))
    var current by remember(root) { mutableStateOf(root) }
    val listing by produceState<HubResult<WorkDirectoryListingDto>?>(null, current) {
        value = null
        value = n.ctx.listDirectory(current)
    }
    val ok = (listing as? HubResult.Ok)?.value
    val title = firstNotBlank(n.string("title"), current.substringAfterLast('/'), stringResource(R.string.a2ui_folder))
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                Icon(A2uiIcons.get("folder"), null, Modifier.size(20.dp))
                Column(Modifier.weight(1f)) {
                    Text(title, style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Text(current.ifEmpty { "." }, style = MaterialTheme.typography.labelSmall, fontFamily = FontFamily.Monospace, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
                if (current != root) TextButton({ current = ok?.parent?.let(::a2uiDirKey)?.takeIf { it.startsWith(root) } ?: root }) { Text(stringResource(R.string.a2ui_back)) }
            }
            when (val l = listing) {
                null -> Text(stringResource(R.string.a2ui_loading), style = MaterialTheme.typography.bodySmall)
                is HubResult.Ok -> {
                    val entries = l.value.entries
                    if (entries.isEmpty()) Text(stringResource(R.string.a2ui_empty_folder), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    for (e in entries.take(rows)) {
                        Row(
                            Modifier.fillMaxWidth().heightIn(min = 36.dp).clickable {
                                if (e.isDirectory) current = a2uiDirKey(e.relativePath) else n.openFunc("open_file:${e.relativePath}")
                            },
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(8.dp),
                        ) {
                            Icon(A2uiIcons.get(if (e.isDirectory) "folder" else "file"), null, Modifier.size(18.dp))
                            Text(e.name, Modifier.weight(1f), style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                            val meta = listOfNotNull(e.size?.takeIf { !e.isDirectory }?.let { a2uiMediaSize(it) }, e.modifiedUtc?.take(16)?.replace('T', ' ')).joinToString(" · ")
                            if (meta.isNotEmpty()) Text(meta, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                    }
                    if (entries.size > rows) {
                        TextButton({ n.openFunc("open_folder:${current.ifEmpty { "." }}") }) { Text(stringResource(R.string.a2ui_more, entries.size - rows)) }
                    }
                }
                is HubResult.Failed -> Text(l.message, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
                HubResult.NotConnected -> Text(stringResource(R.string.a2ui_feature_unavailable), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            PcOnlyButton(stringResource(R.string.open_in_explorer))
        }
    }
}

// ---- PipelineRun -------------------------------------------------------------------------------------------------------

@Composable
private fun stateColor(stateClass: String): Color = when (stateClass) {
    "succeeded", "success" -> LocalDysonColors.current.success
    "failed" -> MaterialTheme.colorScheme.error
    "running" -> MaterialTheme.colorScheme.primary
    "queued", "waiting" -> LocalDysonColors.current.warning
    else -> MaterialTheme.colorScheme.outline
}

@Composable
private fun PipelineRunView(n: A2uiNode) {
    var card by remember(n.id, n.props) { mutableStateOf<PipelineCardDto?>(null) }
    // One snapshot now, then one every 10 s while the pipeline is active and this node is composed (the effect is cancelled on leave).
    // Keyed on the props too: a surface update that points the same component at another run restarts polling.
    LaunchedEffect(n.id, n.props) {
        while (true) {
            val r = n.ctx.pipelineCard(n.id)
            (r as? HubResult.Ok)?.let { card = it.value }
            if (r is HubResult.Ok && !r.value.isActive) break
            delay(PIPELINE_POLL_MS)
        }
    }
    val c = card
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            if (c == null) Text(stringResource(R.string.a2ui_loading), style = MaterialTheme.typography.bodySmall)
            c?.message?.takeIf { it.isNotBlank() }?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
            for (g in c?.groups.orEmpty()) {
                g.runDto()?.let { run ->
                    Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Column(Modifier.weight(1f)) {
                            Text(firstNotBlank(run.header, run.title), style = MaterialTheme.typography.bodyMedium, fontWeight = FontWeight.Medium)
                            if (run.header.isNotBlank() && run.title.isNotBlank()) Text(run.title, style = MaterialTheme.typography.bodySmall)
                            if (run.meta.isNotBlank()) Text(run.meta, style = MaterialTheme.typography.labelSmall, fontFamily = FontFamily.Monospace, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        }
                        StateBadge(run.isRunning, run.stateLabel, run.stateClass)
                        run.openFunc?.let { f -> TextButton({ n.openFunc(f) }) { Text(stringResource(R.string.a2ui_open)) } }
                    }
                }
                for (j in g.jobDtos()) {
                    if (j.message != null) {
                        Text(j.message!!, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                        continue
                    }
                    Row(Modifier.padding(start = 8.dp), verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(j.name, Modifier.weight(1f), style = MaterialTheme.typography.bodySmall)
                        StateBadge(j.isRunning, j.stateLabel, j.stateClass)
                        j.duration?.let { Text(it, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant) }
                        j.openFunc?.let { f -> TextButton({ n.openFunc(f) }) { Text(stringResource(R.string.a2ui_open)) } }
                    }
                }
                if (g.hiddenJobs > 0) Text(stringResource(R.string.a2ui_more, g.hiddenJobs), Modifier.padding(start = 8.dp), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
    }
}

@Composable
private fun StateBadge(running: Boolean, label: String, stateClass: String) {
    if (running) {
        CircularProgressIndicator(Modifier.size(14.dp), strokeWidth = 2.dp)
    } else if (label.isNotBlank()) {
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(4.dp)) {
            Box(Modifier.size(8.dp).clip(CircleShape).background(stateColor(stateClass)))
            Text(label, style = MaterialTheme.typography.labelSmall)
        }
    }
}

// ---- SubagentTasks -----------------------------------------------------------------------------------------------------

@Composable
private fun SubagentTasksView(n: A2uiNode) {
    val id = n.literalInt("agentId") ?: n.number("agentId")?.roundToInt() ?: 0
    OutlinedCard(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(12.dp)) { AgentCard(n, buildSubagentCard(n.ctx.agents, id)) }
    }
}

@Composable
private fun AgentCard(n: A2uiNode, card: SubagentCard) {
    when (card) {
        is SubagentCard.Note -> Text(
            stringResource(if (card.stopped) R.string.a2ui_agent_stopped else R.string.a2ui_agent_not_found, card.agentId),
            style = MaterialTheme.typography.bodySmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        is SubagentCard.Row -> {
            var open by remember(card.agentId) { mutableStateOf(false) }
            Column {
                Row(
                    Modifier.fillMaxWidth().heightIn(min = 40.dp).clickable { n.ctx.onOpenAgent(card.openId) }.testTag("a2ui:SubagentTasks.row"),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    if (card.isRunning) CircularProgressIndicator(Modifier.size(14.dp), strokeWidth = 2.dp)
                    Text(card.title, Modifier.weight(1f), style = MaterialTheme.typography.bodyMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    Text("#${card.agentId}", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    Text(card.pill, style = MaterialTheme.typography.labelSmall, modifier = Modifier.clip(RoundedCornerShape(50)).background(MaterialTheme.colorScheme.surfaceContainerHighest).padding(horizontal = 8.dp, vertical = 2.dp))
                }
                if (card.children.isNotEmpty()) {
                    TextButton({ open = !open }) {
                        Text(
                            when {
                                open -> stringResource(R.string.a2ui_hide_agents)
                                card.children.size == 1 -> stringResource(R.string.a2ui_show_one_agent)
                                else -> stringResource(R.string.a2ui_show_agents, card.children.size)
                            },
                        )
                    }
                    if (open) Column(Modifier.padding(start = 16.dp)) { for (c in card.children) AgentCard(n, cardOf(c)) }
                }
            }
        }
    }
}

// ---- TreeDiagram -------------------------------------------------------------------------------------------------------

@Composable
private fun TreeDiagramView(n: A2uiNode) {
    val horizontal = n.string("flow") == "horizontal"
    val nodes = n.value("nodes")
    val layout = remember(nodes, horizontal) { TreeLayoutBuilder.build(nodes, horizontal) }
    val title = n.string("title")
    Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
        if (title.isNotBlank()) Text(title, style = MaterialTheme.typography.titleSmall)
        if (layout.message != null) {
            Text(stringResource(R.string.a2ui_empty_tree), style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            return@Column
        }
        val line = MaterialTheme.colorScheme.outline
        Box(Modifier.fillMaxWidth().heightIn(max = 480.dp).horizontalScroll(rememberScrollState()).verticalScroll(rememberScrollState())) {
            Box(Modifier.size(layout.width.dp, layout.height.dp)) {
                Canvas(Modifier.fillMaxSize()) {
                    for (pts in layout.links) {
                        val p = Path()
                        pts.forEachIndexed { i, (x, y) -> if (i == 0) p.moveTo(x.dp.toPx(), y.dp.toPx()) else p.lineTo(x.dp.toPx(), y.dp.toPx()) }
                        drawPath(p, line, style = Stroke(1.5.dp.toPx()))
                    }
                }
                for (c in layout.cards) {
                    Surface(
                        Modifier.offset(c.x.dp, c.y.dp).size(TreeLayoutBuilder.CARD_W.dp, TreeLayoutBuilder.CARD_H.dp).testTag("a2ui:TreeDiagram.card"),
                        shape = MaterialTheme.shapes.medium,
                        color = MaterialTheme.colorScheme.surfaceContainerHighest,
                        border = androidx.compose.foundation.BorderStroke(1.dp, MaterialTheme.colorScheme.outlineVariant),
                    ) {
                        Column(Modifier.padding(8.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(c.title, style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold, maxLines = 2, overflow = TextOverflow.Ellipsis)
                            c.text?.let { Text(it, style = MaterialTheme.typography.bodySmall, maxLines = 3, overflow = TextOverflow.Ellipsis) }
                            if (c.tags.isNotEmpty()) FlowRow(horizontalArrangement = Arrangement.spacedBy(4.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                                for (t in c.tags) {
                                    val color = when (t.color) {
                                        "red" -> MaterialTheme.colorScheme.error
                                        "green" -> LocalDysonColors.current.success
                                        else -> MaterialTheme.colorScheme.primary
                                    }
                                    Text(t.label, color = color, style = MaterialTheme.typography.labelSmall, modifier = Modifier.border(1.dp, color, RoundedCornerShape(50)).padding(horizontal = 6.dp, vertical = 1.dp))
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}
