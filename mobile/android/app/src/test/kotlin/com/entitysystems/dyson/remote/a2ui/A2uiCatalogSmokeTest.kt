package com.entitysystems.dyson.remote.a2ui

import androidx.compose.material3.Text
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.conversation.LocalMarkdownRenderer
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** F48: every entry of a2ui-component-examples.json renders through the real registry, never as the unknown card. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiCatalogSmokeTest {
    @get:Rule
    val compose = createComposeRule()

    @Test
    fun everyCatalogExampleRendersUnderItsTag() {
        val names = A2uiTestSupport.examples.keys.sorted()
        var name by mutableStateOf(names.first())
        compose.setContent {
            CompositionLocalProvider(LocalMarkdownRenderer provides { t, m -> Text(t, m) }) { DysonTheme { key(name) { RenderExample(name) } } }
        }
        for (n in names) {
            name = n
            compose.waitForIdle()
            // PopoverContent only renders while its Popover is open (same trigger as A2uiOverlayTest).
            if (n == "PopoverContent") {
                compose.onNodeWithText("x").performClick()
                compose.waitForIdle()
            }
            compose.onNodeWithTag("a2ui:$n").assertExists()
            compose.onNodeWithTag("S6.k1").assertDoesNotExist()
        }
    }
}
