package com.entitysystems.dyson.remote.sessions

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.SessionDto
import com.entitysystems.dyson.remote.protocol.WorkDirectoryDto
import com.entitysystems.dyson.remote.ui.common.BannerState
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import com.entitysystems.dyson.remote.workdirs.WorkDirsScreen
import com.entitysystems.dyson.remote.workdirs.WorkDirsUiState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ListScreensUiTest {
    @get:Rule
    val compose = createComposeRule()

    @Test
    fun workDirsShowsRegionsInOrderAndOpensARow() {
        var opened: String? = null
        compose.setContent {
            DysonTheme {
                WorkDirsScreen(
                    hostName = "Desk", banner = BannerState.Offline, onRetryNow = {}, onRefresh = {}, onSwitchHost = {},
                    onOpen = { opened = it.id },
                    state = WorkDirsUiState(loading = false, items = listOf(WorkDirectoryDto("w1", "Proj", "/very/long/path/to/proj", "2026-01-01T00:00:00Z"))),
                )
            }
        }
        val a = compose.onNodeWithTag("S4.a").fetchSemanticsNode().boundsInRoot.top
        val b = compose.onNodeWithTag("S0.a").fetchSemanticsNode().boundsInRoot.top
        val c = compose.onNodeWithTag("S4.c").fetchSemanticsNode().boundsInRoot.top
        assertTrue(a < b && b < c)
        compose.onNodeWithText("Desk").assertIsDisplayed()
        compose.onNodeWithText("Proj").performClick()
        assertEquals("w1", opened)
    }

    @Test
    fun workDirsRowShowsProgressWhileOpeningAndIgnoresTapsAndAFailureShowsRetry() {
        var opened = 0
        val dir = WorkDirectoryDto("w1", "Proj", "/p")
        compose.setContent {
            DysonTheme {
                WorkDirsScreen(
                    "Desk", WorkDirsUiState(loading = false, items = listOf(dir)), BannerState.Hidden, {}, {}, { opened++ }, {},
                    openingId = "w1", openFailed = dir,
                )
            }
        }
        compose.onNodeWithTag("S4.c.opening").assertExists()
        compose.onNodeWithText("Proj").performClick()
        assertEquals(0, opened)
        compose.onNodeWithText("Retry").performClick() // S0.b above the list keeps the list and retries the open
        assertEquals(1, opened)
    }

    @Test
    fun workDirsEmpty() {
        compose.setContent {
            DysonTheme { WorkDirsScreen("Desk", WorkDirsUiState(loading = false), BannerState.Hidden, {}, {}, {}, {}) }
        }
        compose.onNodeWithText("No work directories").assertIsDisplayed()
    }

    @Test
    fun sessionsShowMetaBeforeOtherAndOpenARow() {
        var opened: String? = null
        val meta = SessionDto("m", "Boss", "Meta Agent", "Idle", isMetaAgent = true)
        val other = SessionDto("o", "Worker", "Work", "Busy", isBusy = true, queuedCount = 2)
        compose.setContent {
            DysonTheme {
                SessionsScreen("Proj", SessionsUiState(loading = false, meta = listOf(meta), other = listOf(other)), BannerState.Hidden, {}, {}, { opened = it.id }, {})
            }
        }
        val a = compose.onNodeWithTag("S5.a").fetchSemanticsNode().boundsInRoot.top
        val c = compose.onNodeWithTag("S5.c").fetchSemanticsNode().boundsInRoot.top
        val d = compose.onNodeWithTag("S5.d").fetchSemanticsNode().boundsInRoot.top
        assertTrue(a < c && c < d)
        compose.onNodeWithText("2 queued").assertIsDisplayed()
        compose.onNodeWithText("Worker").performClick()
        assertEquals("o", opened)
    }

    @Test
    fun sessionsEmpty() {
        compose.setContent {
            DysonTheme { SessionsScreen("Proj", SessionsUiState(loading = false), BannerState.Hidden, {}, {}, {}, {}) }
        }
        compose.onNodeWithText("No sessions").assertIsDisplayed()
    }
}
