package com.entitysystems.dyson.remote.a2ui

import com.entitysystems.dyson.remote.protocol.DysonJson
import com.entitysystems.dyson.remote.testing.Fixtures
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class A2uiRegistryTest {
    private val catalog = A2uiTestSupport.catalogComponents

    @Test
    fun rendererNamesAreCatalogNames() {
        assertTrue("renderers for unknown components: ${A2uiRegistry.supported - catalog}", catalog.containsAll(A2uiRegistry.supported))
    }

    @Test
    fun everyCatalogComponentHasAnExampleAndAnId() {
        val examples = A2uiTestSupport.examples
        assertEquals("catalog and examples must list the same components", catalog, examples.keys)
        for ((name, ex) in examples) {
            val root = ex["components"]!!.jsonArray.map { it.jsonObject }.firstOrNull { it["id"]!!.jsonPrimitive.content == "root" }
            assertTrue("$name example has no root component", root != null)
        }
    }

    @Test
    fun catalogIconsMatchTheIconSet() {
        val icons = DysonJson.parseToJsonElement(Fixtures.text("a2ui-catalog.json")).jsonObject["icons"]!!.jsonArray.map { it.jsonPrimitive.content }.toSet()
        assertEquals(icons, A2uiIcons.names)
    }

    @Test
    fun everyCatalogComponentHasARenderer() {
        // F48: the phone renders the full catalog; a new desktop component fails here until Android gets a renderer.
        assertEquals("catalog components without an Android renderer", emptySet<String>(), catalog - A2uiRegistry.supported)
    }
}
