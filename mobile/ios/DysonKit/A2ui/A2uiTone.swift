import SwiftUI

/// Tone name -> colour (Android `toneColor`). Renderers take colours only from here (or system semantic colours).
enum A2uiTone {
    static func color(_ name: String?, fallback: Color = DysonTheme.accent) -> Color {
        switch name {
        case "positive", "success": .green
        case "negative", "danger", "error": .red
        case "warning": .orange
        case "info", "accent": DysonTheme.accent
        case "discovery", "secondary": .purple
        case "neutral": .secondary
        default: fallback
        }
    }
}

/// The A2UI spacing scale: `gap` / `padding` / `size` 0..12 -> 4 pt steps (Android 4 dp); anything else gives `default`.
nonisolated enum A2uiSpacing {
    static func points(_ v: Double?, default fallback: CGFloat = 0) -> CGFloat {
        guard let v, v >= 0, v <= 12, v == v.rounded() else { return fallback }
        return CGFloat(v) * 4
    }
}
