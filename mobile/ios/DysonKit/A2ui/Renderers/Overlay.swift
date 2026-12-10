import SwiftUI

/// Overlay group (6): Popover, PopoverTrigger, PopoverContent, Modal, FlashcardFlip, PulseIndicator (Tooltip is in the Text group).
/// Desktop: A2uiOverlay.razor; Android: A2uiOverlay.kt. Mobile: a Popover is a real popover anchored on its trigger (also on iPhone:
/// `presentationCompactAdaptation(.popover)`), a Modal is a bottom sheet (`maxWidth` ignored), a tap on the trigger always toggles
/// (even when the trigger is itself a Button), PulseIndicator is static under Reduce Motion, FlashcardFlip flips on tap.
let overlayRenderers: [String: A2uiRenderer] = [
    "Popover": { AnyView(A2uiPopover(node: $0)) },
    "PopoverTrigger": { n in AnyView(VStack(alignment: .leading, spacing: 0) { A2uiKids(node: n, refs: n.overlayBody(), fill: false) }) },
    "PopoverContent": { n in AnyView(VStack(alignment: .leading, spacing: 8) { A2uiKids(node: n, refs: n.overlayBody()) }) },
    "Modal": { AnyView(A2uiModal(node: $0)) },
    "FlashcardFlip": { AnyView(A2uiFlashcard(node: $0)) },
    "PulseIndicator": { AnyView(A2uiPulse(node: $0)) },
]

extension A2uiNode {
    /// PopoverTrigger / PopoverContent body: `child`, else `children` (desktop `PartChildren`).
    func overlayBody() -> [A2uiChildRef] {
        child().map { [$0] } ?? children()
    }

    /// The first child (static or template) whose component is `name` (a Popover's trigger / content part).
    func overlayPart(named name: String) -> A2uiChildRef? {
        children().first { componentOf($0.id)?["component"]?.string == name }
    }
}

/// `open` of Popover and Modal: seeded from the prop (State init); a bound `open` is adopted whenever the model value changes;
/// every toggle is written back to the binding (no-op for a literal).
private struct A2uiOpenState: ViewModifier {
    let node: A2uiNode
    @Binding var open: Bool

    func body(content: Content) -> some View {
        content.onChange(of: node.bool("open")) { _, declared in open = declared }
    }
}

extension A2uiNode {
    fileprivate func setOpen(_ open: Bool) { _ = write("open", .bool(open)) }
}

/// The trigger with a transparent tap layer on top, so a tap toggles the overlay even when the trigger is a Button (whose own action
/// must not fire). VoiceOver: one button element with the trigger's text.
private struct A2uiOverlayTrigger: View {
    let content: AnyView
    let expanded: Bool
    let toggle: () -> Void

    var body: some View {
        content
            .overlay { Color.clear.contentShape(Rectangle()).onTapGesture(perform: toggle) }
            .accessibilityElement(children: .combine)
            .accessibilityAddTraits(expanded ? [.isButton, .isSelected] : .isButton)
            .accessibilityAction(.default, toggle)
    }
}

/// Tap on the PopoverTrigger opens the PopoverContent in a popover anchored on the trigger; tap outside closes it.
struct A2uiPopover: View {
    let node: A2uiNode
    @State private var open: Bool

    init(node: A2uiNode) {
        self.node = node
        _open = State(initialValue: node.bool("open"))
    }

    var body: some View {
        let content = node.overlayPart(named: "PopoverContent")
        A2uiOverlayTrigger(content: node.render(node.overlayPart(named: "PopoverTrigger")), expanded: open) {
            open.toggle()
            node.setOpen(open)
        }
        .modifier(A2uiOpenState(node: node, open: $open))
        .popover(isPresented: Binding(get: { open && content != nil }, set: { shown in
            if !shown && open {
                open = false
                node.setOpen(false)
            }
        })) {
            ScrollView {
                node.render(content).frame(maxWidth: .infinity, alignment: .leading).padding(12)
            }
            .frame(idealWidth: 300, maxHeight: 420)
            .fixedSize(horizontal: false, vertical: true)
            .presentationCompactAdaptation(.popover)
        }
    }
}

/// Tap on `trigger` opens a bottom sheet (medium / large detents) with `title`, a close button and `content`. `maxWidth` is ignored.
struct A2uiModal: View {
    let node: A2uiNode
    @State private var open: Bool

    init(node: A2uiNode) {
        self.node = node
        _open = State(initialValue: node.bool("open"))
    }

    var body: some View {
        A2uiOverlayTrigger(content: node.render(node.child("trigger")), expanded: open) {
            open.toggle()
            node.setOpen(open)
        }
        .modifier(A2uiOpenState(node: node, open: $open))
        .sheet(isPresented: Binding(get: { open }, set: { shown in
            if !shown && open {
                open = false
                node.setOpen(false)
            }
        })) {
            sheetBody.presentationDetents([.medium, .large]).presentationDragIndicator(.visible)
        }
    }

    private var sheetBody: some View {
        let title = node.string("title")
        return VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline) {
                if !title.isEmpty {
                    Text(verbatim: title).font(.headline).accessibilityAddTraits(.isHeader)
                }
                Spacer(minLength: 8)
                Button(L("common_close")) {
                    open = false
                    node.setOpen(false)
                }
            }
            .padding(16)
            ScrollView {
                node.render(node.child("content"))
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.horizontal, 16)
                    .padding(.bottom, 24)
            }
        }
        .accessibilityIdentifier("a2ui:Modal.sheet")
    }
}

/// A card showing `front`; a tap flips it (Y rotation, instant under Reduce Motion) to `back`. Both faces share one ZStack (the
/// card keeps the taller face's height); the back face is pre-rotated so its text is not mirrored. Side label Front/Back, `hint`.
struct A2uiFlashcard: View {
    let node: A2uiNode
    @State private var flipped = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)
        Button {
            if reduceMotion { flipped.toggle() } else { withAnimation(.easeInOut(duration: 0.3)) { flipped.toggle() } }
        } label: {
            ZStack {
                face("a2ui_front", "front").opacity(flipped ? 0 : 1).accessibilityHidden(flipped)
                face("a2ui_back", "back")
                    .rotation3DEffect(.degrees(180), axis: (x: 0, y: 1, z: 0))
                    .opacity(flipped ? 1 : 0)
                    .accessibilityHidden(!flipped)
            }
            .foregroundStyle(Color.primary)
            .padding(16)
            .frame(maxWidth: .infinity, minHeight: 120)
            .background(Color(uiColor: .secondarySystemBackground), in: shape)
            .overlay(shape.strokeBorder(Color(uiColor: .separator)))
            .rotation3DEffect(.degrees(flipped ? 180 : 0), axis: (x: 0, y: 1, z: 0), perspective: 0.4)
            .contentShape(shape)
        }
        .buttonStyle(.plain)
    }

    private func face(_ sideKey: String, _ prop: String) -> some View {
        let hint = node.string("hint")
        return VStack(spacing: 8) {
            Text(L(sideKey)).font(.caption.weight(.semibold)).foregroundStyle(DysonTheme.accent)
            Text(verbatim: node.string(prop)).font(.headline).multilineTextAlignment(.center)
            if !hint.isEmpty {
                Text(verbatim: hint).font(.footnote).foregroundStyle(.secondary).multilineTextAlignment(.center)
            }
        }
        .frame(maxWidth: .infinity)
        .accessibilityElement(children: .combine)
    }
}

/// A tone dot (10 pt) that pulses (opacity) unless Reduce Motion is on, then `label`.
struct A2uiPulse: View {
    let node: A2uiNode
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let label = node.string("label")
        HStack(spacing: 8) {
            Image(systemName: "circle.fill")
                .font(.system(size: 10))
                .foregroundStyle(A2uiTone.color(node.literal("tone")))
                .symbolEffect(.pulse, options: .repeating, isActive: !reduceMotion)
                .accessibilityHidden(true)
            if !label.isEmpty {
                Text(verbatim: label).font(.subheadline)
            }
        }
    }
}
