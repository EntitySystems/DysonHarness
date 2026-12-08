package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.width
import androidx.compose.ui.Modifier
import androidx.compose.ui.test.getBoundsInRoot
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.width
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** Containers stretch to the width their parent gives them (phone: 393 dp); a Table shares that width between its columns. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35], qualifiers = "w393dp-h851dp") // the realme RMX3461 portrait width
class A2uiWidthTest {
    @get:Rule
    val compose = createComposeRule()

    private fun surface(json: String): JsonObject = DysonJson.parseToJsonElement(json).jsonObject

    private fun showAt393(json: String) = compose.setContent {
        DysonTheme { Box(Modifier.width(393.dp)) { A2uiSurface(surface(json), "t1", A2uiContext.Inert) } }
    }

    private fun assertWidth(expected: Dp, actual: Dp, what: String) =
        assertEquals("$what width", expected.value, actual.value, 1f)

    @Test
    fun tableInsideTabsInsideColumnFillsTheWidth() {
        showAt393(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Column","children":["tabs"]},
              {"id":"tabs","component":"Tabs","tabs":[{"title":"Raised","child":"tbl"}]},
              {"id":"tbl","component":"Table","columns":["Area","Events"],"rows":[["Media","NS_MEDIA_RETENTION_FAIL"],["Net","3"]]}]}""",
        )
        assertWidth(393.dp, compose.onNodeWithTag("a2ui:Table").getBoundsInRoot().width, "Table frame")
        assertWidth(393.dp, compose.onNodeWithTag("a2ui:TableBody").getBoundsInRoot().width, "Table body")
    }

    @Test
    fun tableColumnsShareTheWidthProportionallyToContent() {
        showAt393(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Table","columns":["Area","Events"],"rows":[["Media","NS_MEDIA_RETENTION_FAIL"]]}]}""",
        )
        val widths = fitColumnWidths(393.dp - 2.dp, listOf(6, 23))
        assertNotNull(widths)
        assertWidth(391.dp - 0.5.dp, widths!!.fold(0.dp) { a, b -> a + b }, "column sum")
        assertTrue("the long column gets more", widths[1] > widths[0])
        assertTrue("every column keeps at least 80 dp", widths.all { it >= 80.dp })
    }

    @Test
    fun manyColumnsStillScrollAtFixedWidth() {
        assertNull(fitColumnWidths(393.dp, List(6) { 8 }))
        assertNull(fitColumnWidths(393.dp, emptyList()))
    }

    @Test
    fun underscoreTokensGetBreakOpportunities() {
        assertEquals("NS_\u200BMEDIA_\u200BFAIL", softWrapTokens("NS_MEDIA_FAIL"))
        assertEquals("plain", softWrapTokens("plain"))
    }

    @Test
    fun statInAGridCellFillsTheCell() {
        showAt393(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Grid","columns":2,"gap":2,"children":["a","b"]},
              {"id":"a","component":"Stat","label":"Bug Review","value":"No defects"},
              {"id":"b","component":"Stat","label":"Tests","value":"1"}]}""",
        )
        val cell = (393.dp - 8.dp) / 2 - 0.5.dp
        val cards = compose.onAllNodesWithTag("a2ui:StatCard")
        assertWidth(cell, cards[0].getBoundsInRoot().width, "first Stat card")
        assertWidth(cell, cards[1].getBoundsInRoot().width, "second Stat card")
    }

    @Test
    fun statGroupKeepsTwoStatsSideBySide() {
        showAt393(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"StatGroup","items":[{"label":"A","value":"1"},{"label":"B","value":"2"}]}]}""",
        )
        val cards = compose.onAllNodesWithTag("a2ui:StatCard")
        assertEquals("same row", cards[0].getBoundsInRoot().top.value, cards[1].getBoundsInRoot().top.value, 1f)
    }

    @Test
    fun tablesInAStretchRowAndInAHorizontalListDoNotCrash() {
        showAt393(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Column","children":["row","list"]},
              {"id":"row","component":"Row","align":"stretch","children":["t1","c"]},
              {"id":"t1","component":"Table","columns":["A"],"rows":[["x"]]},
              {"id":"c","component":"ComparisonTable","options":["P","Q"],"rows":[{"feature":"f","values":[true,false]}]},
              {"id":"list","component":"List","direction":"horizontal","children":["t2"]},
              {"id":"t2","component":"Table","columns":["A","B"],"rows":[["x","y"]]}]}""",
        )
        assertEquals(2, compose.onAllNodesWithTag("a2ui:Table").fetchSemanticsNodes().size)
    }

    @Test
    fun cardAndSectionFillTheirParent() {
        showAt393(
            """{"surfaceId":"s","revision":1,"components":[
              {"id":"root","component":"Section","title":"T","children":["c"]},
              {"id":"c","component":"Card","child":"t"},{"id":"t","component":"Text","text":"x"}]}""",
        )
        assertWidth(393.dp, compose.onNodeWithTag("a2ui:Section").getBoundsInRoot().width, "Section")
        assertWidth(393.dp, compose.onNodeWithTag("a2ui:Card").getBoundsInRoot().width, "Card")
    }
}
