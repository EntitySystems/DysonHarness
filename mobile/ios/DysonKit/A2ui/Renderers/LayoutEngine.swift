import SwiftUI

/// Pure layout math of the Layout group (unit-tested in `A2uiLayoutOverlayTests`). Mobile limits (PARITY.md): gap/padding 0..12 map
/// to a 4 pt scale (`A2uiSpacing`), a Grid has min(columns, width / max(minChildWidth, 120)) columns, GridItem/FlowItem rowSpan is ignored, a Carousel
/// shows at most 2 items, a Spacer is size x 4 pt.
nonisolated enum A2uiLayoutMath {
    /// Spacer `size` 1...12 (default 4) x 4 pt.
    static func spacer(_ size: Int?) -> CGFloat { CGFloat(min(max(size ?? 4, 1), 12) * 4) }

    /// Carousel `visibleItems` capped at 2 on a phone.
    static func carouselVisible(_ value: Int?) -> Int { min(max(value ?? 1, 1), 2) }

    /// Smallest Grid/Flow cell: `minChildWidth` (default 160, desktop clamp 40...600), never under 120 pt on a phone.
    static func minCell(_ minChildWidth: Int?) -> CGFloat { CGFloat(max(min(max(minChildWidth ?? 160, 40), 600), 120)) }

    /// Effective columns = min(columns, width / minCell); auto (Flow, Grid without `columns`) = what fits. Always 1...12.
    static func gridColumns(explicit: Int?, width: CGFloat, minChildWidth: Int?) -> Int {
        let fit = width.isFinite ? Int(min(max((width / minCell(minChildWidth)).rounded(.down), 1), 12)) : 1
        guard let explicit else { return fit }
        return min(min(max(explicit, 1), 12), fit)
    }

    /// Row-major packing: an item whose span does not fit the rest of the row starts the next row. Spans clamp to 1...columns.
    static func gridSlots(spans: [Int], columns: Int) -> [A2uiGridSlot] {
        let cols = max(1, columns)
        var row = 0, col = 0
        var slots: [A2uiGridSlot] = []
        for raw in spans {
            let span = min(max(raw, 1), cols)
            if col + span > cols { row += 1; col = 0 }
            slots.append(A2uiGridSlot(row: row, column: col, span: span))
            col += span
        }
        return slots
    }

    /// Row child widths. No width (inside a scroll, ideal measure): ideal widths. Otherwise unweighted children share the width
    /// fairly (smallest first, none above its ideal width) and weighted ones split the rest by weight; nobody goes under
    /// min(ideal, floor), so a row that cannot fit even then is wider than `available` (the caller scrolls it).
    static func rowWidths(ideal: [CGFloat], weights: [CGFloat?], available: CGFloat?, gap: CGFloat, floor: CGFloat = 64) -> [CGFloat] {
        guard let available, available.isFinite, ideal.count == weights.count else { return ideal }
        var widths = ideal
        var left = max(0, available - gap * CGFloat(max(0, ideal.count - 1)))
        let fixed = ideal.indices.filter { weights[$0] == nil }.sorted { ideal[$0] < ideal[$1] }
        for (k, i) in fixed.enumerated() {
            let share = left / CGFloat(fixed.count - k)
            widths[i] = max(min(ideal[i], share), min(ideal[i], floor))
            left = max(0, left - widths[i])
        }
        let flex = ideal.indices.filter { weights[$0] != nil }
        let total = flex.reduce(CGFloat(0)) { $0 + (weights[$1] ?? 0) }
        for i in flex {
            widths[i] = max(total > 0 ? left * (weights[i] ?? 0) / total : 0, min(ideal[i], floor))
        }
        return widths
    }

    /// X offsets of row children for `justify` (CSS flex: the gap stays, free space is distributed on top of it).
    static func rowOffsets(widths: [CGFloat], gap: CGFloat, width: CGFloat, justify: String?) -> [CGFloat] {
        let n = widths.count
        guard n > 0 else { return [] }
        let free = max(0, width - widths.reduce(0, +) - gap * CGFloat(n - 1))
        var x: CGFloat = 0, space = gap
        switch justify {
        case "center": x = free / 2
        case "end": x = free
        case "spaceBetween": if n > 1 { space = gap + free / CGFloat(n - 1) }
        case "spaceAround": x = free / CGFloat(2 * n); space = gap + free / CGFloat(n)
        case "spaceEvenly": x = free / CGFloat(n + 1); space = gap + free / CGFloat(n + 1)
        default: break
        }
        var offsets: [CGFloat] = []
        for w in widths {
            offsets.append(x)
            x += w + space
        }
        return offsets
    }

    /// Line breaking for a wrapping Box row: indices per line; an item wider than the line gets a line of its own.
    static func wrapLines(widths: [CGFloat], gap: CGFloat, width: CGFloat) -> [[Int]] {
        var lines: [[Int]] = [], current: [Int] = []
        var used: CGFloat = 0
        for (i, w) in widths.enumerated() {
            if !current.isEmpty && used + gap + w > width {
                lines.append(current)
                current = []
                used = 0
            }
            used += (current.isEmpty ? 0 : gap) + w
            current.append(i)
        }
        if !current.isEmpty { lines.append(current) }
        return lines
    }

    /// A literal/bound index prop (Tabs `selectedIndex`, Carousel `activeIndex`) floored and clamped to 0...last.
    static func index(_ value: Double?, last: Int) -> Int {
        guard let value, value.isFinite else { return 0 }
        return Int(min(max(value.rounded(.down), 0), Double(max(0, last))))
    }

    /// Accordion: closing removes the row; opening adds it (`multiple`) or makes it the only open row.
    static func accordion(_ open: Set<Int>, row: Int, expanded: Bool, multiple: Bool) -> Set<Int> {
        if !expanded { return open.subtracting([row]) }
        return multiple ? open.union([row]) : [row]
    }
}

nonisolated struct A2uiGridSlot: Hashable, Sendable {
    let row: Int
    let column: Int
    let span: Int
}

/// A Row child's validated weight (from `A2uiNode.weightOf`), nil = sized by content.
nonisolated struct A2uiWeightKey: LayoutValueKey {
    static let defaultValue: CGFloat? = nil
}

/// A Grid/Flow child's column span (GridItem/FlowItem `span`, else 1).
nonisolated struct A2uiSpanKey: LayoutValueKey {
    static let defaultValue: Int = 1
}

/// Row / Box row / horizontal List. Fills `available` (or the proposed width) and positions children by `justify`; `align` is
/// start (top, default), center, end or stretch (every child gets the row height). Wider than `available`: the layout reports its
/// real width and the caller's horizontal ScrollView scrolls it.
struct A2uiRowLayout: Layout {
    var gap: CGFloat = 0
    var justify: String?
    var align: String?
    /// The visible width when the layout sits in a ScrollView (which proposes no width); nil = the proposal decides.
    var available: CGFloat?

    private func measure(_ width: CGFloat?, _ subviews: Subviews) -> (widths: [CGFloat], heights: [CGFloat], width: CGFloat) {
        let avail = available ?? width.flatMap { $0.isFinite ? $0 : nil }
        let ideal = subviews.map { $0.sizeThatFits(.unspecified).width }
        let widths = A2uiLayoutMath.rowWidths(ideal: ideal, weights: subviews.map { $0[A2uiWeightKey.self] }, available: avail, gap: gap)
        let heights = zip(subviews, widths).map { s, w in s.sizeThatFits(ProposedViewSize(width: w, height: nil)).height }
        let used = widths.reduce(0, +) + gap * CGFloat(max(0, subviews.count - 1))
        return (widths, heights, max(avail ?? 0, used))
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        let m = measure(proposal.width, subviews)
        return CGSize(width: m.width, height: m.heights.max() ?? 0)
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let m = measure(bounds.width, subviews)
        let xs = A2uiLayoutMath.rowOffsets(widths: m.widths, gap: gap, width: bounds.width, justify: justify)
        for (i, s) in subviews.enumerated() {
            let h = align == "stretch" ? bounds.height : m.heights[i]
            let y: CGFloat = switch align {
            case "center": (bounds.height - h) / 2
            case "end": bounds.height - h
            default: 0
            }
            s.place(at: CGPoint(x: bounds.minX + xs[i], y: bounds.minY + y), proposal: ProposedViewSize(width: m.widths[i], height: h))
        }
    }
}

/// A wrapping Box row: children at their natural width (capped at the line), `gap` between items and lines.
struct A2uiWrapLayout: Layout {
    var gap: CGFloat = 0

    private func plan(_ width: CGFloat?, _ subviews: Subviews) -> (frames: [CGRect], size: CGSize) {
        let limit = width.flatMap { $0.isFinite ? $0 : nil }
        let sizes = subviews.map { $0.sizeThatFits(ProposedViewSize(width: limit, height: nil)) }
        let lines = A2uiLayoutMath.wrapLines(widths: sizes.map(\.width), gap: gap, width: limit ?? .infinity)
        var frames = Array(repeating: CGRect.zero, count: sizes.count)
        var y: CGFloat = 0, widest: CGFloat = 0
        for line in lines {
            var x: CGFloat = 0
            for i in line {
                let w = min(sizes[i].width, limit ?? .infinity)
                frames[i] = CGRect(x: x, y: y, width: w, height: sizes[i].height)
                x += w + gap
            }
            widest = max(widest, x - gap)
            y += (line.map { sizes[$0].height }.max() ?? 0) + gap
        }
        return (frames, CGSize(width: limit ?? widest, height: max(0, y - gap)))
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        plan(proposal.width, subviews).size
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let frames = plan(bounds.width, subviews).frames
        for (i, s) in subviews.enumerated() {
            let f = frames[i]
            s.place(at: CGPoint(x: bounds.minX + f.minX, y: bounds.minY + f.minY), proposal: ProposedViewSize(f.size))
        }
    }
}

/// Grid / Flow: `A2uiLayoutMath.gridColumns` equal columns, each child `A2uiSpanKey` columns wide, rows as tall as their tallest
/// child (desktop CSS grid stretches items to the row height). rowSpan is ignored on a phone.
struct A2uiGridLayout: Layout {
    /// Grid `columns` literal; nil = auto-fit (Flow, or a Grid without `columns`).
    var columns: Int?
    var minChildWidth: Int?
    var gap: CGFloat = 8

    private func plan(_ width: CGFloat?, _ subviews: Subviews) -> (frames: [CGRect], size: CGSize) {
        let guess = CGFloat(min(max(columns ?? 1, 1), 12))
        let total = width.flatMap { $0.isFinite ? $0 : nil } ?? (guess * A2uiLayoutMath.minCell(minChildWidth) + gap * (guess - 1))
        let cols = A2uiLayoutMath.gridColumns(explicit: columns, width: total, minChildWidth: minChildWidth)
        let colWidth = max(0, (total - gap * CGFloat(cols - 1)) / CGFloat(cols))
        let slots = A2uiLayoutMath.gridSlots(spans: subviews.map { $0[A2uiSpanKey.self] }, columns: cols)
        let widths = slots.map { colWidth * CGFloat($0.span) + gap * CGFloat($0.span - 1) }
        let heights = zip(subviews, widths).map { s, w in s.sizeThatFits(ProposedViewSize(width: w, height: nil)).height }
        var rowHeights = Array(repeating: CGFloat(0), count: (slots.last?.row ?? -1) + 1)
        for (i, slot) in slots.enumerated() { rowHeights[slot.row] = max(rowHeights[slot.row], heights[i]) }
        var rowY: [CGFloat] = []
        var y: CGFloat = 0
        for h in rowHeights {
            rowY.append(y)
            y += h + gap
        }
        let frames = slots.enumerated().map { i, slot in
            CGRect(x: CGFloat(slot.column) * (colWidth + gap), y: rowY[slot.row], width: widths[i], height: rowHeights[slot.row])
        }
        return (frames, CGSize(width: total, height: max(0, y - gap)))
    }

    func sizeThatFits(proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) -> CGSize {
        plan(proposal.width, subviews).size
    }

    func placeSubviews(in bounds: CGRect, proposal: ProposedViewSize, subviews: Subviews, cache: inout ()) {
        let frames = plan(bounds.width, subviews).frames
        for (i, s) in subviews.enumerated() {
            let f = frames[i]
            s.place(at: CGPoint(x: bounds.minX + f.minX, y: bounds.minY + f.minY), proposal: ProposedViewSize(f.size))
        }
    }
}
