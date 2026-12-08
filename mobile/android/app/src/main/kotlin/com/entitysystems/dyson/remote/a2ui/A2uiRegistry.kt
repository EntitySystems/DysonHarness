package com.entitysystems.dyson.remote.a2ui

import androidx.compose.runtime.Composable

/**
 * Draws one catalog component. Receives the [A2uiNode] (props, bindings, children, writes, context); the host already wraps it in
 * the shared node wrapper (`a2ui:<Component>` test tag, accessibility, entrance fade), so a renderer only draws its own content.
 * A renderer must not throw on a missing or mistyped prop: draw nothing or the default instead.
 */
typealias A2uiRenderer = @Composable (A2uiNode) -> Unit

/**
 * Component name -> renderer. Each group map lives in its own file (`A2uiLayout.kt`, ...), so slices stay disjoint. A catalog name
 * without an entry renders the "Shown on desktop" card. Guard: `A2uiRegistryTest` checks the keys against `a2ui-catalog.json`.
 */
object A2uiRegistry {
    val renderers: Map<String, A2uiRenderer> by lazy {
        layoutRenderers + textRenderers + overlayRenderers + inputRenderers + dataRenderers + tableRenderers +
            chartRenderers + mediaRenderers + dysonRenderers
    }

    /** The component names this build renders. */
    val supported: Set<String> get() = renderers.keys
}
