package com.entitysystems.dyson.remote.a2ui

import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.testing.Fixtures
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

/** Test helpers shared by the group tests (slices A2..A5). */
object A2uiTestSupport {
    /** `a2ui-component-examples.json`: catalog name -> `{components:[...], dataModel:{...}}` (root component "root"). */
    val examples: Map<String, JsonObject> by lazy {
        DysonJson.parseToJsonElement(Fixtures.text("a2ui-component-examples.json")).jsonObject.mapValues { it.value.jsonObject }
    }

    /** Component names of `a2ui-catalog.json`. */
    val catalogComponents: Set<String> by lazy {
        DysonJson.parseToJsonElement(Fixtures.text("a2ui-catalog.json")).jsonObject["components"]!!.jsonArray
            .map { it.jsonPrimitive.content }.toSet()
    }

    /** The C34 surface JSON of the example for [component] (`{surfaceId, revision, components, dataModel}`). */
    fun exampleSurface(component: String): JsonObject {
        val ex = checkNotNull(examples[component]) { "no example for $component" }
        return JsonObject(ex + mapOf("surfaceId" to kotlinx.serialization.json.JsonPrimitive("test"), "revision" to kotlinx.serialization.json.JsonPrimitive(1)))
    }
}

/**
 * Renders the a2ui-component-examples.json example of [component] through the real registry (or [renderers]). Inside
 * `compose.setContent { DysonTheme { RenderExample("Badge") } }`, find it with `onNodeWithTag("a2ui:Badge")`.
 */
@Composable
fun RenderExample(
    component: String,
    ctx: A2uiContext = A2uiContext.Preview,
    modifier: Modifier = Modifier,
    renderers: Map<String, A2uiRenderer> = A2uiRegistry.renderers,
) = A2uiSurface(A2uiTestSupport.exampleSurface(component), "turn-test", ctx, modifier, renderers)
