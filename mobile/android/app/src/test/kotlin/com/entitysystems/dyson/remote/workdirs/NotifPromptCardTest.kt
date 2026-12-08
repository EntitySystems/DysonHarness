package com.entitysystems.dyson.remote.workdirs

import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.ui.common.BannerState
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35], qualifiers = "w400dp-h800dp")
class NotifPromptCardTest {
    @get:Rule
    val compose = createComposeRule()

    private var allow = 0
    private var notNow = 0

    private fun show(prompt: NotifPrompt?) {
        compose.setContent {
            DysonTheme { WorkDirsScreen("Desk", WorkDirsUiState(loading = false), BannerState.Hidden, {}, {}, {}, {}, notifPrompt = prompt) }
        }
    }

    @Test
    fun theRationaleCardShowsItsTextAndBothActions() {
        show(NotifPrompt(showCard = true, onAllow = { allow++ }, onNotNow = { notNow++ }))
        compose.onNodeWithTag("S4.d").assertExists()
        compose.onNodeWithTag("S4.d.allow").performClick()
        compose.onNodeWithTag("S4.d.notnow").performClick()
        assertEquals(1, allow)
        assertEquals(1, notNow)
    }

    @Test
    fun noCardWithoutThePromptOrWhenItIsNotNeeded() {
        show(null)
        compose.onNodeWithTag("S4.d").assertDoesNotExist()
        compose.onNodeWithTag("S4").assertExists()
    }

    @Test
    fun aPromptWithoutTheCardRendersNothing() {
        show(NotifPrompt(showCard = false, onAllow = {}, onNotNow = {}))
        compose.onNodeWithTag("S4.d").assertDoesNotExist()
    }
}
