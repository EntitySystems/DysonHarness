package co.entitysystems.dysonremote.nav

import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.assert
import androidx.compose.ui.test.assertCountEquals
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertIsSelected
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onAllNodesWithTag
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.click
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performTouchInput
import androidx.compose.ui.test.swipeLeft
import androidx.compose.ui.test.swipe
import androidx.compose.ui.test.swipeRight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.clickable
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.test.assertTouchHeightIsEqualTo
import androidx.compose.ui.test.assertTouchWidthIsEqualTo
import androidx.compose.ui.unit.dp
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.hub.HubResult
import co.entitysystems.dysonremote.protocol.SessionDto
import co.entitysystems.dysonremote.protocol.WorkDirectoryDto
import co.entitysystems.dysonremote.ui.theme.DysonTheme
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.test.StandardTestDispatcher
import kotlinx.coroutines.test.TestScope
import kotlinx.coroutines.test.runCurrent
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

class MetaNavPureTest {
    @Test
    fun metaRootStackIsJustTheMetaConversation() {
        assertEquals(listOf<Route>(Route.Conversation("h", "w", "m", isMeta = true)), metaRootStack("h", "w", "m"))
    }

    @Test
    fun openingARouteAlreadyOnTheStackPopsBackToItInsteadOfDuplicating() {
        val a = Route.Conversation("h", "w", "m", isMeta = true)
        val s = Route.Sessions("h", "w")
        assertEquals(listOf<Route>(a, s), stackAfterOpen(listOf<Route>(a), s))
        assertEquals(listOf<Route>(a, s), stackAfterOpen(listOf<Route>(a, s, Route.Conversation("h", "w", "x")), s))
        assertEquals(listOf<Route>(a, s), stackAfterOpen(listOf<Route>(a, s), s))
    }
}

@OptIn(ExperimentalCoroutinesApi::class)
class MetaOpenerTest {
    private val dir = WorkDirectoryDto("w1", "Proj", "/p")

    @Test
    fun successOpensTheMetaRootAndClearsProgress() {
        val scope = TestScope(StandardTestDispatcher())
        var opened: Pair<String, String>? = null
        val o = MetaOpener(scope, { HubResult.Ok(SessionDto("m1", null, "Meta Agent", "Idle", isMetaAgent = true)) }) { d, s -> opened = d.id to s.id }
        o.open(dir)
        assertEquals("w1", o.openingId)
        scope.runCurrent()
        assertNull(o.openingId)
        assertNull(o.failed)
        assertEquals("w1" to "m1", opened)
    }

    @Test
    fun failureKeepsTheListAndOffersARetryOfTheSameDirectory() {
        val scope = TestScope(StandardTestDispatcher())
        var calls = 0
        var opened = false
        val o = MetaOpener(scope, { calls++; HubResult.Failed("x") }) { _, _ -> opened = true }
        o.open(dir)
        scope.runCurrent()
        assertEquals(dir, o.failed)
        assertNull(o.openingId)
        assertEquals(false, opened)
        o.open(dir) // Retry
        scope.runCurrent()
        assertEquals(2, calls)
    }

    @Test
    fun anOlderDesktopWithoutOpenMetaSessionFallsBackToTheSessionList() {
        val scope = TestScope(StandardTestDispatcher())
        var fallback: String? = null
        val o = MetaOpener(
            scope,
            { HubResult.Failed("Failed to invoke 'OpenMetaSession' due to an error on the server. HubException: Method does not exist.") },
            onUnsupported = { fallback = it.id },
        ) { _, _ -> }
        o.open(dir)
        scope.runCurrent()
        assertEquals("w1", fallback)
        assertNull(o.failed)
    }

    @Test
    fun aSecondTapWhileOpeningIsIgnored() {
        val scope = TestScope(StandardTestDispatcher())
        var calls = 0
        val o = MetaOpener(scope, { calls++; HubResult.Failed("x") }) { _, _ -> }
        o.open(dir)
        o.open(WorkDirectoryDto("w2", "Other", "/o"))
        scope.runCurrent()
        assertEquals(1, calls)
    }
}

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class WorkDirDrawerUiTest {
    @get:Rule
    val compose = createComposeRule()

    private val dirs = listOf(WorkDirectoryDto("w1", "Alpha", "/a"), WorkDirectoryDto("w2", "Beta", "/b"))

    private fun sheet(opening: String? = null, failed: WorkDirectoryDto? = null, calls: MutableList<String> = mutableListOf()) = compose.setContent {
        DysonTheme {
            WorkDirDrawerSheet(
                hostName = "Desk", dirs = dirs, currentWorkDirId = "w2", openingId = opening, openFailed = failed,
                onPick = { calls += "pick:${it.id}" }, onAllSessions = { calls += "sessions" }, onHosts = { calls += "hosts" },
                onSettings = { calls += "settings" },
            )
        }
    }

    @Test
    fun listsTheDirectoriesMarksTheCurrentOneAndCallsBack() {
        val calls = mutableListOf<String>()
        sheet(calls = calls)
        compose.onNodeWithText("Desk").assertIsDisplayed()
        compose.onAllNodesWithTag("S11.b.row").assertCountEquals(2)
        compose.onNodeWithText("Beta").assertIsSelected()
        compose.onAllNodesWithTag("S11.b.current", useUnmergedTree = true).assertCountEquals(1)
        compose.onNodeWithText("Alpha").performClick()
        compose.onNodeWithTag("S11.c").performClick()
        compose.onNodeWithTag("S11.d").performClick()
        compose.onNodeWithTag("S11.a.settings").performClick()
        assertEquals(listOf("pick:w1", "sessions", "hosts", "settings"), calls)
    }

    @Test
    fun anOpeningRowShowsProgressAndIgnoresTaps() {
        val calls = mutableListOf<String>()
        sheet(opening = "w1", calls = calls)
        compose.onNodeWithTag("S11.b.opening", useUnmergedTree = true).assertExists()
        compose.onNodeWithText("Beta").performClick()
        assertEquals(emptyList<String>(), calls)
    }

    @Test
    fun aFailedOpenShowsTheErrorRowAndRetryPicksTheSameDirectory() {
        val calls = mutableListOf<String>()
        sheet(failed = dirs[0], calls = calls)
        compose.onNodeWithTag("S0.b").assertIsDisplayed()
        compose.onNodeWithText("Retry").performClick()
        assertEquals(listOf("pick:w1"), calls)
    }

    @Test
    fun theDrawerHostHasNoNodesWhileClosedAndShowsTheSheetWhileOpen() {
        var open by androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            DysonTheme {
                WorkDirDrawerHost(open, { open = false }, drawerContent = { WorkDirDrawerSheet("Desk", dirs, "w1", null, null, {}, {}, {}, {}) }, content = { androidx.compose.material3.Text("body") })
            }
        }
        compose.waitForIdle()
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
        open = true
        compose.waitForIdle()
        compose.onNodeWithTag("S11").assertIsDisplayed()
        open = false // a close must stick, and the drawer must open again afterwards
        compose.waitForIdle()
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
        open = true
        compose.waitForIdle()
        compose.onNodeWithTag("S11").assertIsDisplayed()
    }

    private fun edgeHost(open: androidx.compose.runtime.MutableState<Boolean>) = compose.setContent {
        DysonTheme {
            WorkDirDrawerHost(
                open = open.value, onClose = { open.value = false }, onOpen = { open.value = true },
                drawerContent = { WorkDirDrawerSheet("Desk", dirs, "w1", null, null, {}, {}, {}, {}) },
                content = { androidx.compose.foundation.layout.Box(androidx.compose.ui.Modifier.fillMaxSize()) { androidx.compose.material3.Text("body") } },
            )
        }
    }

    @Test
    fun aRightwardDragFromTheLeftEdgeStripOpensTheDrawer() {
        val open = androidx.compose.runtime.mutableStateOf(false)
        edgeHost(open)
        compose.waitForIdle()
        compose.onNodeWithTag("S6.a.edge").performTouchInput { swipe(androidx.compose.ui.geometry.Offset(1f, centerY), androidx.compose.ui.geometry.Offset(width + 120f, centerY)) } // a real drag leaves the 32 dp strip
        compose.waitForIdle()
        assertEquals(true, open.value)
        compose.onNodeWithTag("S11").assertIsDisplayed()
        compose.onAllNodesWithTag("S6.a.edge").assertCountEquals(0) // the strip steps aside while the drawer is open
    }

    @Test
    fun aTapOrVerticalOrLeftwardDragOnTheEdgeStripKeepsTheDrawerClosedAndReachesTheContent() {
        val open = androidx.compose.runtime.mutableStateOf(false)
        var taps = 0
        compose.setContent {
            DysonTheme {
                WorkDirDrawerHost(
                    open = open.value, onClose = { open.value = false }, onOpen = { open.value = true },
                    drawerContent = { WorkDirDrawerSheet("Desk", dirs, "w1", null, null, {}, {}, {}, {}) },
                    content = { androidx.compose.foundation.layout.Box(androidx.compose.ui.Modifier.fillMaxSize().testTag("body").clickable { taps++ }) },
                )
            }
        }
        compose.waitForIdle()
        compose.onNodeWithTag("S6.a.edge").performTouchInput { swipeLeft() }
        compose.onNodeWithTag("S6.a.edge").performTouchInput { swipe(androidx.compose.ui.geometry.Offset(4f, centerY - 60f), androidx.compose.ui.geometry.Offset(8f, centerY + 60f)) }
        compose.onNodeWithTag("S6.a.edge").performTouchInput { click(androidx.compose.ui.geometry.Offset(4f, centerY)) }
        compose.waitForIdle()
        assertEquals(false, open.value)
        // The strip only excludes the system gesture: nothing was consumed, so the chat saw all three gestures (short drags read as taps here).
        assertEquals(3, taps)
    }

    @Test
    fun withoutOnOpenThereIsNoEdgeStripAndAnEdgeDragDoesNothing() {
        val open = androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            DysonTheme {
                WorkDirDrawerHost(open.value, { open.value = false }, drawerContent = { WorkDirDrawerSheet("Desk", dirs, "w1", null, null, {}, {}, {}, {}) }, onOpen = null) {
                    androidx.compose.foundation.layout.Box(androidx.compose.ui.Modifier.fillMaxSize().testTag("body"))
                }
            }
        }
        compose.waitForIdle()
        compose.onAllNodesWithTag("S6.a.edge").assertCountEquals(0)
        compose.onNodeWithTag("body").performTouchInput { swipe(androidx.compose.ui.geometry.Offset(1f, centerY), androidx.compose.ui.geometry.Offset(200f, centerY)) }
        compose.waitForIdle()
        assertEquals(false, open.value)
    }

    @Test
    fun aRightwardDragInTheMiddleOfTheContentDoesNotOpenTheDrawer() {
        val open = androidx.compose.runtime.mutableStateOf(false)
        edgeHost(open)
        compose.waitForIdle()
        compose.onNodeWithText("body").performTouchInput { swipeRight() }
        compose.waitForIdle()
        assertEquals(false, open.value)
    }

    /** Host open from the start, [open] mirrors AppNav's menuOpen; picks close it like AppNav does. */
    private fun openHost(calls: MutableList<String>, openState: androidx.compose.runtime.MutableState<Boolean>, onDispatcher: (androidx.activity.OnBackPressedDispatcher) -> Unit = {}) = compose.setContent {
        onDispatcher(androidx.activity.compose.LocalOnBackPressedDispatcherOwner.current!!.onBackPressedDispatcher)
        DysonTheme {
            WorkDirDrawerHost(
                open = openState.value,
                onClose = { calls += "close"; openState.value = false },
                drawerContent = {
                    WorkDirDrawerSheet(
                        "Desk", dirs, "w1", null, null,
                        onPick = { calls += "pick:${it.id}"; openState.value = false },
                        onAllSessions = { calls += "sessions"; openState.value = false },
                        onHosts = { calls += "hosts"; openState.value = false },
                        onSettings = { calls += "settings"; openState.value = false },
                    )
                },
                content = { androidx.compose.material3.Text("body") },
            )
        }
    }

    @Test
    @Config(sdk = [35], qualifiers = "w600dp-h800dp") // the default 320 dp window is narrower than the sheet: no scrim would show
    fun aScrimTapClosesTheDrawer() {
        val open = androidx.compose.runtime.mutableStateOf(true)
        openHost(mutableListOf(), open)
        compose.waitForIdle()
        compose.onNodeWithTag("S11").assertIsDisplayed()
        // The scrim fills the window and the sheet draws over its start side: tap the end edge, which only the scrim covers.
        compose.onNode(androidx.compose.ui.test.hasContentDescription("Close navigation menu")).performTouchInput { click(androidx.compose.ui.geometry.Offset(width - 4f, centerY)) }
        compose.waitForIdle()
        assertEquals(false, open.value)
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
    }

    @Test
    fun aLeftSwipeClosesTheDrawer() {
        val open = androidx.compose.runtime.mutableStateOf(true)
        openHost(mutableListOf(), open)
        compose.waitForIdle()
        compose.onNodeWithTag("S11").performTouchInput { swipeLeft() }
        compose.waitForIdle()
        assertEquals(false, open.value)
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
    }

    @Test
    fun systemBackClosesTheDrawer() {
        val open = androidx.compose.runtime.mutableStateOf(true)
        var dispatcher: androidx.activity.OnBackPressedDispatcher? = null
        openHost(mutableListOf(), open) { dispatcher = it }
        compose.waitForIdle()
        compose.runOnUiThread { dispatcher!!.onBackPressed() }
        compose.waitForIdle()
        assertEquals(false, open.value)
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
    }

    private fun pickAndExpectClosed(pick: () -> Unit) {
        val open = androidx.compose.runtime.mutableStateOf(true)
        openHost(mutableListOf(), open)
        compose.waitForIdle()
        pick()
        compose.waitForIdle()
        assertEquals(false, open.value)
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
    }

    @Test
    fun choosingTheCurrentWorkDirectoryClosesTheDrawer() = pickAndExpectClosed { compose.onNodeWithText("Alpha").performClick() }

    @Test
    fun choosingAllSessionsClosesTheDrawer() = pickAndExpectClosed { compose.onNodeWithTag("S11.c").performClick() }

    @Test
    fun choosingSwitchDesktopClosesTheDrawer() = pickAndExpectClosed { compose.onNodeWithTag("S11.d").performClick() }

    @Test
    fun theHeaderCogIsLabelledSettingsWithA48dpTarget() {
        openHost(mutableListOf(), androidx.compose.runtime.mutableStateOf(true))
        compose.waitForIdle()
        compose.onNodeWithTag("S11.a.settings")
            .assertIsDisplayed()
            .assert(androidx.compose.ui.test.hasContentDescription("Settings"))
            .assert(androidx.compose.ui.test.hasClickAction())
            .assertTouchHeightIsEqualTo(48.dp)
            .assertTouchWidthIsEqualTo(48.dp)
    }

    /** Mirrors AppNav's ConversationRoute: the cog closes the drawer and shows the S12 sheet over the Meta root. */
    @Test
    fun tappingTheCogClosesTheDrawerAndSlidesUpTheSettingsSheet() {
        val open = androidx.compose.runtime.mutableStateOf(true)
        val settings = androidx.compose.runtime.mutableStateOf(false)
        compose.setContent {
            DysonTheme {
                WorkDirDrawerHost(
                    open = open.value,
                    onClose = { open.value = false },
                    drawerContent = { WorkDirDrawerSheet("Desk", dirs, "w1", null, null, {}, {}, {}, onSettings = { open.value = false; settings.value = true }) },
                    content = { androidx.compose.material3.Text("body") },
                )
                if (settings.value) {
                    co.entitysystems.dysonremote.settings.SettingsScreen(
                        settings = co.entitysystems.dysonremote.storage.AppSettings(), system = co.entitysystems.dysonremote.settings.SettingsSystem(),
                        onClose = { settings.value = false },
                        onKeepConnected = {}, onAutoReconnect = {}, onInterval = {}, onNotifyAttention = {}, onExactAlarm = {}, onNotifications = {}, onBattery = {},
                    )
                }
            }
        }
        compose.waitForIdle()
        compose.onNodeWithTag("S11.a.settings").performClick()
        compose.waitForIdle()
        assertEquals(false, open.value)
        compose.onAllNodesWithTag("S11").assertCountEquals(0)
        compose.onNodeWithTag("S12").assertIsDisplayed()
        compose.onNodeWithTag("S12.b1").assertExists()
        compose.onNodeWithTag("S12.a.close").performClick()
        compose.waitForIdle()
        compose.onAllNodesWithTag("S12").assertCountEquals(0)
    }
}
