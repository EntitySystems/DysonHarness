package com.entitysystems.dyson.remote.a2ui

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.material3.Text
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.assertTextEquals
import androidx.compose.ui.test.junit4.v2.createComposeRule
import androidx.compose.ui.test.onNodeWithTag
import androidx.compose.ui.test.performClick
import androidx.compose.foundation.clickable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.ui.theme.DysonTheme
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

@RunWith(AndroidJUnit4::class)
@Config(sdk = [35])
class A2uiSurfaceTest {
    @get:Rule
    val compose = createComposeRule()

    private fun surface(json: String): JsonObject = DysonJson.parseToJsonElement(json).jsonObject

    /** A tiny Column + Text + Field set: enough to prove children, bindings, writes, checks and actions through the real host. */
    private val fake: Map<String, A2uiRenderer> = mapOf(
        "Column" to { n -> Column { n.RenderChildren() } },
        "Text" to { n -> Text(n.string("text")) },
        "Field" to { n ->
            Row {
                Text(n.string("value"), Modifier.testTag("value"))
                Text(n.visibleChecks().joinToString(), Modifier.testTag("checks"))
                Text("edit", Modifier.testTag("edit").clickable { n.write("value", "hello") })
                Text("go", Modifier.testTag("go").clickable { n.performAction() })
            }
        },
    )

    private val twoLevels = """
        {"surfaceId":"s","revision":1,"dataModel":{"name":""},"components":[
          {"id":"root","component":"Column","children":["t","f","x"]},
          {"id":"t","component":"Text","text":"Hello"},
          {"id":"f","component":"Field","value":{"@path":"/name"},
            "@checks":[{"condition":{"@call":"required","args":{"value":{"@path":"/name"}}},"message":"Name needed"}]},
          {"id":"x","component":"Nope"}
        ]}
    """

    @Test
    fun rendersTreeFrameTagsAndTheUnknownCard() {
        compose.setContent { DysonTheme { A2uiSurface(surface(twoLevels), "t1", A2uiContext.Inert, renderers = fake) } }
        compose.onNodeWithTag("S6.k").assertIsDisplayed()
        compose.onNodeWithTag("a2ui:Text").assertIsDisplayed()
        compose.onNodeWithTag("a2ui:Field").assertIsDisplayed()
        compose.onNodeWithTag("S6.k1").assertIsDisplayed() // "Nope" has no renderer
    }

    @Test
    fun writeUpdatesTheBindingAndChecksShowOnlyAfterAnEdit() {
        var actions = 0
        val ctx = A2uiContext(questionBound = true, onAction = { _, _ -> actions++ })
        compose.setContent { DysonTheme { A2uiSurface(surface(twoLevels), "t1", ctx, renderers = fake) } }
        compose.onNodeWithTag("checks").assertTextEquals("") // pristine: no message yet
        compose.onNodeWithTag("go").performClick()
        assertEquals("a failing @check disables the action", 0, actions)
        compose.onNodeWithTag("edit").performClick()
        compose.onNodeWithTag("value").assertTextEquals("hello")
        compose.onNodeWithTag("checks").assertTextEquals("")
        compose.onNodeWithTag("go").performClick()
        assertEquals(1, actions)
    }

    private fun assertNoActionFires(ctx: (onAction: (String, JsonObject) -> Unit) -> A2uiContext) {
        var actions = 0
        val noChecks = twoLevels.replace("\"@checks\"", "\"x-checks\"")
        compose.setContent { DysonTheme { A2uiSurface(surface(noChecks), "t1", ctx { _, _ -> actions++ }, renderers = fake) } }
        compose.onNodeWithTag("go").performClick()
        assertEquals(0, actions)
    }

    @Test
    fun actionsStayOffWhenTheSurfaceIsNotQuestionBound() = assertNoActionFires { A2uiContext(onAction = it) }

    @Test
    fun actionsStayOffWhenTheQuestionWasAnswered() = assertNoActionFires { A2uiContext(questionBound = true, answered = true, onAction = it) }

    @Test
    fun errorStripShowsLastErrorAndHostError() {
        val json = """{"surfaceId":"s","revision":2,"lastError":"bad component","dataModel":{},"components":[{"id":"root","component":"Text","text":"x"}]}"""
        compose.setContent { DysonTheme { A2uiSurface(surface(json), "t1", A2uiContext(error = "checks_failed"), renderers = fake) } }
        compose.onNodeWithTag("S6.k2").assertIsDisplayed()
    }

    @Test
    fun newRevisionResetsTheLocalModelAndDirtyFlag() {
        var revision by mutableIntStateOf(1)
        compose.setContent {
            DysonTheme { A2uiSurface(surface(twoLevels.replace("\"revision\":1", "\"revision\":$revision")), "t1", A2uiContext.Inert, renderers = fake) }
        }
        compose.onNodeWithTag("edit").performClick()
        compose.onNodeWithTag("value").assertTextEquals("hello")
        // Inert ctx is not question bound but a write is still local; a new revision starts from the agent's data model again.
        compose.runOnIdle { revision = 2 }
        compose.onNodeWithTag("value").assertTextEquals("")
    }

    @Test
    fun parserReadsEmbeddedQuestionsAndSkipsMalformedParts() {
        val data = parseA2uiSurface(
            surface(
                """{"surfaceId":"s","revision":3,"components":[{"id":"root","component":"Text"},"junk",{"component":"NoId"}],
                    "embeddedQuestions":[{"id":"q1","question":"Ok?","choices":["a"]},{"id":"q2","withdrawn":true},{"nope":1}]}""",
            ),
        )
        assertEquals(setOf("root"), data.components.keys)
        assertEquals(3, data.revision)
        assertTrue(data.embedded["q1"] is A2uiEmbeddedQuestion.Present)
        assertEquals(A2uiEmbeddedQuestion.Withdrawn, data.embedded["q2"])
        assertFalse(data.embedded.containsKey("nope"))
    }

    @Test
    fun enterDelaysAreDepthFirstAndSkipHiddenContent() {
        val data = parseA2uiSurface(
            surface(
                """{"components":[{"id":"root","component":"Column","children":["a","b"]},{"id":"a","component":"Button","child":"lbl"},
                    {"id":"lbl","component":"Text"},{"id":"b","component":"Text"}]}""",
            ),
        )
        val d = a2uiEnterDelays(data.components)
        assertEquals(mapOf("root" to 0, "a" to 350, "b" to 700), d) // "lbl" is Button content: no slot
        val many = (1..60).joinToString(",") { "\"c$it\"" }
        val big = parseA2uiSurface(
            surface(
                """{"components":[{"id":"root","component":"Column","children":[$many]}""" +
                    (1..60).joinToString("") { """,{"id":"c$it","component":"Text"}""" } + "]}",
            ),
        )
        assertEquals(39 * 350, a2uiEnterDelays(big.components)["c60"]) // past 40 everything appears with the 40th
    }
}
