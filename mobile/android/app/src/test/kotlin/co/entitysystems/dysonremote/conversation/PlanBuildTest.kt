package co.entitysystems.dysonremote.conversation

import co.entitysystems.dysonremote.protocol.PlanDto
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class PlanBuildTest {
    @Test
    fun everyFixtureCaseMatchesTheDesktopBuildPrompt() {
        val cases = Json.parseToJsonElement(
            checkNotNull(javaClass.getResourceAsStream("/v1/plan-build-message.json")) { "v1/plan-build-message.json is not on the test classpath" }
                .readBytes().toString(Charsets.UTF_8),
        ).jsonObject.getValue("cases").jsonArray
        assertTrue(cases.isNotEmpty())
        for (c in cases) {
            val o = c.jsonObject
            val title = o.getValue("title").takeIf { it !is JsonNull }?.jsonPrimitive?.content
            assertEquals(o.getValue("name").jsonPrimitive.content, o.getValue("message").jsonPrimitive.content, planBuildMessage(o.getValue("planId").jsonPrimitive.content.toLong(), title))
        }
    }

    @Test
    fun canBuildMatchesTheDesktopRule() {
        assertTrue(canBuildPlan("Draft", true))
        assertTrue(canBuildPlan("Stale", true))
        assertTrue(canBuildPlan("Completed", true))
        assertTrue(canBuildPlan(null, true)) // unknown status: the desktop parses it as Draft
        assertTrue(canBuildPlan("SomeFuture", true))
        assertFalse(canBuildPlan("Building", true))
        assertFalse(canBuildPlan("building", true))
        assertFalse(canBuildPlan("Draft", false))
    }

    private fun state(
        status: String = "Draft",
        listStatus: String? = null,
        body: Loadable<String> = Loadable.Ready("body"),
        editor: PlanCommentEditor? = null,
        build: PlanBuild = PlanBuild.Idle,
        enabled: Boolean = true,
        connected: Boolean = true,
    ) = MetaPanelUiState(
        plans = Loadable.Ready(listOfNotNull(listStatus?.let { PlanDto(7, "p", it, "2026-12-06T08:15:00Z") })),
        planSheet = PlanSheetState(7, "p", body, CommentUi(editor = editor), status = status, build = build),
        commentsEnabled = enabled,
        connected = connected,
    )

    @Test
    fun visibilityFollowsStatusConnectionEditorAndBody() {
        assertTrue(state().planBuildShown())
        assertFalse(state(status = "Building").planBuildShown())
        assertFalse(state(status = "Draft", listStatus = "Building").planBuildShown()) // the live list wins
        assertTrue(state(status = "Building", listStatus = "Stale").planBuildShown())
        assertFalse(state(connected = false).planBuildShown())
        assertFalse(state(enabled = false).planBuildShown()) // read-only, no send path
        assertFalse(state(editor = PlanCommentEditor("q")).planBuildShown())
        assertFalse(state(body = Loadable.Loading).planBuildShown())
        assertFalse(state(body = Loadable.Failed).planBuildShown())
        assertFalse(MetaPanelUiState().planBuildShown())
        // In flight or requested: kept on screen (disabled) even while the status catches up.
        assertTrue(state(listStatus = "Building", build = PlanBuild.Sending).planBuildShown())
        assertTrue(state(connected = false, build = PlanBuild.Requested).planBuildShown())
    }

    @Test
    fun aRequestSettlesOnceThePlanIsBuilding() {
        assertEquals(PlanBuild.Requested, state(build = PlanBuild.Requested).settleBuild().planSheet!!.build)
        assertEquals(PlanBuild.Idle, state(listStatus = "Building", build = PlanBuild.Requested).settleBuild().planSheet!!.build)
        assertEquals(PlanBuild.Failed, state(build = PlanBuild.Failed).settleBuild().planSheet!!.build)
        // A stale error does not come back when the plan later leaves Building.
        assertEquals(PlanBuild.Idle, state(listStatus = "Building", build = PlanBuild.Failed).settleBuild().planSheet!!.build)
    }
}
