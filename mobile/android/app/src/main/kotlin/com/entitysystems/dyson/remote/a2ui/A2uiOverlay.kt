@file:OptIn(ExperimentalMaterial3Api::class)

package com.entitysystems.dyson.remote.a2ui

import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.animateFloatAsState
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.snap
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedCard
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.scale
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R
import kotlinx.serialization.json.JsonPrimitive

/**
 * Slice A2 overlay group. Mobile limits: a Popover is a dropdown anchored under its trigger (tap outside closes it); a Modal is a
 * bottom sheet (`maxWidth` ignored); the trigger is wrapped so a tap always toggles, even when it is itself a Button.
 */
internal val overlayRenderers: Map<String, A2uiRenderer> = mapOf(
    "Popover" to { n ->
        val refs = n.children()
        fun part(name: String) = refs.firstOrNull { BindingProp.literal(n.componentOf(it.id)?.get("component")) == name }
        val trigger = part("PopoverTrigger")
        val content = part("PopoverContent")
        var open by remember(n.bool("open")) { mutableStateOf(n.bool("open")) }
        Box {
            OverlayTrigger(n, { open = !open; n.write("open", JsonPrimitive(open)) }) { n.RenderChild(trigger) }
            if (content != null) {
                DropdownMenu(open, { open = false; n.write("open", JsonPrimitive(false)) }) {
                    Column(Modifier.padding(12.dp).width(280.dp)) { n.RenderChild(content, Modifier.fillMaxWidth()) }
                }
            }
        }
    },
    "PopoverTrigger" to { n -> Column { n.PartChildren() } },
    "PopoverContent" to { n -> Column(verticalArrangement = Arrangement.spacedBy(8.dp)) { n.PartChildren() } },
    "Modal" to { n -> ModalView(n) },
    "FlashcardFlip" to { n -> FlashcardView(n) },
    "PulseIndicator" to { n ->
        val tone = a2uiTone(n.literal("tone")).solid
        val label = n.string("label")
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
            val pulse = if (rememberA2uiAnimationsEnabled()) {
                rememberInfiniteTransition(label = "pulse").animateFloat(1f, 0.35f, infiniteRepeatable(tween(900), RepeatMode.Reverse), label = "a").value
            } else {
                1f
            }
            Box(Modifier.size(10.dp).scale(0.8f + 0.2f * pulse).alpha(pulse).background(tone, CircleShape))
            if (label.isNotEmpty()) Text(label, style = MaterialTheme.typography.bodyMedium)
        }
    },
)

/** `child`, else `children`. */
@Composable
private fun A2uiNode.PartChildren() {
    if (has("children")) RenderChildren() else RenderChild(child())
}

/** The trigger with a transparent tap layer on top, so a Button inside still toggles the overlay instead of firing its own action. */
@Composable
private fun OverlayTrigger(n: A2uiNode, toggle: () -> Unit, content: @Composable () -> Unit) {
    Box {
        content()
        Box(Modifier.matchParentSize().clickable(role = Role.Button, onClick = toggle))
    }
}

@Composable
private fun ModalView(n: A2uiNode) {
    var open by remember(n.bool("open")) { mutableStateOf(n.bool("open")) }
    val close = { open = false; n.write("open", JsonPrimitive(false)); Unit }
    OverlayTrigger(n, { open = !open; n.write("open", JsonPrimitive(open)) }) { n.RenderChild(n.child("trigger")) }
    if (open) {
        ModalBottomSheet(onDismissRequest = close, sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)) {
            Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp).padding(bottom = 24.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                n.string("title").takeIf { it.isNotEmpty() }?.let { Text(it, style = MaterialTheme.typography.titleMedium) }
                n.RenderChild(n.child("content"), Modifier.fillMaxWidth())
            }
        }
    }
}

/** Tap flips with a Y rotation; the face switches at 90 degrees, and the back face is counter-rotated so its text is not mirrored. */
@Composable
private fun FlashcardView(n: A2uiNode) {
    var flipped by remember(n.host) { mutableStateOf(false) }
    val animate = rememberA2uiAnimationsEnabled()
    val rotation by animateFloatAsState(if (flipped) 180f else 0f, if (animate) tween(300) else snap(), label = "flip")
    val back = rotation > 90f
    val hint = n.string("hint")
    OutlinedCard(
        Modifier.fillMaxWidth().heightIn(min = 120.dp).graphicsLayer { rotationY = rotation; cameraDistance = 12f * density }
            .clickable(role = Role.Button) { flipped = !flipped }
            .semantics { stateDescription = if (back) "back" else "front" },
    ) {
        Column(
            Modifier.fillMaxWidth().padding(16.dp).graphicsLayer { rotationY = if (back) 180f else 0f },
            verticalArrangement = Arrangement.spacedBy(8.dp, Alignment.CenterVertically),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Text(stringResource(if (back) R.string.a2ui_back else R.string.a2ui_front), style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary)
            Text(n.string(if (back) "back" else "front"), style = MaterialTheme.typography.titleMedium, textAlign = TextAlign.Center)
            if (hint.isNotEmpty()) Text(hint, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, textAlign = TextAlign.Center)
        }
    }
}
