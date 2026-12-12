package co.entitysystems.dysonremote.conversation

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.material3.AssistChip
import androidx.compose.material3.AssistChipDefaults
import androidx.compose.material3.Icon
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Constraints
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.files.FuncRoute
import co.entitysystems.dysonremote.files.FuncRouter
import co.entitysystems.dysonremote.files.PcOnlyButton
import co.entitysystems.dysonremote.protocol.ActionDto
import co.entitysystems.dysonremote.protocol.TurnDto
import co.entitysystems.dysonremote.protocol.TurnImageDto
import co.entitysystems.dysonremote.ui.common.Markdown

/** Kinds whose assistantText is markdown. Anything else (a kind newer than this app) is shown as plain text. */
private val MARKDOWN_KINDS = setOf(
    "Normal", "ExpandThoughtProcess", "TaskCompletionConfirm", "Continuation", "ReportSummary", "InitializeSession", "PlanResult",
    "BeginBuildPlan", "SubagentReportProcessing", "ShellExited", "RethinkToolUsage", "DisplayInfo", "ModeSwitch", "DropContext",
    "TaskEndReflect", "BugReview", "FullSummarize", "WorktreeCreating", "MetaMaintenance", "ChildReportReminder", "ParentEvent",
    "PostMessageReminder",
)

internal fun isMarkdownKind(kind: String) = kind in MARKDOWN_KINDS

/**
 * Markdown renderer seam. The library is compiled for Java 21 and the JVM unit tests run on 17, so UI tests swap in plain
 * text here; production always uses [Markdown].
 */
internal val LocalMarkdownRenderer = staticCompositionLocalOf<@Composable (String, Modifier) -> Unit> { { text, mod -> Markdown(text, mod) } }

/** Wraps only a bubble's text renderer (never spinner, chips or captions): the caller makes it selectable (S6.d8). */
internal typealias TextWrapper = @Composable (content: @Composable () -> Unit) -> Unit

private val PlainText: TextWrapper = { it() }

/** S6.d2: the user's prompt, trailing and accent coloured. [imageCount] > 0 adds the attachment chip (S6.d2a). */
@Composable
fun UserBubble(text: String, modifier: Modifier = Modifier, caption: String? = null, imageCount: Int = 0) =
    UserBubble(text, modifier, caption, imageCount, PlainText)

@Composable
internal fun UserBubble(text: String, modifier: Modifier, caption: String?, imageCount: Int, textWrapper: TextWrapper, images: List<TurnImageDto> = emptyList()) {
    Column(modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 4.dp), horizontalAlignment = Alignment.End) {
        Surface(
            color = MaterialTheme.colorScheme.primaryContainer,
            contentColor = MaterialTheme.colorScheme.onPrimaryContainer,
            shape = MaterialTheme.shapes.large,
            modifier = Modifier.widthIn(max = 320.dp),
        ) {
            Column(Modifier.padding(horizontal = 12.dp, vertical = 8.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                if (text.isNotBlank()) textWrapper { Text(text, style = MaterialTheme.typography.bodyLarge) }
                // S6.d2b: the pictures when the server sent any URL; otherwise (and for an old server) the count chip below.
                if (images.any { it.url != null }) ChatImages(images)
                else if (imageCount > 0) {
                    // Text chip (no icon: Image lives in material-icons-extended, which the app does not ship).
                    Text(imageCountLabel(imageCount), Modifier.testTag("S6.d2a"), style = MaterialTheme.typography.labelMedium)
                }
            }
        }
        if (caption != null) Text(caption, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}

/** S6.d3: the agent's reply, leading. [announce] makes it a polite live region (set once, when the turn completes). */
@Composable
fun AgentMessage(turn: TurnDto, text: String, announce: Boolean, modifier: Modifier = Modifier) =
    AgentMessage(turn, text, announce, modifier, PlainText)

@Composable
internal fun AgentMessage(turn: TurnDto, text: String, announce: Boolean, modifier: Modifier, textWrapper: TextWrapper, toolChip: Boolean = true) {
    // An AI message has no bubble: extra vertical margin (12 dp, user bubbles keep 4) and a small robot mark on the right show where it
    // starts and ends.
    Row(
        modifier
            .fillMaxWidth()
            .padding(horizontal = 12.dp, vertical = 12.dp)
            .then(if (announce) Modifier.semantics { liveRegion = LiveRegionMode.Polite } else Modifier),
        horizontalArrangement = Arrangement.spacedBy(8.dp),
    ) {
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
            textWrapper { if (isMarkdownKind(turn.kind)) LocalMarkdownRenderer.current(text, Modifier) else Text(text, style = MaterialTheme.typography.bodyLarge) }
            // toolChip false (classic sessions): the S6.d9h header of the tool log carries the count.
            val chip = toolChip && turn.toolCallCount > 0
            if (chip || turn.completedUtc == null) {
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    if (chip) {
                        AssistChip(onClick = {}, enabled = false, label = { Text(stringResource(R.string.conv_tool_calls, turn.toolCallCount)) })
                    }
                    if (turn.completedUtc == null) CircularProgressIndicator(Modifier.size(16.dp), strokeWidth = 2.dp)
                }
            }
        }
        Icon(
            painterResource(R.drawable.ic_smart_toy), stringResource(R.string.conv_sent_by_ai),
            Modifier.padding(top = 4.dp).size(15.dp).testTag("S6.d3a"),
            tint = MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.55f),
        )
    }
}

/**
 * S6.d10 (C28): the message action buttons. A `phone` action whose func also passes [FuncRouter] is an outlined button that calls [onAction]
 * (disabled while its route is [loading], or without a handler); anything else (`pc`, unknown `runsOn`, a func that fails the check) is a [PcOnlyButton].
 */
@Composable
internal fun ActionRow(actions: List<ActionDto>, onAction: ((FuncRoute) -> Unit)?, loading: FuncRoute?, modifier: Modifier = Modifier) {
    // A grid, not a row: 1 to 3 columns by width (about 140 dp each), every button the same width and the same (tallest) height.
    BoxWithConstraints(modifier.fillMaxWidth().padding(horizontal = 12.dp, vertical = 4.dp).testTag("S6.d10")) {
        EqualGrid((maxWidth / ACTION_MIN_CELL).toInt().coerceIn(1, 3), 8.dp) {
            for (a in actions) {
                val route = if (a.isPhone) FuncRouter.route(a.func) else null
                if (route == null) PcOnlyButton(a.label, Modifier.fillMaxSize())
                else OutlinedButton(
                    onClick = { onAction?.invoke(route) },
                    modifier = Modifier.fillMaxSize(),
                    enabled = onAction != null && route != loading,
                    contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp),
                ) { Text(a.label, textAlign = TextAlign.Center, maxLines = 2, overflow = TextOverflow.Ellipsis) }
            }
        }
    }
}

private val ACTION_MIN_CELL = 140.dp

/**
 * Lays the children out in [columns] equal-width columns, row after row; every child gets the same fixed size: the cell width by the
 * tallest child's height (measured by intrinsics at the cell width). Children should fill their cell (`fillMaxSize`).
 */
@Composable
internal fun EqualGrid(columns: Int, gap: Dp, modifier: Modifier = Modifier, content: @Composable () -> Unit) {
    Layout(content, modifier) { measurables, constraints ->
        val cols = columns.coerceAtLeast(1)
        val gapPx = gap.roundToPx()
        // An unbounded width (never in the feed LazyColumn) falls back to the widest child's own width instead of an infinite cell.
        val cellW = if (constraints.hasBoundedWidth) ((constraints.maxWidth - gapPx * (cols - 1)) / cols).coerceAtLeast(0)
        else measurables.maxOfOrNull { it.maxIntrinsicWidth(Constraints.Infinity) } ?: 0
        val cellH = measurables.maxOfOrNull { it.maxIntrinsicHeight(cellW) } ?: 0
        val cell = Constraints.fixed(cellW, cellH)
        val placeables = measurables.map { it.measure(cell) }
        val rows = (placeables.size + cols - 1) / cols
        val width = if (constraints.hasBoundedWidth) constraints.maxWidth else cellW * cols + gapPx * (cols - 1)
        layout(width, rows * cellH + (rows - 1).coerceAtLeast(0) * gapPx) {
            placeables.forEachIndexed { i, p -> p.placeRelative((i % cols) * (cellW + gapPx), (i / cols) * (cellH + gapPx)) }
        }
    }
}

/** S6.d7: "Drone #N started · title", tappable (opens S10 on that agent). The icon is decorative; no live region (a burst would flood TalkBack). */
@Composable
fun AgentStartedChip(chip: AgentChip, onOpen: () -> Unit, modifier: Modifier = Modifier) {
    val label = if (chip.title.isNullOrBlank()) stringResource(R.string.conv_agent_started_untitled, chip.subagentId)
    else stringResource(R.string.conv_agent_started, chip.subagentId, chip.title)
    val openLabel = stringResource(R.string.conv_agent_started_open)
    AssistChip(
        onClick = onOpen,
        label = { Text(label, maxLines = 1, overflow = TextOverflow.Ellipsis) },
        leadingIcon = { Icon(kindIcon(AgentKind.Drone), contentDescription = null, modifier = Modifier.size(AssistChipDefaults.IconSize)) },
        modifier = modifier.padding(horizontal = 12.dp, vertical = 4.dp).semantics { onClick(label = openLabel, action = null) }.testTag("S6.d7"),
    )
}

@Composable
private fun imageCountLabel(n: Int) =
    if (n == 1) stringResource(R.string.conv_image_one) else stringResource(R.string.conv_images, n)

/** S6.d5: optimistic bubble while the send is in flight or queued. */
@Composable
fun PendingBubble(text: String, queued: Boolean, modifier: Modifier = Modifier, imageCount: Int = 0) {
    UserBubble(
        text,
        modifier.testTag("S6.d5"),
        caption = stringResource(if (queued) R.string.conv_queued_bubble else R.string.conv_sending),
        imageCount = imageCount,
    )
}

/** S6.d6: the send failed; the text stays so it can be retried. */
@Composable
fun FailedBubble(text: String, onRetry: () -> Unit, modifier: Modifier = Modifier, imageCount: Int = 0) {
    Column(modifier.fillMaxWidth().testTag("S6.d6"), horizontalAlignment = Alignment.End) {
        UserBubble(text, imageCount = imageCount)
        Row(Modifier.padding(horizontal = 12.dp), verticalAlignment = Alignment.CenterVertically) {
            Text(stringResource(R.string.conv_send_failed), style = MaterialTheme.typography.labelMedium, color = MaterialTheme.colorScheme.error)
            TextButton(onClick = onRetry) { Text(stringResource(R.string.common_retry)) }
        }
    }
}
