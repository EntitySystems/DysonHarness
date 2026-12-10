import SwiftUI
import UIKit

/// F54 (LAYOUT S6.a.edge): on the Meta root, a drag that starts in the leading band (32 pt wide, 200 pt tall, vertically centred)
/// and moves toward the trailing edge past 24 pt opens the S11 drawer, like S6.a.menu. The Meta root is the stack root (no Back),
/// so there is no interactive pop to compete with; other screens never get this gesture and keep the system back swipe.
/// The pan recognizes alongside everything else and never cancels touches, so taps and vertical scrolls that start in the band
/// still reach the chat, and drags elsewhere (A2UI carousels, tables) are ignored.
struct EdgeDrawerGesture: UIGestureRecognizerRepresentable {
    static let bandWidth: CGFloat = 32
    static let bandHeight: CGFloat = 200
    static let threshold: CGFloat = 24

    /// The size of the view the gesture is attached to (its local coordinate space).
    let size: CGSize
    let rtl: Bool
    /// Off on every screen but the Meta root (`.gesture(_:)` for a representable has no `isEnabled`).
    let enabled: Bool
    let onOpen: () -> Void

    /// True when a drag starting at `start` (local coordinates of a view of `size`) is in the edge band.
    nonisolated static func inBand(_ start: CGPoint, size: CGSize, rtl: Bool) -> Bool {
        let fromEdge = rtl ? size.width - start.x : start.x
        let top = (size.height - bandHeight) / 2
        return fromEdge >= 0 && fromEdge <= bandWidth && start.y >= top && start.y <= top + bandHeight
    }

    final class Coordinator: NSObject, UIGestureRecognizerDelegate {
        /// The current drag started in the band and has not opened the drawer yet.
        var armed = false

        func gestureRecognizer(_ g: UIGestureRecognizer, shouldRecognizeSimultaneouslyWith other: UIGestureRecognizer) -> Bool { true }
    }

    func makeCoordinator(converter: CoordinateSpaceConverter) -> Coordinator { Coordinator() }

    func makeUIGestureRecognizer(context: Context) -> UIPanGestureRecognizer {
        let g = UIPanGestureRecognizer()
        g.cancelsTouchesInView = false
        g.delaysTouchesBegan = false
        g.delaysTouchesEnded = false
        g.delegate = context.coordinator
        g.isEnabled = enabled
        return g
    }

    func updateUIGestureRecognizer(_ g: UIPanGestureRecognizer, context: Context) { g.isEnabled = enabled }

    func handleUIGestureRecognizerAction(_ g: UIPanGestureRecognizer, context: Context) {
        let t = context.converter.localTranslation ?? .zero
        switch g.state {
        case .began:
            let now = context.converter.localLocation
            context.coordinator.armed = Self.inBand(CGPoint(x: now.x - t.x, y: now.y - t.y), size: size, rtl: rtl)
        case .changed:
            let dx = rtl ? -t.x : t.x
            guard context.coordinator.armed, dx > Self.threshold, dx > abs(t.y) else { return }
            context.coordinator.armed = false
            onOpen()
        default:
            context.coordinator.armed = false
        }
    }
}
