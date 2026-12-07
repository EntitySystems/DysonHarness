package com.entitysystems.dyson.remote.a2ui

import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.serialization.json.jsonObject
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiOverlayTest {
    @get:Rule
    val compose = createComposeRule()

    @Test
    fun popoverOpensAndClosesAndWritesTheBoundOpenBack() {
        compose.setContent {
            DysonTheme {
                A2uiSurface(
                    DysonJson.parseToJsonElement(
                        """{"surfaceId":"s","revision":1,"dataModel":{"o":false},"components":[
                          {"id":"root","component":"Column","children":["pop","state"]},
                          {"id":"pop","component":"Popover","open":{"@path":"/o"},"children":["pt","pc"]},
                          {"id":"pt","component":"PopoverTrigger","child":"x"},{"id":"pc","component":"PopoverContent","child":"y"},
                          {"id":"x","component":"Text","text":"TRIG"},{"id":"y","component":"Text","text":"BODY"},
                          {"id":"state","component":"Text","text":{"@path":"/o"}}]}""",
                    ).jsonObject,
                    "t1", A2uiContext.Inert,
                )
            }
        }
        compose.onNodeWithText("BODY").assertDoesNotExist()
        compose.onNodeWithText("TRIG").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("BODY").assertExists()
        compose.onNodeWithText("true").assertExists()
        compose.onNodeWithText("TRIG").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("BODY").assertDoesNotExist()
        compose.onNodeWithText("false").assertExists()
    }

    @Test
    fun modalShowsItsTitleAndContentAfterTheTriggerTap() {
        compose.setContent { DysonTheme { RenderExample("Modal") } }
        compose.onNodeWithText("y").assertDoesNotExist()
        compose.onNodeWithText("x").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("y").assertExists()
        compose.onNodeWithText("t").assertExists()
    }

    @Test
    fun flashcardTapFlipsFrontToBack() {
        compose.setContent { DysonTheme { RenderExample("FlashcardFlip") } }
        compose.onNodeWithText("f").assertExists()
        compose.onNodeWithText("Front").assertExists()
        compose.onNodeWithTag("a2ui:FlashcardFlip").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("b").assertExists()
        compose.onNodeWithText("Back").assertExists()
    }

    @Test
    fun everyOverlayExampleRendersItsNode() {
        val names = overlayRenderers.keys.toList()
        var name by mutableStateOf(names.first())
        compose.setContent { DysonTheme { key(name) { RenderExample(name) } } }
        for (n in names) {
            name = n
            compose.waitForIdle()
            // PopoverContent is only rendered while its Popover is open.
            if (n == "PopoverContent") {
                compose.onNodeWithText("x").performClick()
                compose.waitForIdle()
            }
            compose.onNodeWithTag("a2ui:$n").assertExists()
            compose.onNodeWithTag("S6.k1").assertDoesNotExist()
        }
    }
}
