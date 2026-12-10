import SwiftUI

/// App theme (F21): dark only, accent #e25b5b as the tint, system semantic colours for everything else.
enum DysonTheme {
    static let accent = Color(red: 226 / 255, green: 91 / 255, blue: 91 / 255)
    /// The accent at 78% over black: a solid fill for large surfaces such as the user bubble (Part 2).
    static let accentSolid = Color(red: 226 * 0.78 / 255, green: 91 * 0.78 / 255, blue: 91 * 0.78 / 255)
    /// Decorative logo mark before the S1 title (F33, 24-28 pt).
    static let logoSize: CGFloat = 26
}

extension View {
    /// Tags a LAYOUT region with its S-id (UI-test anchor). Children stay individually accessible.
    func region(_ id: String) -> some View {
        accessibilityElement(children: .contain).accessibilityIdentifier(id)
    }
}
