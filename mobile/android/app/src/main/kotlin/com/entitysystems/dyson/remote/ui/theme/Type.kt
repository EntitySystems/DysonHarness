package com.entitysystems.dyson.remote.ui.theme

import androidx.compose.material3.Typography
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.sp

private val base = Typography()

// System sans (Roboto); desktop 11-17 px mapped to sp so text scales with the user's font size.
val DysonTypography = base.copy(
    bodyLarge = base.bodyLarge.copy(fontSize = 16.sp, lineHeight = 24.sp),
    bodyMedium = base.bodyMedium.copy(fontSize = 14.sp, lineHeight = 20.sp),
    bodySmall = base.bodySmall.copy(fontSize = 12.sp, lineHeight = 16.sp),
    labelSmall = base.labelSmall.copy(fontSize = 11.sp, lineHeight = 16.sp),
)

/** Code, fingerprints and pairing-code digits. */
val DysonMono = TextStyle(fontFamily = FontFamily.Monospace)
