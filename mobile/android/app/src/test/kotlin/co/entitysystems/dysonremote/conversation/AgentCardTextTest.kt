package co.entitysystems.dysonremote.conversation

import android.content.res.Resources
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import co.entitysystems.dysonremote.protocol.AgentNodeDto
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** Mirrors src/Harness/Harness.Tests/DysonAgentCardTextTests.cs (plan 480): same cases, same expected words. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class AgentCardTextTest {
    private val res: Resources = ApplicationProvider.getApplicationContext<android.content.Context>().resources

    private fun node(
        status: String = "Active",
        running: Boolean = true,
        mode: String = "Drone",
        title: String? = "Fix it",
        subagentId: Int = 3,
        model: String? = null,
        activity: String? = null,
        done: Int? = null,
        total: Int? = null,
    ) = AgentNodeDto("id", subagentId, mode, title, status, running, model, activity, done, total)

    @Test
    fun cueMapsEverySessionStatus() {
        val rows = mapOf(
            "Active" to AgentCue.Running,
            "Completed" to AgentCue.Completed,
            "Failed" to AgentCue.Failed,
            "Blocked" to AgentCue.Blocked,
            "Stopped" to AgentCue.Stopped,
            "Interrupted" to AgentCue.Interrupted,
        )
        for ((status, cue) in rows) {
            assertEquals(cue, agentCue(status, false))
            assertEquals(cue, agentCue(status.uppercase(), false))
        }
    }

    @Test
    fun cueUnknownBlankAndRunningOverride() {
        assertEquals(AgentCue.Unknown, agentCue("Paused", false))
        assertEquals(AgentCue.Unknown, agentCue("  ", false))
        assertEquals(AgentCue.Unknown, agentCue(null, false))
        assertEquals(AgentCue.Running, agentCue("Completed", true))
        assertEquals(AgentCue.Running, agentCue("Failed", true))
        assertEquals(AgentCue.Running, agentCue(null, true))
    }

    @Test
    fun statusLabelCoversEveryCue() {
        val rows = listOf(
            AgentCue.Running to "Running",
            AgentCue.Completed to "Done",
            AgentCue.Failed to "Failed",
            AgentCue.Blocked to "Blocked",
            AgentCue.Stopped to "Stopped",
            AgentCue.Interrupted to "Interrupted",
            AgentCue.Unknown to "Unknown",
        )
        assertEquals(AgentCue.entries.toSet(), rows.map { it.first }.toSet())
        for ((cue, label) in rows) assertEquals(label, agentStatusLabel(res, cue))

        assertEquals("Paused", agentStatusLabel(res, AgentCue.Unknown, "  Paused "))
        assertEquals("Unknown", agentStatusLabel(res, AgentCue.Unknown, " "))
        assertEquals("Done", agentStatusLabel(res, AgentCue.Completed, "Completed"))
    }

    @Test
    fun modeLabelSplitsPascalCaseAndDefaults() {
        for (mode in listOf("Ask", "Plan", "Work", "Explore", "Drone", "Security Review", "Bug Review", "Meta Agent Drone")) {
            assertEquals(mode, agentModeLabel(res, mode))
        }
        assertEquals("Meta Agent Drone", agentModeLabel(res, "MetaAgentDrone"))
        assertEquals("Bug Review", agentModeLabel(res, "BugReview"))
        assertEquals("Drone", agentModeLabel(res, " Drone "))
        assertEquals("my-agent", agentModeLabel(res, "my-agent"))
        assertEquals("Agent", agentModeLabel(res, null))
        assertEquals("Agent", agentModeLabel(res, "  "))
    }

    @Test
    fun displayTitleTrimsOrFallsBackToMode() {
        assertEquals("Hello", agentDisplayTitle(res, "  Hello ", "Drone"))
        assertEquals("Bug Review", agentDisplayTitle(res, null, "BugReview"))
        assertEquals("Explore", agentDisplayTitle(res, " ", "Explore"))
        assertEquals("Agent", agentDisplayTitle(res, null, null))
    }

    @Test
    fun todoEdgeCases() {
        assertNull(agentTodoDone(null, null))
        assertNull(agentTodoDone(1, null))
        assertNull(agentTodoDone(0, 0))
        assertNull(agentTodoDone(1, -1))
        assertEquals(2, agentTodoDone(2, 5))
        assertEquals(0, agentTodoDone(null, 5))
        assertEquals(5, agentTodoDone(9, 5))

        assertNull(agentTodoAccessible(res, null, null))
        assertNull(agentTodoAccessible(res, 0, 0))
        assertEquals("2 of 5 tasks complete", agentTodoAccessible(res, 2, 5))
        assertEquals("0 of 1 tasks complete", agentTodoAccessible(res, 0, 1))
    }

    @Test
    fun accessibleNameJoinsPresentPartsOnly() {
        assertEquals("Fix it #3, Drone, Running", agentAccessibleName(res, node()))
        assertEquals(
            "Fix it #3, Drone, Running, 2 of 5 tasks complete, Editing X, m1",
            agentAccessibleName(res, node(model = "m1", activity = "  Editing X ", done = 2, total = 5)),
        )
        assertEquals("Drone #4, Drone, Failed", agentAccessibleName(res, node("Failed", false, title = null, subagentId = 4)))
        assertEquals("Fix it, Drone, Blocked", agentAccessibleName(res, node("Blocked", false, subagentId = 0)))
        assertEquals("Fix it #3, Meta Agent Drone, Done", agentAccessibleName(res, node("Completed", false, mode = "MetaAgentDrone")))
        assertEquals("Fix it #3, Drone, Paused", agentAccessibleName(res, node("Paused", false)))
    }

    @Test
    fun accessibleNameHidesModelEqualToParent() {
        val n = node(model = "m1")
        assertEquals("Fix it #3, Drone, Running", agentAccessibleName(res, n, "m1"))
        assertEquals("Fix it #3, Drone, Running, m1", agentAccessibleName(res, n, "m2"))
        assertEquals("Fix it #3, Drone, Running, m1", agentAccessibleName(res, n, null))
    }

    @Test
    fun showNestedModelLabelIsOrdinal() {
        assertFalse(showNestedModelLabel(null, "p"))
        assertFalse(showNestedModelLabel("  ", "p"))
        assertFalse(showNestedModelLabel("same", "same"))
        assertTrue(showNestedModelLabel("child", "parent"))
        assertTrue(showNestedModelLabel("child", null))
        assertTrue(showNestedModelLabel("Same", "same"))
    }
}
