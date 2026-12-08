package com.entitysystems.dyson.remote.ui.theme

import androidx.compose.material3.Typography
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp

private val base = Typography()

// System sans (Roboto); desktop 11-17 px mapped to sp so text scales with the user's font size.
val DysonTypography = base.copy(
    bodyLarge = base.bodyLarge.copy(fontSize = 16.sp, lineHeight = 24.sp),
    bodyMedium = base.bodyMedium.copy(fontSize = 14.sp, lineHeight = 20.sp),
    bodySmall = base.bodySmall.copy(fontSize = 12.sp, lineHeight = 16.sp),
    // Prose-friendly headline/title steps (display styles stay for hero moments, which this app has none of).
    headlineLarge = base.headlineLarge.copy(fontSize = 28.sp, lineHeight = 36.sp),
    headlineMedium = base.headlineMedium.copy(fontSize = 24.sp, lineHeight = 32.sp),
    headlineSmall = base.headlineSmall.copy(fontSize = 20.sp, lineHeight = 28.sp),
    labelSmall = base.labelSmall.copy(fontSize = 11.sp, lineHeight = 16.sp),
)

/** Body text of rendered Markdown: 16/24 sp, the same as bodyLarge. */
val DysonMarkdownBody = TextStyle(fontSize = 16.sp, lineHeight = 24.sp)

/**
 * Markdown heading ladder (plan 446 item 6). The renderer's M3 defaults map h1 to displayLarge (57 sp), which is far too
 * big inside a chat bubble. Capped at 20 sp and non-increasing h1 -> h6; h4-h6 are body size, told apart by weight.
 * Tested on the JVM in TypographyTest (the renderer itself needs Java 21).
 */
val DysonMarkdownHeadings: List<TextStyle> = listOf(
    TextStyle(fontSize = 20.sp, lineHeight = 28.sp, fontWeight = FontWeight.SemiBold), // h1
    TextStyle(fontSize = 18.sp, lineHeight = 26.sp, fontWeight = FontWeight.SemiBold), // h2
    TextStyle(fontSize = 16.sp, lineHeight = 24.sp, fontWeight = FontWeight.SemiBold), // h3
    TextStyle(fontSize = 16.sp, lineHeight = 24.sp, fontWeight = FontWeight.SemiBold), // h4
    TextStyle(fontSize = 16.sp, lineHeight = 24.sp, fontWeight = FontWeight.SemiBold), // h5
    TextStyle(fontSize = 16.sp, lineHeight = 24.sp, fontWeight = FontWeight.SemiBold), // h6
)

/** Code, fingerprints and pairing-code digits. */
val DysonMono = TextStyle(fontFamily = FontFamily.Monospace)
