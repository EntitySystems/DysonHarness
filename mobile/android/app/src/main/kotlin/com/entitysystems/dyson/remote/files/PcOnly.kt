package com.entitysystems.dyson.remote.files

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.material3.Icon
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import android.widget.Toast
import androidx.compose.foundation.clickable
import com.entitysystems.dyson.remote.R

/** The PC icon (`res/drawable/ic_pc.xml`), decorative: callers carry the "Runs on PC only" label. */
@Composable
fun PcIcon(modifier: Modifier = Modifier) {
    Icon(painterResource(R.drawable.ic_pc), contentDescription = null, modifier = modifier.size(18.dp))
}

/**
 * A disabled button for something only the PC can run (plan 464 §4). Disabled semantics keep it focusable for TalkBack, which
 * reads "{label}. Runs on PC only"; a tap on the (disabled) button still explains it with a short `pc_only_hint` toast.
 */
@Composable
fun PcOnlyButton(label: String, modifier: Modifier = Modifier) {
    val context = LocalContext.current
    val pcOnly = stringResource(R.string.pc_only)
    val hint = stringResource(R.string.pc_only_hint)
    val explain = { Toast.makeText(context, hint, Toast.LENGTH_SHORT).show() }
    // The disabled button swallows nothing, so a wrapping clickable receives the tap for the hint.
    // propagateMinConstraints: inside a fixed-size grid cell (S6.d10) the button fills the cell; with wrap constraints it changes nothing.
    Box(
        modifier
            .clickable(onClickLabel = hint) { explain() }
            .semantics { contentDescription = "$label. $pcOnly"; onClick(hint) { explain(); true } },
        propagateMinConstraints = true,
    ) {
        OutlinedButton(onClick = {}, enabled = false, contentPadding = PaddingValues(horizontal = 12.dp, vertical = 8.dp)) {
            PcIcon()
            Spacer(Modifier.width(8.dp))
            Text(label, Modifier.weight(1f, fill = false), textAlign = TextAlign.Center, maxLines = 2, overflow = TextOverflow.Ellipsis)
        }
    }
}
