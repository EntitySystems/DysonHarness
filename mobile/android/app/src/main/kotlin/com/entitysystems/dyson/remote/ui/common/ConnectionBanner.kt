package com.entitysystems.dyson.remote.ui.common

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.entitysystems.dyson.remote.R

/** UI model for S0.a. None of these states wipes a token or leaves the current screen. */
sealed interface BannerState {
    data object Hidden : BannerState
    data object Connecting : BannerState
    data class Reconnecting(val inSeconds: Int) : BannerState
    data class Unreachable(val hostName: String) : BannerState
    data class RateLimited(val inSeconds: Int) : BannerState
    data object Offline : BannerState
}

/** S0.a: persistent strip under the top bar, hidden while connected. */
@Composable
fun ConnectionBanner(state: BannerState, onRetryNow: () -> Unit, modifier: Modifier = Modifier) {
    if (state is BannerState.Hidden) return
    val text = when (state) {
        BannerState.Hidden -> return
        BannerState.Connecting -> stringResource(R.string.banner_connecting)
        is BannerState.Reconnecting -> stringResource(R.string.banner_reconnecting, state.inSeconds)
        is BannerState.Unreachable -> stringResource(R.string.banner_unreachable, state.hostName)
        is BannerState.RateLimited -> stringResource(R.string.banner_rate_limited, state.inSeconds)
        BannerState.Offline -> stringResource(R.string.banner_offline)
    }
    val canRetry = state is BannerState.Reconnecting || state is BannerState.Unreachable
    Surface(
        modifier = modifier
            .fillMaxWidth()
            .testTag("S0.a")
            .semantics { liveRegion = LiveRegionMode.Polite },
        color = MaterialTheme.colorScheme.surfaceContainerHigh,
        contentColor = MaterialTheme.colorScheme.onSurface,
    ) {
        Row(
            modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Text(text, style = MaterialTheme.typography.bodyMedium, modifier = Modifier.weight(1f))
            if (canRetry) {
                TextButton(onClick = onRetryNow) { Text(stringResource(R.string.banner_retry_now)) }
            }
        }
    }
}
