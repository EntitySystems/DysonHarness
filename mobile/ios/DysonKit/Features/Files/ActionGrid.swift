import SwiftUI

/// S6.d10 (C28): the message action buttons of a Meta turn. A `phone` action whose func also passes `FuncRouter` is a bordered
/// button (disabled while its sheet loads, or without a files model); anything else is a `PcOnlyButton`.
struct ActionGrid: View {
    let actions: [ActionDto]
    let files: FilesModel?
    @Environment(\.openURL) private var openURL

    var body: some View {
        EqualGrid {
            ForEach(Array(actions.enumerated()), id: \.offset) { _, a in
                if let route = FuncRouter.live(a), let files {
                    Button {
                        if case .openUrl(let u) = route { openURL(u) } else { files.open(route) }
                    } label: {
                        Text(verbatim: a.label)
                            .multilineTextAlignment(.center)
                            .lineLimit(2)
                            .truncationMode(.tail)
                            .frame(maxWidth: .infinity, maxHeight: .infinity)
                            .frame(minHeight: 32)
                    }
                    .buttonStyle(.bordered)
                    .disabled(files.isLoading(route))
                    .accessibilityIdentifier("S6.d10.action")
                } else {
                    PcOnlyButton(label: a.label, fill: true).accessibilityIdentifier("S6.d10.pc")
                }
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 4)
        .region("S6.d10")
    }
}

/// Equal cells: 1 to 3 columns of at least `minCell` pt, `gap` between; every cell has the same width and the tallest child's
/// height at that width.
struct EqualGrid: Layout {
    var minCell: CGFloat = 140
    var gap: CGFloat = 8

    private func cells(_ width: CGFloat?, _ subviews: Subviews) -> (cols: Int, w: CGFloat, h: CGFloat, width: CGFloat) {
        let total = width.flatMap { $0.isFinite ? $0 : nil } ?? (minCell * 3 + gap * 2)
        let cols = max(1, min(3, Int(total / minCell)))
        let w = max(0, (total - gap * CGFloat(cols - 1)) / CGFloat(cols))
        let h = subviews.map { $0.sizeThatFits(ProposedViewSize(width: w, height: nil)).height }.max() ?? 0
        return (cols, w, h, total)
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let c = cells(proposal.width, subviews)
        let rows = (subviews.count + c.cols - 1) / c.cols
        return CGSize(width: c.width, height: CGFloat(rows) * c.h + CGFloat(max(0, rows - 1)) * gap)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let c = cells(bounds.width, subviews)
        for (i, s) in subviews.enumerated() {
            let at = CGPoint(x: bounds.minX + CGFloat(i % c.cols) * (c.w + gap), y: bounds.minY + CGFloat(i / c.cols) * (c.h + gap))
            s.place(at: at, proposal: ProposedViewSize(width: c.w, height: c.h))
        }
    }
}

/// Something only the PC can run: looks disabled (grey, `desktopcomputer`) but stays focusable; VoiceOver reads
/// "{label}. Runs on PC only", and a tap explains it with a small `pc_only_hint` popover.
struct PcOnlyButton: View {
    let label: String
    var fill = false
    @State private var hint = false

    var body: some View {
        Button { hint = true } label: {
            HStack(spacing: 6) {
                Image(systemName: "desktopcomputer").accessibilityHidden(true)
                Text(verbatim: label).multilineTextAlignment(.center).lineLimit(2).truncationMode(.tail)
                    .fixedSize(horizontal: !fill, vertical: false) // a toolbar pill keeps its one-line width
            }
            .frame(maxWidth: fill ? .infinity : nil, maxHeight: fill ? .infinity : nil)
            .frame(minHeight: 32)
        }
        .buttonStyle(.bordered)
        .tint(.gray)
        .foregroundStyle(.secondary)
        .accessibilityLabel(label + ". " + L("pc_only"))
        .accessibilityHint(L("pc_only_hint"))
        .popover(isPresented: $hint) {
            Text(L("pc_only_hint"))
                .font(.callout)
                .padding(12)
                .presentationCompactAdaptation(.popover)
                .accessibilityIdentifier("pc_only_hint")
        }
    }
}
