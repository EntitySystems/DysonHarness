import Foundation
import SwiftUI
import Testing
@testable import DysonKit

/// Chart renderer checks beyond the examples smoke test: the tap -> value hit test (Android `hit`) and the VoiceOver descriptor.
@MainActor
struct A2uiChartsRenderTests {
    private func rows(_ items: [(String, Int)], label: String, value: String) -> JSONValue {
        .array(items.map { .object([label: .string($0.0), value: .int(Int64($0.1))]) })
    }

    @Test func tapOnABarCategoryShowsItsValue() {
        let g = ChartGeometry.build(A2uiChart.normalize(rows([("a", 1), ("b", 2)], label: "x", value: "y")), ChartOptions(kind: .bar))
        let size = CGSize(width: g.viewW, height: g.viewH)
        // Two categories across the plot: the first quarter is "a", the last quarter "b".
        let a = A2uiChartHit.value(g, at: CGPoint(x: g.plotLeft + g.plotW * 0.25, y: 100), size: size)
        let b = A2uiChartHit.value(g, at: CGPoint(x: g.plotLeft + g.plotW * 0.75, y: 100), size: size)
        #expect(a == "a: " + g.tableRows[0][1])
        #expect(b == "b: " + g.tableRows[1][1])
        #expect(A2uiChartHit.value(g, at: CGPoint(x: 2, y: 100), size: size) == nil)
        // Scaled canvas: the same relative point hits the same category.
        let half = CGSize(width: size.width / 2, height: size.height / 2)
        #expect(A2uiChartHit.value(g, at: CGPoint(x: (g.plotLeft + g.plotW * 0.75) / 2, y: 50), size: half) == b)
    }

    @Test func tapOnASliceShowsItsTitle() {
        let g = ChartGeometry.build(A2uiChart.normalize(rows([("a", 1), ("b", 3)], label: "label", value: "value"), pie: true), ChartOptions(kind: .pie))
        let size = CGSize(width: g.viewW, height: g.viewH)
        // "a" is the first quarter clockwise from 12 o'clock (top right), "b" the rest.
        #expect(A2uiChartHit.value(g, at: CGPoint(x: 150, y: 60), size: size) == g.arcs[0].title)
        #expect(A2uiChartHit.value(g, at: CGPoint(x: 50, y: 150), size: size) == g.arcs[1].title)
        #expect(A2uiChartHit.value(g, at: CGPoint(x: 1, y: 1), size: size) == nil)
    }

    @Test func gaugeAndEmptyChartsHaveNoTapValue() {
        let gauge = ChartGeometry.buildGauge(40, minValue: 0, maxValue: 100, format: nil, unit: nil, caption: nil)
        #expect(A2uiChartHit.value(gauge, at: CGPoint(x: 100, y: 60), size: CGSize(width: 200, height: 120)) == nil)
        let empty = ChartGeometry.build(A2uiChart.normalize(.array([])), ChartOptions(kind: .line))
        #expect(empty.isEmpty)
        #expect(A2uiChartHit.value(empty, at: CGPoint(x: 100, y: 60), size: CGSize(width: 480, height: 240)) == nil)
    }

    @Test func descriptorCarriesTheDataTable() {
        let g = ChartGeometry.build(A2uiChart.normalize(rows([("a", 1), ("b", 2)], label: "x", value: "y")), ChartOptions(kind: .line))
        let d = A2uiChartDescriptor(g: g).makeChartDescriptor()
        #expect(d.title == g.accessibleName())
        #expect(d.series.count == g.tableHeader.count - 1)
        #expect(d.series.first?.dataPoints.count == 2)
    }

    @Test func emptyChartRendersTheNoDataMessage() {
        let dto: JSONValue = .object(["surfaceId": .string("s"), "components": .array([
            .object(["id": .string("root"), "component": .string("PieChart"), "data": .array([]), "title": .string("Empty")]),
        ])])
        let renderer = ImageRenderer(content: A2uiSurface(dto: dto, turnId: "t", ctx: .preview).frame(width: 390))
        renderer.proposedSize = ProposedViewSize(width: 390, height: nil)
        #expect(renderer.uiImage != nil)
    }

    /// Bug review: a span that overflows (-1e308...1e308) must not give NaN ticks.
    @Test func overflowingRangeGivesAFiniteAxis() {
        let axis = ChartGeometry.niceTicks(-1e308, 1e308)
        let finite = axis.ticks.allSatisfy { $0.isFinite }
        #expect(finite)
        #expect(axis.step.isFinite)
    }
}
