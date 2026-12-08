package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.width
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.getBoundsInRoot
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.test.swipeLeft
import androidx.compose.ui.unit.dp
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiLayoutTest {
    @get:Rule
    val compose = createComposeRule()

    private fun surface(json: String): JsonObject = DysonJson.parseToJsonElement(json).jsonObject

    private fun show(json: String) = compose.setContent { DysonTheme { A2uiSurface(surface(json), "t1", A2uiContext.Inert) } }

    private fun texts(n: Int) = (0 until n).joinToString(",") { """{"id":"c$it","component":"Text","text":"item$it"}""" }
    private fun ids(n: Int) = (0 until n).joinToString(",") { "\"c$it\"" }

    @Test
    fun gridDropsFromFourToTwoColumnsAt360dp() {
        compose.setContent {
            DysonTheme {
                Box(Modifier.width(360.dp)) {
                    A2uiSurface(
                        surface("""{"surfaceId":"s","revision":1,"components":[{"id":"root","component":"Grid","columns":4,"gap":2,"children":[${ids(4)}]},${texts(4)}]}"""),
                        "t1", A2uiContext.Inert,
                    )
                }
            }
        }
        val b = (0 until 4).map { compose.onAllNodesWithTag("a2ui:Text")[it].getBoundsInRoot() }
        assertEquals("first row holds two items", b[0].top, b[1].top)
        assertTrue("third item wraps to a second row", b[2].top > b[0].top)
        assertEquals(b[0].left, b[2].left)
        assertTrue(b[1].left > b[0].left)
    }

    @Test
    fun carouselSwipeChangesThePageAndWritesActiveIndexBack() {
        show(
            """{"surfaceId":"s","revision":1,"dataModel":{"idx":0},"components":[
              {"id":"root","component":"Column","children":["car","show"]},
              {"id":"car","component":"Carousel","visibleItems":1,"activeIndex":{"@path":"/idx"},"children":[${ids(3)}]},
              {"id":"show","component":"Text","text":{"@path":"/idx"}},${texts(3)}]}""",
        )
        compose.onNodeWithTag("a2ui:Carousel").performTouchInput { swipeLeft() }
        compose.waitForIdle()
        compose.onAllNodesWithTag("a2ui:Text")[0].assertExists()
        compose.onNodeWithText("1").assertExists()
    }

    @Test
    fun tabsHonourSelectedIndexAndSwitchOnTap() {
        show(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Tabs","selectedIndex":1,"tabs":[{"title":"TabA","child":"x"},{"title":"TabB","child":"y"}]},
              {"id":"x","component":"Text","text":"first body"},{"id":"y","component":"Text","text":"second body"}]}""",
        )
        compose.onNodeWithText("second body").assertExists()
        compose.onNodeWithText("first body").assertDoesNotExist()
        compose.onNodeWithText("TabA").performClick()
        compose.onNodeWithText("first body").assertExists()
        compose.onNodeWithText("second body").assertDoesNotExist()
    }

    private fun accordion(multiple: Boolean) = show(
        """{"surfaceId":"s","revision":1,"components":[{"id":"root","component":"Accordion","multiple":$multiple,
          "items":[{"title":"HeadA","text":"bodyA"},{"title":"HeadB","text":"bodyB"}]}]}""",
    )

    @Test
    fun accordionSingleClosesTheOtherRow() {
        accordion(false)
        compose.onNodeWithText("HeadA").performClick()
        compose.onNodeWithText("bodyA").assertExists()
        compose.onNodeWithText("HeadB").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("bodyB").assertExists()
        compose.onNodeWithText("bodyA").assertDoesNotExist()
    }

    @Test
    fun accordionMultipleKeepsBothRowsOpen() {
        accordion(true)
        compose.onNodeWithText("HeadA").performClick()
        compose.onNodeWithText("HeadB").performClick()
        compose.waitForIdle()
        compose.onNodeWithText("bodyA").assertExists()
        compose.onNodeWithText("bodyB").assertExists()
    }

    @Test
    fun listTemplateExpandsOneChildPerItem() {
        compose.setContent { DysonTheme { RenderExample("List") } }
        compose.onAllNodesWithTag("a2ui:Text").assertCountEquals(2)
        compose.onNodeWithText("a").assertExists()
        compose.onNodeWithText("b").assertExists()
    }

    @Test
    fun everyLayoutExampleRendersItsNode() {
        val names = layoutRenderers.keys.toList()
        var name by mutableStateOf(names.first())
        compose.setContent { DysonTheme { key(name) { RenderExample(name) } } }
        for (n in names) {
            name = n
            compose.waitForIdle()
            compose.onNodeWithTag("a2ui:$n").assertExists()
            compose.onNodeWithTag("S6.k1").assertDoesNotExist() // no "Shown on desktop" card
        }
    }
}
