package co.entitysystems.dysonremote.conversation

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.rounded.KeyboardArrowDown
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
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
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.unit.dp
import co.entitysystems.dysonremote.R
import co.entitysystems.dysonremote.a2ui.A2uiContext
import co.entitysystems.dysonremote.a2ui.A2uiSurface
import co.entitysystems.dysonremote.protocol.MetaHudDto

/** `DysonMetaHud.MaxHeightPercent`: the open panel is at most this share of the screen height. */
private const val HUD_MAX_HEIGHT_FRACTION = 0.30f

/** Seen marker for "the HUD was cleared": a HUD created after it is new (the desktop drawer's NoHud). */
private const val CLEARED_TURN = ""

/**
 * The engine's `DysonMetaHud.IsNewRevision`: false on the first observation ([seen] null) and on the same revision; true when the
 * revision went up or the HUD moved to another turn. Pairs are (turnId, revision).
 */
internal fun isNewHudRevision(seen: Pair<String, Int>?, now: Pair<String, Int>?): Boolean =
    seen != null && now != null && (now.first != seen.first || now.second > seen.second)

/**
 * S6.l (F62, C45): the Meta root's HUD in a drawer above the feed. Collapsed by default; it opens itself on a new revision after the
 * first snapshot (so a reload or rotation stays as it was) and never moves focus. Nothing renders while [hud] is null, but keep the
 * drawer composed so a clear followed by a re-create counts as new. [loaded]: a null [hud] is a real "no HUD" observation (not
 * "not fetched yet"), so a HUD created later opens the drawer. [ctx] has no question: ActionButton funcs go through its onFunc.
 */
@Composable
fun MetaHudDrawer(hud: MetaHudDto?, loaded: Boolean, ctx: A2uiContext, sessionKey: String, modifier: Modifier = Modifier) {
    var open by rememberSaveable(sessionKey) { mutableStateOf(false) }
    var seenTurn by rememberSaveable(sessionKey) { mutableStateOf<String?>(null) }
    var seenRev by rememberSaveable(sessionKey) { mutableIntStateOf(0) }
    val now = hud?.let { it.turnId to it.revision }
    LaunchedEffect(sessionKey, now, loaded) {
        val seen = seenTurn?.let { it to seenRev }
        if (now != null) {
            if (isNewHudRevision(seen, now)) open = true
            seenTurn = now.first
            seenRev = now.second
        } else if (seen != null || loaded) {
            seenTurn = CLEARED_TURN
            seenRev = -1
        }
    }
    if (hud == null) return
    val stateText = stringResource(if (open) R.string.meta_hud_expanded else R.string.meta_hud_collapsed)
    val maxHeight = (LocalConfiguration.current.screenHeightDp * HUD_MAX_HEIGHT_FRACTION).dp
    val chevron by animateFloatAsState(if (open) 180f else 0f, label = "hudChevron")
    Surface(modifier.fillMaxWidth().testTag("S6.l"), color = MaterialTheme.colorScheme.surfaceContainerLow) {
        Column {
            Row(
                Modifier
                    .fillMaxWidth()
                    .heightIn(min = 48.dp)
                    .clickable(role = Role.Button) { open = !open }
                    .semantics { stateDescription = stateText }
                    .testTag("S6.l.tab"),
                horizontalArrangement = Arrangement.Center,
                verticalAlignment = Alignment.CenterVertically,
            ) {
                Icon(Icons.Rounded.KeyboardArrowDown, contentDescription = null, Modifier.rotate(chevron), tint = MaterialTheme.colorScheme.onSurfaceVariant)
                Text(stringResource(R.string.meta_hud_tab), style = MaterialTheme.typography.labelLarge, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
            AnimatedVisibility(open) {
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
