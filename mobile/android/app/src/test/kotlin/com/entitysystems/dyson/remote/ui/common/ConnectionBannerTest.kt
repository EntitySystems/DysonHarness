package com.entitysystems.dyson.remote.ui.common

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** Proves Compose-on-Robolectric works in testDebugUnitTest (no emulator needed). */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ConnectionBannerTest {
    @get:Rule
    val compose = createComposeRule()

    @Test
    fun reconnectingShowsTextAndRetryNow() {
        var retried = 0
        compose.setContent {
            DysonTheme { ConnectionBanner(BannerState.Reconnecting(inSeconds = 5), onRetryNow = { retried++ }) }
        }
        compose.onNodeWithTag("S0.a").assertIsDisplayed()
        compose.onNodeWithText("Reconnecting in 5 s").assertIsDisplayed()
        compose.onNodeWithText("Retry now").performClick()
        assertEquals(1, retried)
    }

    @Test
    fun hiddenRendersNothing() {
        compose.setContent { DysonTheme { ConnectionBanner(BannerState.Hidden, onRetryNow = {}) } }
        compose.onNodeWithTag("S0.a").assertDoesNotExist()
    }
}
