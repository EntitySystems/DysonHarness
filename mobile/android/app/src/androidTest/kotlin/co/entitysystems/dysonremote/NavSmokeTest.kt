package co.entitysystems.dysonremote

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.v2.createAndroidComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import org.junit.Rule
import org.junit.Test

/** Emulator smoke test: the app starts on S1 Hosts. */
class NavSmokeTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun startsOnHosts() {
        // AppNav shows a loader until the start route is read from DataStore (off the main thread), so wait for S1.
        compose.waitUntil(10_000) { compose.onAllNodesWithTag("S1").fetchSemanticsNodes().isNotEmpty() }
        // The full-screen S1 Scaffold node does not report as "displayed"; assert it exists and its title shows.
        compose.onNodeWithTag("S1").assertExists()
        compose.onNodeWithText(compose.activity.getString(R.string.hosts_title)).assertIsDisplayed()
    }

    @Test
    fun settingsSheetOpensFromTheOverflowAndCloseReturnsToHosts() {
        compose.waitUntil(10_000) { compose.onAllNodesWithTag("S1").fetchSemanticsNodes().isNotEmpty() }
        compose.onNodeWithTag("S1.a.overflow").performClick()
        compose.onNodeWithTag("S1.a.settings").performClick()
        compose.waitUntil(10_000) { compose.onAllNodesWithTag("S12").fetchSemanticsNodes().isNotEmpty() }
        compose.onNodeWithTag("S12.a.close").performClick()
        compose.waitUntil(10_000) { compose.onAllNodesWithTag("S12").fetchSemanticsNodes().isEmpty() }
        compose.onNodeWithTag("S1").assertExists()
    }
}
