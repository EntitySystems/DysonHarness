package co.entitysystems.dysonremote.settings

import androidx.compose.ui.test.assert
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.hasContentDescription
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.onAllNodesWithText
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.storage.AppSettings
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35], qualifiers = "w400dp-h1600dp") // tall: every LazyColumn row is composed
class SettingsScreenTest {
    @get:Rule
    val compose = createComposeRule()

    private var keep: Boolean? = null
    private var interval: Int? = null
    private var closed = 0

    private fun show(settings: AppSettings? = AppSettings(), system: SettingsSystem = SettingsSystem()) {
        compose.setContent {
            DysonTheme {
                SettingsScreen(
                    settings = settings, system = system, onClose = { closed++ },
                    onKeepConnected = { keep = it }, onAutoReconnect = {}, onInterval = { interval = it },
                    onNotifyAttention = {}, onExactAlarm = {}, onNotifications = {}, onBattery = {},
                )
            }
        }
    }

    @Test
    fun showsTheAlwaysPresentRegionsAndHidesTheSystemRowsByDefault() {
        show()
        listOf("S12", "S12.a", "S12.b", "S12.b1", "S12.b2", "S12.b3", "S12.b5", "S12.c", "S12.c1", "S12.c2").forEach { compose.onNodeWithTag(it).assertExists() }
        listOf("S12.b4", "S12.c3").forEach { compose.onNodeWithTag(it).assertDoesNotExist() }
        compose.onNodeWithTag("S12.a.close").assertExists().assert(hasContentDescription("Close")).performClick()
        compose.waitForIdle() // the sheet slides down first
        assertEquals(1, closed)
    }

    @Test
    fun theSheetShowsALoaderUntilTheSettingsAreRead() {
        show(settings = null)
        compose.onNodeWithTag("S12.a").assertExists()
        compose.onNodeWithText("Loading…").assertExists()
        compose.onNodeWithTag("S12.b1").assertDoesNotExist()
    }

    @Test
    fun systemRowsAppearWhenTheSystemStateNeedsThem() {
        show(system = SettingsSystem(notificationsOn = false, showExactAlarm = true, showBattery = true))
        compose.onNodeWithTag("S12.b4").assertExists()
        compose.onNodeWithTag("S12.c3").assertExists()
        compose.onNodeWithText("Off").assertExists() // S12.c1 status
    }

    @Test
    fun tappingTheWholeRowTogglesKeepConnected() {
        show()
        compose.onNodeWithTag("S12.b1").performClick()
        assertEquals(false, keep)
    }

    @Test
    fun keepConnectedOffDisablesTheDependentRowsAndSaysWhy() {
        show(AppSettings(keepConnected = false))
        compose.onNodeWithTag("S12.b1").assertIsEnabled()
        compose.onNodeWithTag("S12.b2").assertIsNotEnabled()
        compose.onNodeWithTag("S12.b3").assertIsNotEnabled()
        // Both S12.b2 and S12.b3 explain themselves.
        compose.onAllNodesWithText("Turn on Stay connected first").assertCountEquals(2)
    }

    @Test
    fun autoReconnectOffDisablesTheIntervalAndSaysWhy() {
        show(AppSettings(autoReconnect = false))
        compose.onNodeWithTag("S12.b2").assertIsEnabled()
        compose.onNodeWithTag("S12.b3").assertIsNotEnabled()
        compose.onNodeWithText("Turn on Reconnect automatically first").assertExists()
    }

    @Test
    fun intervalDialogSelectsAValueAndCallsBack() {
        show()
        compose.onNodeWithText("Every 5 min").assertExists() // the row value
        compose.onNodeWithTag("S12.b3").performClick()
        compose.onNodeWithTag("S12.b3.dialog").assertExists()
        compose.onNodeWithTag("S12.b3.option.30").performClick()
        assertEquals(30, interval)
        compose.onNodeWithTag("S12.b3.dialog").assertDoesNotExist()
    }
}
