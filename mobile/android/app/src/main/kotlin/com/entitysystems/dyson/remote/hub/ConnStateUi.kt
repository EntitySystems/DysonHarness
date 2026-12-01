package com.entitysystems.dyson.remote.hub

import com.entitysystems.dyson.remote.BuildConfig
import com.entitysystems.dyson.remote.nav.BlockReason
import com.entitysystems.dyson.remote.ui.common.BannerState

/** S0.a banner for a connection state. Blocking states are not banners: they navigate to S8 (see [blockReason]). */
fun ConnState.toBanner(hostName: String): BannerState = when (this) {
    ConnState.Connecting -> BannerState.Connecting
    is ConnState.Reconnecting -> BannerState.Reconnecting(nextInS)
    is ConnState.Unreachable -> BannerState.Unreachable(hostName)
    is ConnState.RateLimited -> BannerState.RateLimited(retryInS)
    ConnState.Offline -> BannerState.Offline
    ConnState.Idle, ConnState.Connected, ConnState.Unauthorized, ConnState.IdentityChanged, is ConnState.VersionMismatch -> BannerState.Hidden
}

/** The S8 reason for a blocking state, or null when the state is only a banner. */
fun ConnState.blockReason(apiMajor: Int = BuildConfig.API_MAJOR): BlockReason? = when (this) {
    ConnState.Unauthorized -> BlockReason.Revoked
    ConnState.IdentityChanged -> BlockReason.IdentityChanged
    is ConnState.VersionMismatch -> if (serverApi > apiMajor) BlockReason.UpdateApp else BlockReason.UpdateDesktop
    else -> null
}
