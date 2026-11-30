package com.entitysystems.dyson.remote.ui.theme

import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Surface
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.Immutable
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.dp

/** Extra colors Material 3 has no slot for. */
@Immutable
data class DysonColors(
    val success: Color = DysonSuccess,
    val warning: Color = DysonWarning,
    val accentText: Color = DysonAccentText,
)

val LocalDysonColors = staticCompositionLocalOf { DysonColors() }

val DysonColorScheme = darkColorScheme(
    primary = DysonAccent,
    onPrimary = Color.White,
    primaryContainer = DysonAccentSolid,
    onPrimaryContainer = Color.White,
    background = DysonBg0,
    onBackground = DysonText,
    surface = DysonBg0,
    onSurface = DysonText,
    onSurfaceVariant = DysonTextMuted,
    surfaceContainerLowest = DysonBg0,
    surfaceContainerLow = DysonBg1,
    surfaceContainer = DysonBg2,
    surfaceContainerHigh = DysonBg3,
    surfaceContainerHighest = DysonBg3,
    outline = DysonTextDim,
    error = DysonDanger,
)

// Desktop --radius-sm..xl.
val DysonShapes = Shapes(
    extraSmall = RoundedCornerShape(4.dp),
    small = RoundedCornerShape(7.dp),
    medium = RoundedCornerShape(10.dp),
    large = RoundedCornerShape(14.dp),
    extraLarge = RoundedCornerShape(18.dp),
)

/** Dark only, no dynamic color: the brand matches the desktop. */
@Composable
fun DysonTheme(content: @Composable () -> Unit) {
    MaterialTheme(colorScheme = DysonColorScheme, typography = DysonTypography, shapes = DysonShapes) {
        CompositionLocalProvider(LocalDysonColors provides DysonColors()) {
            Surface(modifier = Modifier.fillMaxSize(), color = MaterialTheme.colorScheme.background, content = content)
        }
    }
}
