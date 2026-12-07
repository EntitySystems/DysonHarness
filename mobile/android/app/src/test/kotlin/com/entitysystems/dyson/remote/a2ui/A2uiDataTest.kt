package com.entitysystems.dyson.remote.a2ui

import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.hasSetTextAction
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTextInput
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiDataTest {
    @get:Rule
    val compose = createComposeRule()

    private fun surface(json: String): JsonObject = DysonJson.parseToJsonElement(json).jsonObject

    private val mine = listOf(
        "ListItem", "Stat", "StatGroup", "KeyValueList", "Timeline", "Progress", "RadialProgress", "Rating", "TagList", "Avatar",
        "AvatarGroup", "Agenda", "Map", "Table", "TableSection", "TableRow", "TableCell", "DataTable", "ComparisonTable",
        "Chart", "BarChart", "LineChart", "AreaChart", "PieChart", "Sparkline", "Gauge",
    )

    @Test
    fun registryCoversEveryComponentOfTheSlice() {
        for (name in mine) assertEquals("$name has a renderer", true, A2uiRegistry.renderers.containsKey(name))
    }

    @Test
    fun everyExampleRendersUnderItsTag() {
        var current by mutableStateOf(mine[0])
        compose.setContent { DysonTheme { key(current) { RenderExample(current) } } }
        for (name in mine) {
            current = name
            compose.waitForIdle()
            compose.onNodeWithTag("a2ui:$name").assertExists()
        }
    }

    @Test
    fun wideTableKeepsAllTwentyColumnsInTheScroller() {
        val cols = (0 until 20).joinToString(",") { "\"C$it\"" }
        val row = (0 until 20).joinToString(",") { "\"v$it\"" }
        val json = """{"surfaceId":"s","revision":1,"dataModel":{},"components":[{"id":"root","component":"Table","columns":[$cols],"rows":[[$row]]}]}"""
        compose.setContent { DysonTheme { A2uiSurface(surface(json), "t", A2uiContext.Preview) } }
        compose.onNodeWithText("C19").assertExists()
        compose.onNodeWithText("v19").assertExists()
    }

    private val dataTable = """
        {"surfaceId":"s","revision":1,"dataModel":{},"components":[{"id":"root","component":"DataTable","searchable":true,"pageSize":2,
          "columns":[{"key":"n","label":"Name"},{"key":"v","label":"Val","format":"number"}],
          "rows":[{"n":"alpha","v":3},{"n":"beta","v":1},{"n":"gamma","v":2}]}]}
    """

    @Test
    fun dataTablePagesAndFilters() {
        compose.setContent { DysonTheme { A2uiSurface(surface(dataTable), "t", A2uiContext.Preview) } }
        compose.onNodeWithText("alpha").assertExists()
        compose.onNodeWithText("Page 1 of 2 · 3 rows").assertExists()
        compose.onNodeWithText("Next").performClick()
        compose.onNodeWithText("Page 2 of 2 · 3 rows").assertExists()
        compose.onNodeWithText("gamma").assertExists()
        compose.onNode(hasSetTextAction()).performTextInput("bet")
        compose.onNodeWithText("beta").assertExists()
        compose.onNode(hasSetTextAction()).performTextInput("zzz")
        compose.onNodeWithText("No matching rows").assertExists()
    }

    @Test
    fun mapMarkerTapSelectsTheRow() {
        val json = """
            {"surfaceId":"s","revision":1,"dataModel":{"sel":""},"components":[{"id":"root","component":"Map","selected":{"@path":"/sel"},
              "markers":[{"label":"Alpha","lat":1.5,"lng":2.5},{"label":"Beta","lat":3.0,"lng":4.0,"category":"cafe"}]}]}
        """
        compose.setContent { DysonTheme { A2uiSurface(surface(json), "t", A2uiContext.Preview) } }
        compose.onNodeWithText("Beta").performClick()
        compose.onNodeWithText("Beta").assertIsSelected()
    }

    @Test
    fun tableHelpersSortFilterAndPage() {
        assertEquals(listOf(0, 1, 2), sortCells(listOf(DCell("2", 2.0), DCell("10", 10.0), DCell.Empty), false))
        assertEquals(listOf(1, 0, 2), sortCells(listOf(DCell("2", 2.0), DCell("10", 10.0), DCell.Empty), true))
        assertEquals(listOf(1), filterRows(listOf(listOf(DCell("x", null)), listOf(DCell("Beta", null))), " BET "))
        assertEquals("Yes", display(kotlinx.serialization.json.JsonPrimitive(true), null).text)
        assertEquals("$1.50", display(kotlinx.serialization.json.JsonPrimitive("1.5"), "currency").text)
        assertEquals("AL", initials("ada lovelace"))
        assertEquals("?", initials("  "))
        assertEquals(listOf(2, 2, 2, 2, 1), stars(4.5))
    }
}
