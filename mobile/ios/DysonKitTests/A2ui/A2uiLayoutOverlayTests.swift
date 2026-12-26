import CoreGraphics
import Testing
@testable import DysonKit

/// Pure math of the Layout group (`A2uiLayoutMath`): mobile limits from PARITY.md.
struct A2uiLayoutOverlayTests {
    @Test func gapAndPaddingUseTheFourPointScale() {
        #expect(A2uiSpacing.points(0) == 0)
        #expect(A2uiSpacing.points(3) == 12)
        #expect(A2uiSpacing.points(12) == 48)
        #expect(A2uiSpacing.points(13, default: 8) == 8)
        #expect(A2uiSpacing.points(1.5, default: 8) == 8)
        #expect(A2uiSpacing.points(nil, default: 8) == 8)
    }

    @Test func spacerIsSizeTimesFourClamped() {
        #expect(A2uiLayoutMath.spacer(2) == 8)
        #expect(A2uiLayoutMath.spacer(nil) == 16)
        #expect(A2uiLayoutMath.spacer(0) == 4)
        #expect(A2uiLayoutMath.spacer(99) == 48)
    }

    @Test func carouselShowsAtMostTwo() {
        #expect(A2uiLayoutMath.carouselVisible(nil) == 1)
        #expect(A2uiLayoutMath.carouselVisible(1) == 1)
        #expect(A2uiLayoutMath.carouselVisible(2) == 2)
        #expect(A2uiLayoutMath.carouselVisible(6) == 2)
        #expect(A2uiLayoutMath.carouselVisible(0) == 1)
    }

    @Test func gridColumnsFollowTheWidth() {
        // 4 columns become 2 at 360 pt (minChildWidth default 160).
        #expect(A2uiLayoutMath.gridColumns(explicit: 4, width: 360, minChildWidth: nil) == 2)
        // minChildWidth below 120 counts as 120: 360 / 120 = 3.
        #expect(A2uiLayoutMath.gridColumns(explicit: 4, width: 360, minChildWidth: 40) == 3)
        #expect(A2uiLayoutMath.gridColumns(explicit: 2, width: 1000, minChildWidth: nil) == 2)
        // Auto-fit (Flow / no columns) and never under one column.
        #expect(A2uiLayoutMath.gridColumns(explicit: nil, width: 700, minChildWidth: 200) == 3)
        #expect(A2uiLayoutMath.gridColumns(explicit: 3, width: 50, minChildWidth: nil) == 1)
        #expect(A2uiLayoutMath.gridColumns(explicit: 0, width: 1000, minChildWidth: nil) == 1)
        #expect(A2uiLayoutMath.gridColumns(explicit: nil, width: .infinity, minChildWidth: nil) == 1)
    }

    @Test func gridSlotsWrapSpansAndClampThem() {
        let slots = A2uiLayoutMath.gridSlots(spans: [1, 2, 1, 5], columns: 2)
        #expect(slots == [
            A2uiGridSlot(row: 0, column: 0, span: 1),
            A2uiGridSlot(row: 1, column: 0, span: 2),
            A2uiGridSlot(row: 2, column: 0, span: 1),
            A2uiGridSlot(row: 3, column: 0, span: 2),
        ])
        #expect(A2uiLayoutMath.gridSlots(spans: [1, 1, 1], columns: 2).map(\.row) == [0, 0, 1])
    }

    @Test func rowWidthsShrinkFairlyAndSplitWeights() {
        // Fits: ideal widths kept.
        #expect(A2uiLayoutMath.rowWidths(ideal: [50, 60], weights: [nil, nil], available: 300, gap: 10) == [50, 60])
        // Too wide: the small one keeps its width, the big one takes the rest.
        #expect(A2uiLayoutMath.rowWidths(ideal: [50, 500], weights: [nil, nil], available: 300, gap: 10) == [50, 240])
        // Weights share what the fixed children leave.
        #expect(A2uiLayoutMath.rowWidths(ideal: [40, 10, 10], weights: [nil, 1, 3], available: 140, gap: 0) == [40, 25, 75])
        // Floor: nobody shrinks under min(ideal, 64); the row then overflows (the view scrolls).
        let tight = A2uiLayoutMath.rowWidths(ideal: [200, 200, 200], weights: [nil, nil, nil], available: 120, gap: 0)
        #expect(tight == [64, 64, 64])
        // No width (horizontal List / first pass): ideal widths.
        #expect(A2uiLayoutMath.rowWidths(ideal: [500, 10], weights: [1, nil], available: nil, gap: 4) == [500, 10])
    }

    @Test func rowOffsetsFollowJustify() {
        let w: [CGFloat] = [10, 10]
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 0, width: 100, justify: nil) == [0, 10])
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 0, width: 100, justify: "end") == [80, 90])
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 0, width: 100, justify: "center") == [40, 50])
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 0, width: 100, justify: "spaceBetween") == [0, 90])
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 0, width: 100, justify: "spaceAround") == [20, 70])
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 0, width: 110, justify: "spaceEvenly") == [30, 70])
        #expect(A2uiLayoutMath.rowOffsets(widths: w, gap: 5, width: 100, justify: nil) == [0, 15])
        #expect(A2uiLayoutMath.rowOffsets(widths: [], gap: 8, width: 100, justify: nil).isEmpty)
    }

    @Test func wrapLinesBreakBeforeOverflow() {
        #expect(A2uiLayoutMath.wrapLines(widths: [40, 40, 40], gap: 10, width: 100) == [[0, 1], [2]])
        #expect(A2uiLayoutMath.wrapLines(widths: [150, 20], gap: 0, width: 100) == [[0], [1]])
        #expect(A2uiLayoutMath.wrapLines(widths: [], gap: 0, width: 100).isEmpty)
    }

    @Test func indexIsFlooredAndClamped() {
        #expect(A2uiLayoutMath.index(nil, last: 3) == 0)
        #expect(A2uiLayoutMath.index(2.7, last: 3) == 2)
        #expect(A2uiLayoutMath.index(9, last: 3) == 3)
        #expect(A2uiLayoutMath.index(-1, last: 3) == 0)
        #expect(A2uiLayoutMath.index(.nan, last: 3) == 0)
        #expect(A2uiLayoutMath.index(5, last: -1) == 0)
    }

    @Test func accordionSingleOrMultiple() {
        #expect(A2uiLayoutMath.accordion([0], row: 1, expanded: true, multiple: false) == [1])
        #expect(A2uiLayoutMath.accordion([0], row: 1, expanded: true, multiple: true) == [0, 1])
        #expect(A2uiLayoutMath.accordion([0, 1], row: 0, expanded: false, multiple: true) == [1])
    }
}
