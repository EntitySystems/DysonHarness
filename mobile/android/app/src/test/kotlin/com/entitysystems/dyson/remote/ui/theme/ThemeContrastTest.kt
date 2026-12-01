package com.entitysystems.dyson.remote.ui.theme

import androidx.compose.ui.graphics.Color
import kotlin.math.pow
import org.junit.Assert.assertTrue
import org.junit.Test

/** WCAG 2.x contrast (>= 4.5:1) for every text/background pair the theme defines. */
class ThemeContrastTest {
    private fun channel(c: Float): Double {
        val v = c.toDouble()
        return if (v <= 0.03928) v / 12.92 else ((v + 0.055) / 1.055).pow(2.4)
    }

    private fun luminance(c: Color) = 0.2126 * channel(c.red) + 0.7152 * channel(c.green) + 0.0722 * channel(c.blue)

    private fun contrast(a: Color, b: Color): Double {
        val (hi, lo) = luminance(a).let { la -> luminance(b).let { lb -> maxOf(la, lb) to minOf(la, lb) } }
        return (hi + 0.05) / (lo + 0.05)
    }

    private fun assertContrast(name: String, fg: Color, bg: Color) {
        val ratio = contrast(fg, bg)
        assertTrue("$name contrast %.2f:1 is below 4.5:1".format(ratio), ratio >= 4.5)
    }

    private val scheme = DysonColorScheme
    private val extra = DysonColors()

    @Test
    fun onSurfaceOnSurface() = assertContrast("onSurface/surface", scheme.onSurface, scheme.surface)

    @Test
    fun onSurfaceVariantOnSurface() = assertContrast("onSurfaceVariant/surface", scheme.onSurfaceVariant, scheme.surface)

    @Test
    fun onPrimaryOnPrimaryContainer() = assertContrast("onPrimary/primaryContainer", scheme.onPrimary, scheme.primaryContainer)

    @Test
    fun accentTextOnSurface() = assertContrast("accentText/surface", extra.accentText, scheme.surface)

    @Test
    fun errorOnSurface() = assertContrast("error/surface", scheme.error, scheme.surface)

    @Test
    fun onSurfaceOnContainers() {
        listOf(
            "surfaceContainerLow" to scheme.surfaceContainerLow,
            "surfaceContainer" to scheme.surfaceContainer,
            "surfaceContainerHigh" to scheme.surfaceContainerHigh,
        ).forEach { (name, bg) -> assertContrast("onSurface/$name", scheme.onSurface, bg) }
    }
}
