package co.entitysystems.dysonremote.conversation

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.EnterTransition
import androidx.compose.animation.ExitTransition
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.expandVertically
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.animation.shrinkVertically
import androidx.compose.animation.slideInVertically
import androidx.compose.animation.slideOutVertically
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.rotate
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.Layout
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.a2ui.A2uiContext
import co.entitysystems.dysonremote.a2ui.A2uiSurface
import co.entitysystems.dysonremote.protocol.MetaHudDto

/** `DysonMetaHud.MaxHeightPercent`: the open panel is at most this share of the screen height. */
private const val HUD_MAX_HEIGHT_FRACTION = 0.30f

/** Seen marker for "the HUD was cleared": a HUD created after it is new (the desktop drawer's NoHud). */
private const val CLEARED_TURN = ""

/** Visual height of the tab pill and the mode toggle (the touch target is still 48dp). Material's segmented button height. */
private val PILL_HEIGHT = 40.dp

/** Gap between the centred tab and the mode toggle on its right. */
private val TOGGLE_GAP = 8.dp

/**
 * The engine's `DysonMetaHud.IsNewRevision`: false on the first observation ([seen] null) and on the same revision; true when the
 * revision went up or the HUD moved to another turn. Pairs are (turnId, revision).
 */
internal fun isNewHudRevision(seen: Pair<String, Int>?, now: Pair<String, Int>?): Boolean =
    seen != null && now != null && (now.first != seen.first || now.second > seen.second)

/** The engine's `DysonMetaHud.ShouldAutoOpen`: Auto mode opens on a new revision; Manual mode never opens by itself. */
internal fun shouldAutoOpenHud(manual: Boolean, seen: Pair<String, Int>?, now: Pair<String, Int>?): Boolean =
    !manual && isNewHudRevision(seen, now)

/**
 * S6.l (F62, C45): the Meta root's HUD in a drawer above the feed. Collapsed by default; in Auto mode ([manual] false) it opens
 * itself on a new revision after the first snapshot (so a reload or rotation stays as it was) and never moves focus; in Manual
 * mode only the tab opens it. Nothing renders while [hud] is null, but keep the drawer composed so a clear followed by a
 * re-create counts as new. [loaded]: a null [hud] is a real "no HUD" observation (not "not fetched yet"), so a HUD created later
 * opens the drawer. [ctx] is never question-bound, but the HUD takes every catalog component: ActionButton funcs go through its
 * onFunc, QuestionSlot cards answer through its onCardAction (C35), media through its media hooks. The Auto/Manual toggle sits right of the
 * centred tab and only shows while the drawer is open; [onManualChange] persists the per-device choice.
 */
@Composable
fun MetaHudDrawer(
    hud: MetaHudDto?,
    loaded: Boolean,
    ctx: A2uiContext,
    sessionKey: String,
    manual: Boolean?,
    onManualChange: (Boolean) -> Unit,
    modifier: Modifier = Modifier,
) {
    var open by rememberSaveable(sessionKey) { mutableStateOf(false) }
    var seenTurn by rememberSaveable(sessionKey) { mutableStateOf<String?>(null) }
    var seenRev by rememberSaveable(sessionKey) { mutableIntStateOf(0) }
    val now = hud?.let { it.turnId to it.revision }
    // Keyed on "mode read", not on the mode: a null [manual] (settings not read yet) defers the decision, so Manual never opens
    // on a stale Auto default; switching modes later neither opens nor closes the drawer.
    LaunchedEffect(sessionKey, now, loaded, manual != null) {
        if (manual == null) return@LaunchedEffect
        val seen = seenTurn?.let { it to seenRev }
        if (now != null) {
            if (shouldAutoOpenHud(manual, seen, now)) open = true
            seenTurn = now.first
            seenRev = now.second
        } else if (seen != null || loaded) {
            seenTurn = CLEARED_TURN
            seenRev = -1
        }
    }
    if (hud == null) return
    val stateText = stringResource(if (open) R.string.meta_hud_expanded else R.string.meta_hud_collapsed)
    val modeText = stringResource(R.string.meta_hud_mode)
    val maxHeight = (LocalConfiguration.current.screenHeightDp * HUD_MAX_HEIGHT_FRACTION).dp
    val chevron by animateFloatAsState(if (open) 180f else 0f, label = "hudChevron")
    val reduceMotion = rememberReduceMotion()
    val border = SegmentedButtonDefaults.borderStroke(MaterialTheme.colorScheme.outline)
    Surface(modifier.fillMaxWidth().testTag("S6.l"), color = MaterialTheme.colorScheme.surfaceContainerLow) {
        Column {
            // The tab is centred and never moves; the toggle is placed at the tab's right edge + gap, outside the centring.
            Layout(
                content = {
                    HudTab(chevron, stateText, border) { open = !open }
                    HudModeSlot(open, reduceMotion, manual == true, modeText, onManualChange)
                },
                modifier = Modifier.fillMaxWidth(),
            ) { measurables, constraints ->
                val loose = constraints.copy(minWidth = 0, minHeight = 0)
                val tab = measurables[0].measure(loose)
                val width = constraints.maxWidth
                val tabX = (width - tab.width) / 2
                val toggleX = tabX + tab.width + TOGGLE_GAP.roundToPx()
                // ponytail: on a very narrow screen or huge font scale the toggle gets only the space right of the tab (labels ellipsize).
                val toggle = measurables[1].measure(loose.copy(maxWidth = (width - toggleX).coerceAtLeast(0)))
                val height = maxOf(tab.height, toggle.height)
                layout(width, height) {
                    tab.place(tabX, (height - tab.height) / 2)
                    toggle.place(toggleX, (height - toggle.height) / 2)
                }
            }
            // Slide the panel down from under the tab (clipped) instead of the default bottom-anchored expand reveal.
            AnimatedVisibility(
                open,
                enter = if (reduceMotion) EnterTransition.None else expandVertically(expandFrom = Alignment.Top) + slideInVertically { -it },
                exit = if (reduceMotion) ExitTransition.None else shrinkVertically(shrinkTowards = Alignment.Top) + slideOutVertically { -it },
            ) {
                Column(
                    Modifier
                        .fillMaxWidth()
                        .heightIn(max = maxHeight)
                        .verticalScroll(rememberScrollState())
                        .padding(start = 16.dp, end = 16.dp, bottom = 12.dp)
                        .testTag("S6.l.panel"),
                ) {
                    A2uiSurface(hud.surface, hud.turnId, ctx)
                }
            }
            HorizontalDivider(color = MaterialTheme.colorScheme.outlineVariant)
        }
    }
}

/** The compact "HUD" pull tab: a pill with a 48dp touch target (Surface's minimum interactive size). */
@Composable
private fun HudTab(chevron: Float, stateText: String, border: BorderStroke, onClick: () -> Unit) {
    val muted = MaterialTheme.colorScheme.onSurfaceVariant
    Surface(
        onClick = onClick,
        modifier = Modifier
            .semantics {
                role = Role.Button
                stateDescription = stateText
            }
            .testTag("S6.l.tab"),
        shape = CircleShape,
        color = Color.Transparent,
        contentColor = muted,
        border = border,
    ) {
        Row(Modifier.height(PILL_HEIGHT).padding(start = 8.dp, end = 16.dp), verticalAlignment = Alignment.CenterVertically) {
            Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = null, Modifier.rotate(chevron), tint = muted)
            Text(stringResource(R.string.meta_hud_tab), style = MaterialTheme.typography.labelLarge, color = muted)
        }
    }
}

/**
 * The toggle fades with the drawer. Once faded out AnimatedVisibility disposes it, so a collapsed drawer has no hidden, focusable
 * or accessible toggle. Always composes a (possibly 0-size) Box so the parent Layout keeps two measurables.
 */
@Composable
private fun HudModeSlot(open: Boolean, reduceMotion: Boolean, manual: Boolean, label: String, onManualChange: (Boolean) -> Unit) {
    Box {
        AnimatedVisibility(
            open,
            enter = if (reduceMotion) EnterTransition.None else fadeIn(),
            exit = if (reduceMotion) ExitTransition.None else fadeOut(),
        ) {
            HudModeToggle(manual, label, onManualChange)
        }
    }
}

/** Auto / Manual open mode: a single-choice segmented control (radio-group semantics), same height and text style as the tab. */
@Composable
private fun HudModeToggle(manual: Boolean, label: String, onManualChange: (Boolean) -> Unit) {
    val options = listOf(false to R.string.meta_hud_mode_auto, true to R.string.meta_hud_mode_manual)
    SingleChoiceSegmentedButtonRow(Modifier.semantics { contentDescription = label }.testTag("S6.l.mode")) {
        options.forEachIndexed { i, (value, text) ->
            SegmentedButton(
                selected = manual == value,
                onClick = { if (manual != value) onManualChange(value) },
                shape = SegmentedButtonDefaults.itemShape(i, options.size),
                modifier = Modifier.height(PILL_HEIGHT),
                contentPadding = PaddingValues(horizontal = 8.dp), // fits right of the tab on a 360dp phone
                icon = {},
                label = { Text(stringResource(text), style = MaterialTheme.typography.labelLarge, maxLines = 1, overflow = TextOverflow.Ellipsis) },
            )
        }
    }
}
