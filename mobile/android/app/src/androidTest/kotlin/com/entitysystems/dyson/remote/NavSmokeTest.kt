package com.entitysystems.dyson.remote

import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.junit4.v2.createAndroidComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import org.junit.Rule
import org.junit.Test

/** Emulator smoke test: the app starts on S1 Hosts. */
class NavSmokeTest {
    @get:Rule
    val compose = createAndroidComposeRule<MainActivity>()

    @Test
    fun startsOnHosts() {
        // The full-screen S1 Scaffold node does not report as "displayed"; assert it exists and its title shows.
        compose.onNodeWithTag("S1").assertExists()
        compose.onNodeWithText(compose.activity.getString(R.string.hosts_title)).assertIsDisplayed()
    }
}
