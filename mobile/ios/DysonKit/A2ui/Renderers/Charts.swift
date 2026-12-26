import Accessibility
import SwiftUI

/// Charts group (7): Chart, BarChart, LineChart, AreaChart, PieChart, Sparkline, Gauge. Desktop: A2uiChartNode.razor (SVG);
/// Android: A2uiCharts.kt. One SwiftUI `Canvas` draws the view-box numbers of `ChartGeometry` (exact parity with the shared
/// a2ui-chart-cases.json geometry, so no Swift Charts). Mobile limits: a tap (not a hover) shows the value of the touched
/// category / slice / bar; height 120..480 pt; axis labels and notes are the engine's English text; crowded x labels are skipped
/// by the geometry (never rotated); PieChart reads at most 24 slices, donut via `innerRadius`. VoiceOver: the plot is one element
/// labelled with the geometry's accessible name, its data table is the chart descriptor (Chart Details rotor).
let chartRenderers: [String: A2uiRenderer] = [
    "Chart": a2uiChartRenderer,
    "BarChart": a2uiChartRenderer,
    "LineChart": a2uiChartRenderer,
    "AreaChart": a2uiChartRenderer,
    "PieChart": a2uiChartRenderer,
    "Sparkline": a2uiChartRenderer,
    "Gauge": a2uiChartRenderer,
]

private let a2uiChartRenderer: A2uiRenderer = { AnyView(A2uiChartView(node: $0)) }

/// Title, subtitle, the plot (or "No data"), the tapped value, caption, legend, then the truncation / ignored-values notes.
private struct A2uiChartView: View {
    let node: A2uiNode
    @State private var picked: String?
    @State private var plotSize: CGSize = .zero

    var body: some View {
        let g = ChartGeometry.from(node: node)
        VStack(alignment: .leading, spacing: 4) {
            if let title = g.title {
                Text(verbatim: title).font(.subheadline.weight(.semibold)).accessibilityAddTraits(.isHeader)
            }
            if let subtitle = g.subtitle { Text(verbatim: subtitle).font(.caption).foregroundStyle(.secondary) }
            if g.isEmpty {
                // The engine's "No data" is localised; any other message is the geometry's text.
                Text(verbatim: g.message.flatMap { $0 == ChartGeometry.noData ? nil : $0 } ?? L("a2ui_no_data"))
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
                    .accessibilityIdentifier("a2ui:\(node.name).empty")
            } else {
                plot(g)
                if let picked {
                    Text(verbatim: picked)
                        .font(.footnote.weight(.medium))
                        .foregroundStyle(DysonTheme.accent)
                        .accessibilityIdentifier("a2ui:\(node.name).value")
                }
                if let caption = g.caption { Text(verbatim: caption).font(.caption).foregroundStyle(.secondary) }
                if g.showLegend && !g.legend.isEmpty { legend(g.legend) }
            }
            if let note = g.truncationNote { Text(verbatim: note).font(.caption2).foregroundStyle(.secondary) }
            if let note = g.ignoredNote { Text(verbatim: note).font(.caption2).foregroundStyle(.secondary) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .onChange(of: g) { picked = nil }
    }

    private func plot(_ g: ChartGeometry) -> some View {
        let tone = A2uiTone.color(node.literal("tone"))
        let canvas = Canvas { ctx, size in
            switch g.kind {
            case .gauge: A2uiChartPainter.gauge(ctx, g, size, tone)
            case .pie, .donut: A2uiChartPainter.pie(ctx, g, size)
            default: A2uiChartPainter.cartesian(ctx, g, size)
            }
        }
        return sized(canvas, g)
            .contentShape(Rectangle())
            .onGeometryChange(for: CGSize.self) { $0.size } action: { plotSize = $0 }
            .onTapGesture { at in picked = A2uiChartHit.value(g, at: at, size: plotSize) }
            .accessibilityElement()
            .accessibilityLabel(Text(verbatim: g.accessibleName() + (g.centerText.map { ": " + $0 } ?? "")))
            .accessibilityChartDescriptor(A2uiChartDescriptor(g: g))
            .accessibilityIdentifier("a2ui:\(node.name).plot")
    }

    /// Android sizes: sparkline 120x24, gauge 200:120 up to 280 wide, pie square up to `height`, cartesian full width x `height`
    /// (x and y scale independently, as Android; labels keep their point size).
    @ViewBuilder
    private func sized(_ canvas: some View, _ g: ChartGeometry) -> some View {
        switch g.kind {
        case .sparkline: canvas.frame(width: CGFloat(g.viewW), height: CGFloat(g.viewH))
        case .gauge: canvas.aspectRatio(CGFloat(g.viewW / g.viewH), contentMode: .fit).frame(maxWidth: 280)
        case .pie, .donut: canvas.aspectRatio(1, contentMode: .fit).frame(maxWidth: CGFloat(g.height))
        default: canvas.frame(maxWidth: .infinity).frame(height: CGFloat(g.height))
        }
    }

    private func legend(_ items: [ChartLegendItem]) -> some View {
        A2uiWrapLayout(gap: 8) {
            ForEach(Array(items.enumerated()), id: \.offset) { _, item in
                HStack(spacing: 4) {
                    Circle()
                        .fill(A2uiChartPainter.color(item.series, tone: item.tone))
                        .frame(width: 10, height: 10)
                        .accessibilityHidden(true)
                    Text(verbatim: item.label).font(.caption2)
                }
            }
        }
        .accessibilityIdentifier("a2ui:\(node.name).legend")
    }
}

/// Canvas drawing of the geometry (view-box units scaled to the canvas). System semantic colours, so dark mode follows.
private enum A2uiChartPainter {
    /// `ChartGeometry.paletteSize` series colours (Android: primary, success, warning, error, tertiary, ...).
    static let palette: [Color] = [DysonTheme.accent, .green, .orange, .blue, .purple, .teal, .pink, .indigo]
    static let ink = Color(uiColor: .secondaryLabel)
    static let gridColor = Color(uiColor: .separator)
    static let track = Color(uiColor: .tertiarySystemFill)
    // ponytail: axis labels are a fixed 10 pt (the view box does not grow with Dynamic Type); the tapped value, the legend and
    // the chart descriptor carry the same text at the user's size. Upgrade: scale label room in the geometry.
    static let labelFont = Font.system(size: 10)

    /// Series colour; `tone` 1..2 lightens it (pie slices past 8 repeat the palette lighter).
    static func color(_ series: Int, tone: Int = 0) -> Color {
        let n = palette.count
        let base = palette[((series % n) + n) % n]
        return tone <= 0 ? base : base.mix(with: .white, by: min(0.3 * Double(tone), 0.6))
    }

    static func cartesian(_ ctx: GraphicsContext, _ g: ChartGeometry, _ size: CGSize) {
        let sx = Double(size.width) / g.viewW
        let sy = Double(size.height) / g.viewH
        func pt(_ x: Double, _ y: Double) -> CGPoint { CGPoint(x: x * sx, y: y * sy) }
        for l in g.grid {
            var p = Path()
            p.move(to: pt(l.x1, l.y1))
            p.addLine(to: pt(l.x2, l.y2))
            ctx.stroke(p, with: .color(gridColor), lineWidth: 1)
        }
        for r in g.rects {
            ctx.fill(Path(CGRect(x: r.x * sx, y: r.y * sy, width: r.w * sx, height: r.h * sy)), with: .color(color(r.series)))
        }
        let width: CGFloat = g.kind == .sparkline ? 1.5 : 2
        for p in g.paths {
            let c = color(p.series)
            for run in p.runs where run.x.count >= 2 {
                let n = min(run.x.count, run.y.count)
                var line = Path()
                line.addLines((0..<n).map { pt(run.x[$0], run.y[$0]) })
                if p.filled {
                    var area = line
                    for i in (0..<min(n, run.base.count)).reversed() { area.addLine(to: pt(run.x[i], run.base[i])) }
                    area.closeSubpath()
                    ctx.fill(area, with: .color(c.opacity(0.25)))
                }
                ctx.stroke(line, with: .color(c), style: StrokeStyle(lineWidth: width, lineCap: .round, lineJoin: .round))
            }
        }
        for d in g.dots {
            let c = pt(d.x, d.y)
            ctx.fill(Path(ellipseIn: CGRect(x: c.x - 3, y: c.y - 3, width: 6, height: 6)), with: .color(color(d.series)))
        }
        for t in g.labels { label(ctx, t, sx, sy, labelFont, ink) }
    }

    /// Slices clockwise from 12 o'clock; a donut is a stroked ring between `pieInner` and `pieRadius`.
    static func pie(_ ctx: GraphicsContext, _ g: ChartGeometry, _ size: CGSize) {
        let s = Double(size.width) / g.viewW
        let centre = CGPoint(x: size.width / 2, y: size.height / 2)
        let r = g.pieRadius * s
        let inner = g.pieInner * s
        for a in g.arcs {
            // y points down: clockwise false sweeps clockwise on screen.
            let start = Angle.degrees(a.start - 90)
            let end = Angle.degrees(a.start - 90 + min(a.degrees, 359.99))
            let shading = GraphicsContext.Shading.color(color(a.series, tone: a.tone))
            var p = Path()
            if inner > 0 {
                p.addArc(center: centre, radius: (r + inner) / 2, startAngle: start, endAngle: end, clockwise: false)
                ctx.stroke(p, with: shading, lineWidth: r - inner)
            } else {
                p.move(to: centre)
                p.addArc(center: centre, radius: r, startAngle: start, endAngle: end, clockwise: false)
                p.closeSubpath()
                ctx.fill(p, with: shading)
            }
        }
    }

    /// Half ring (centre 100,100, radius 80 in the 200x120 box), filled `gaugeFraction` in the `tone` colour, value in the middle.
    static func gauge(_ ctx: GraphicsContext, _ g: ChartGeometry, _ size: CGSize, _ tone: Color) {
        let s = Double(size.width) / g.viewW
        let centre = CGPoint(x: 100 * s, y: 100 * s)
        let style = StrokeStyle(lineWidth: 14 * s, lineCap: .round)
        var ring = Path()
        ring.addArc(center: centre, radius: 80 * s, startAngle: .degrees(180), endAngle: .degrees(360), clockwise: false)
        ctx.stroke(ring, with: .color(track), style: style)
        if g.gaugeFraction > 0 {
            var fill = Path()
            fill.addArc(center: centre, radius: 80 * s, startAngle: .degrees(180), endAngle: .degrees(180 + 180 * g.gaugeFraction), clockwise: false)
            ctx.stroke(fill, with: .color(tone), style: style)
        }
        if let text = g.centerText {
            label(ctx, ChartText(text: text, x: 100, y: 92, anchor: "middle"), s, s, .system(size: 20, weight: .semibold), Color(uiColor: .label))
        }
        for t in g.labels { label(ctx, t, s, s, labelFont, ink) }
    }

    /// SVG text rule: `x` is the start / middle / end of the text (`anchor`), `y` its baseline.
    static func label(_ ctx: GraphicsContext, _ t: ChartText, _ sx: Double, _ sy: Double, _ font: Font, _ color: Color) {
        let text = ctx.resolve(Text(verbatim: t.text).font(font).foregroundStyle(color))
        let size = text.measure(in: CGSize(width: 10_000, height: 1_000))
        let baseline = text.firstBaseline(in: size)
        let shift = t.anchor == "middle" ? size.width / 2 : t.anchor == "end" ? size.width : 0
        ctx.draw(text, in: CGRect(x: CGFloat(t.x * sx) - shift, y: CGFloat(t.y * sy) - baseline, width: size.width, height: size.height))
    }
}

/// A tap on the plot -> the text of the touched category (bar/line/area), slice (pie/donut) or nil (gauge, sparkline, outside).
/// Port of Android `hit` in A2uiCharts.kt. Pure.
nonisolated enum A2uiChartHit {
    static func value(_ g: ChartGeometry, at p: CGPoint, size: CGSize) -> String? {
        guard !g.isEmpty, size.width > 0, size.height > 0 else { return nil }
        let vx = Double(p.x / size.width) * g.viewW
        let vy = Double(p.y / size.height) * g.viewH
        switch g.kind {
        case .gauge, .sparkline:
            return nil
        case .pie, .donut:
            let dx = vx - g.viewW / 2
            let dy = vy - g.viewH / 2
            guard (dx * dx + dy * dy).squareRoot() <= g.pieRadius else { return nil }
            var deg = atan2(dx, -dy) * 180 / .pi
            if deg < 0 { deg += 360 }
            return g.arcs.first { deg >= $0.start && deg < $0.start + $0.degrees }?.title
        case .bar, .line, .area:
            let n = g.tableRows.count
            guard n > 0 else { return nil }
            let along = g.horizontal ? (vy - g.plotTop) / (g.plotH / Double(n)) : (vx - g.plotLeft) / (g.plotW / Double(n))
            guard along.isFinite, along >= 0, along < Double(n) else { return nil }
            let row = g.tableRows[Int(along)]
            let head = row.first ?? ""
            if g.tableHeader.count <= 2 { return head + ": " + (row.count > 1 ? row[1] : "") }
            let parts = row.indices.dropFirst().filter { !row[$0].isEmpty && $0 < g.tableHeader.count }.map { g.tableHeader[$0] + " " + row[$0] }
            return head + ": " + parts.joined(separator: ", ")
        }
    }
}

/// VoiceOver Chart Details / data table: the categories (first table column) and one series per further column, each point
/// labelled with its formatted value. ponytail: no numeric y axis (the geometry keeps only formatted values), so Audio Graphs
/// read labels, not pitch. Upgrade: carry raw values in `ChartGeometry`.
nonisolated struct A2uiChartDescriptor: AXChartDescriptorRepresentable {
    let g: ChartGeometry

    func makeChartDescriptor() -> AXChartDescriptor {
        let categories = g.tableRows.map { $0.first ?? "" }
        let xAxis = AXCategoricalDataAxisDescriptor(title: g.tableHeader.first ?? "", categoryOrder: categories)
        let continuous = g.kind == .line || g.kind == .area || g.kind == .sparkline
        let series = g.tableHeader.indices.dropFirst().map { col in
            AXDataSeriesDescriptor(name: g.tableHeader[col], isContinuous: continuous, dataPoints: g.tableRows.compactMap { row in
                col < row.count && !row[col].isEmpty ? AXDataPoint(x: row.first ?? "", y: nil, label: row[col]) : nil
            })
        }
        return AXChartDescriptor(title: g.accessibleName(), summary: g.centerText ?? g.truncationNote, xAxis: xAxis, yAxis: nil,
                                 additionalAxes: [], series: series)
    }
}
