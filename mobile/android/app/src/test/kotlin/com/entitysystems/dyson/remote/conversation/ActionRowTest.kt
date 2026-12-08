package com.entitysystems.dyson.remote.conversation

import androidx.compose.ui.test.assertHasClickAction
import androidx.compose.ui.test.assertIsEnabled
import androidx.compose.ui.test.assertIsNotEnabled
import androidx.compose.ui.test.hasAnyDescendant
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.isNotEnabled
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.files.FuncRoute
import com.entitysystems.dyson.remote.protocol.ActionDto
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** S6.d10: phone actions are buttons, everything else is the disabled, PC-icon, "Runs on PC only" button. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class ActionRowTest {
    @get:Rule
    val compose = createComposeRule()

    private fun row(actions: List<ActionDto>, loading: FuncRoute? = null, onAction: ((FuncRoute) -> Unit)? = {}) {
        compose.setContent { DysonTheme { ActionRow(actions, onAction, loading) } }
    }

    /** The TalkBack label is on the focusable wrapper; the button inside it (unmerged tree) is the disabled one holding the label text. */
    private fun assertPcOnly(label: String) {
        compose.onNodeWithContentDescription("$label. Runs on PC only").assertExists().assertHasClickAction()
        compose.onNode(isNotEnabled() and hasAnyDescendant(hasText(label)), useUnmergedTree = true).assertExists()
    }

    @Test
    fun aPhoneActionCallsBackWithItsRoute() {
        val got = ArrayList<FuncRoute>()
        row(listOf(ActionDto("Open plan", "open_plan:464", "phone"), ActionDto("Docs", "open_url:https://example.com", "phone")), onAction = { got += it })
        compose.onNodeWithTag("S6.d10").assertExists()
        compose.onNodeWithText("Open plan").assertIsEnabled().performClick()
        compose.onNodeWithText("Docs").performClick()
        assertEquals(listOf(FuncRoute.OpenPlan(464), FuncRoute.OpenUrl("https://example.com")), got)
    }

    @Test
    fun aPcActionIsDisabledLabelledAndStillFocusable() {
        val got = ArrayList<FuncRoute>()
        row(listOf(ActionDto("Rebuild", "rebuild_index", "pc")), onAction = { got += it })
        assertPcOnly("Rebuild") // exposed (not cleared) with a click action: TalkBack can focus it and a tap explains it
        assertTrue(got.isEmpty())
    }

    @Test
    fun anUnknownRunsOnIsPcOnlyEvenWithARoutableFunc() {
        val got = ArrayList<FuncRoute>()
        row(listOf(ActionDto("Wear it", "open_plan:7", "watch")), onAction = { got += it })
        assertPcOnly("Wear it")
        assertTrue(got.isEmpty())
    }

    @Test
    fun aPhoneActionWhoseFuncFailsTheCheckIsPcOnly() {
        row(listOf(ActionDto("Secrets", "open_file:../secrets.txt", "phone")))
        assertPcOnly("Secrets")
    }

    @Test
    fun theLoadingRouteDisablesOnlyItsButton() {
        row(listOf(ActionDto("Plan", "open_plan:1", "phone"), ActionDto("Other", "open_plan:2", "phone")), loading = FuncRoute.OpenPlan(1))
        compose.onNodeWithText("Plan").assertIsNotEnabled()
        compose.onNodeWithText("Other").assertIsEnabled()
    }

    @Test
    fun actionsFormAGridOfEquallySizedButtons() {
        row(
            listOf(
                ActionDto("Trailer with disclaimer", "open_plan:1", "phone"),
                ActionDto("Raw recorder cut", "open_plan:2", "phone"),
                ActionDto("Progress notes", "open_plan:3", "phone"),
                ActionDto("Go", "open_plan:4", "phone"),
                ActionDto("Rebuild the whole index", "rebuild_index", "pc"),
            ),
        )
        val sizes = listOf("Trailer with disclaimer", "Raw recorder cut", "Progress notes", "Go").map {
            compose.onNodeWithText(it).fetchSemanticsNode().size
        }
        assertEquals("all phone buttons share one size: $sizes", 1, sizes.toSet().size)
        val pc = compose.onNodeWithContentDescription("Rebuild the whole index. Runs on PC only").fetchSemanticsNode().size
        assertEquals(sizes.first(), pc)
        assertTrue("no per-letter wrapping: ${sizes.first()}", sizes.first().width >= 100)
    }

    @Test
    fun withoutAHandlerPhoneButtonsAreDisabled() {
        row(listOf(ActionDto("Plan", "open_plan:1", "phone")), onAction = null)
        compose.onNodeWithText("Plan").assertIsNotEnabled()
    }
}
