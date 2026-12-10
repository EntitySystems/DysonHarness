import Foundation

/*
 * Swift port of the engine's DysonA2uiChartGeometry (scales, ticks, geometry summary) and DysonA2uiMapPlot (Android
 * `ChartGeometry.kt`). Data extraction and caps live in `A2uiChartData.swift`, the cartesian layout in
 * `ChartGeometryLayout.swift`. Pure value code (nonisolated, never throws, never crashes on malformed props); checked against
 * mobile/contract-fixtures/v1/a2ui-chart-cases.json (same file as C# and Android). The renderer draws these numbers with
 * Swift Charts / Canvas instead of SVG.
 */

/// The chart family a component name (and `chartType` for `Chart`) maps to; the raw value is the name the shared fixture uses.
nonisolated enum ChartKind: String, Sendable {
    case bar = "Bar"
    case line = "Line"
    case area = "Area"
    case pie = "Pie"
    case donut = "Donut"
    case sparkline = "Sparkline"
    case gauge = "Gauge"
}

/// A nice-number axis: rounded `min`/`max`, the tick `step` and every tick value from `min` to `max`.
nonisolated struct ChartAxis: Equatable, Sendable {
    let min: Double
    let max: Double
    let step: Double
    let ticks: [Double]
}

/// A grid line in view-box units.
nonisolated struct ChartLine: Equatable, Sendable {
    let x1: Double
    let y1: Double
    let x2: Double
    let y2: Double
}

/// A text label in view-box units; `anchor` is "start", "middle" or "end".
nonisolated struct ChartText: Equatable, Sendable {
    let text: String
    let x: Double
    let y: Double
    let anchor: String
}

/// One unbroken stretch of a line; `base` is the lower edge for filled charts (area, sparkline), 0 for unfilled lines.
nonisolated struct ChartRun: Equatable, Sendable {
    let x: [Double]
    let y: [Double]
    let base: [Double]
}

/// One series' line/area: `series` is the palette index (0..7), `filled` is true for area and sparkline.
nonisolated struct ChartPath: Equatable, Sendable {
    let series: Int
    let runs: [ChartRun]
    let filled: Bool
}

/// A point marker (line dots, and isolated one-point runs) with its tooltip/accessibility `title`.
nonisolated struct ChartDot: Equatable, Sendable {
    let series: Int
    let x: Double
    let y: Double
    let title: String
}

/// A bar rectangle in view-box units with its `title`.
nonisolated struct ChartRect: Equatable, Sendable {
    let series: Int
    let x: Double
    let y: Double
    let w: Double
    let h: Double
    let title: String
}

/// A pie/donut slice: `start` is degrees clockwise from 12 o'clock; `tone` 0..2 repeats the palette lighter past 8 slices.
nonisolated struct ChartArc: Equatable, Sendable {
    let series: Int
    let tone: Int
    let start: Double
    let degrees: Double
    let title: String
}

/// One legend entry (palette index, tone, label).
nonisolated struct ChartLegendItem: Equatable, Sendable {
    let series: Int
    let tone: Int
    let label: String
}

/// A marker fitted into the map box (view-box units).
nonisolated struct MapPoint: Equatable, Sendable {
    let x: Double
    let y: Double
}

/// Map without tiles: markers fitted equirectangular into a 240x140 box (port of `DysonA2uiMapPlot`).
nonisolated struct MapPlot: Equatable, Sendable {
    let points: [MapPoint]

    static let width = 240.0
    static let height = 140.0
    private static let pad = 14.0

    /// The polyline in input order, as the engine's `x,y x,y` text.
    var routePoints: String {
        points.map { ChartGeometry.f($0.x) + "," + ChartGeometry.f($0.y) }.joined(separator: " ")
    }

    /// Fits `markers` (latitude, longitude) into the box; non-finite markers give an empty plot.
    static func build(_ markers: [(lat: Double, lng: Double)]) -> MapPlot {
        guard !markers.isEmpty, markers.allSatisfy({ $0.lat.isFinite && $0.lng.isFinite }) else { return MapPlot(points: []) }
        let lats = markers.map { $0.lat }
        let lngs = markers.map { $0.lng }
        let minLat = lats.min() ?? 0
        let maxLat = lats.max() ?? 0
        let minLng = lngs.min() ?? 0
        let maxLng = lngs.max() ?? 0
        // Degrees of longitude shrink with latitude; keep the aspect so the plot is not stretched.
        let scaleX = cos((minLat + maxLat) / 2 * Double.pi / 180)
        let spanX = max((maxLng - minLng) * scaleX, 1e-9)
        let spanY = max(maxLat - minLat, 1e-9)
        let scale = min((width - 2 * pad) / spanX, (height - 2 * pad) / spanY)
        let offX = (width - spanX * scale) / 2
        let offY = (height - spanY * scale) / 2
        return MapPlot(points: markers.map { m in
            let x = maxLng == minLng ? width / 2 : offX + (m.lng - minLng) * scaleX * scale
            let y = maxLat == minLat ? height / 2 : offY + (maxLat - m.lat) * scale
            return MapPoint(x: x, y: y)
        })
    }
}

/// Options the geometry builder reads from the component props.
nonisolated struct ChartOptions: Equatable, Sendable {
    var kind: ChartKind
    var stacked = false
    var horizontal = false
    var showDots = false
    var height = ChartGeometry.defaultHeight
    var format: String?
    var unit: String?
    /// nil = the kind's default (legend when more than one series; always for pie/donut; never for a sparkline).
    var showLegend: Bool?

    init(kind: ChartKind, stacked: Bool = false, horizontal: Bool = false, showDots: Bool = false, height: Int = ChartGeometry.defaultHeight,
         format: String? = nil, unit: String? = nil, showLegend: Bool? = nil) {
        self.kind = kind
        self.stacked = stacked
        self.horizontal = horizontal
        self.showDots = showDots
        self.height = height
        self.format = format
        self.unit = unit
        self.showLegend = showLegend
    }
}

/// Resolved chart geometry in view-box units (`viewW` x `viewH`); the renderer scales to the canvas. Mirrors the engine record
/// field for field (counts and texts are what the shared fixture compares); coordinates stay numbers.
nonisolated struct ChartGeometry: Equatable, Sendable {
    var kind: ChartKind = .bar
    var viewW = 480.0
    var viewH = Double(ChartGeometry.defaultHeight)
    var title: String?
    var subtitle: String?
    var isEmpty = false
    var height = ChartGeometry.defaultHeight
    /// Gauge caption (the `label` prop).
    var caption: String?
    var message: String?
    var truncated = false
    var truncationNote: String?
    var dropped = 0
    var ignoredNote: String?
    /// Sparkline only: text summary for the accessible name.
    var description: String?
    var showDots = false
    var showLegend = false
    var grid: [ChartLine] = []
    var labels: [ChartText] = []
    var paths: [ChartPath] = []
    var dots: [ChartDot] = []
    var rects: [ChartRect] = []
    var arcs: [ChartArc] = []
    var legend: [ChartLegendItem] = []
    var tableHeader: [String] = []
    var tableRows: [[String]] = []
    /// Gauge: filled fraction 0..1 and the centre text.
    var gaugeFraction = 0.0
    var centerText: String?
    /// Cartesian plot box and orientation (tap -> category).
    var plotLeft = 0.0
    var plotTop = 0.0
    var plotW = 0.0
    var plotH = 0.0
    var horizontal = false
    /// Pie/donut: outer radius, inner radius (0 = pie).
    var pieRadius = 0.0
    var pieInner = 0.0

    /// The aria-label text of the desktop: the title or a fixed kind name, plus the sparkline description.
    func accessibleName() -> String {
        let name = title ?? kindName
        guard let description else { return name }
        return "\(name): \(description)"
    }

    private var kindName: String {
        switch kind {
        case .pie, .donut: "Pie chart"
        case .gauge: "Gauge"
        case .sparkline: "Sparkline"
        case .line: "Line chart"
        case .area: "Area chart"
        case .bar: "Bar chart"
        }
    }

    static let paletteSize = 8
    static let defaultHeight = 240
    static let minHeight = 120
    static let maxHeight = 480
    static let noData = "No data"
    static let width = 480.0
    static let sparkW = 120.0
    static let sparkH = 24.0
    static let pieSize = 200.0
    static let maxLabelChars = 14

    static func clampHeight(_ height: Int) -> Int { Swift.min(Swift.max(height, minHeight), maxHeight) }

    /// Invariant coordinate text: up to 2 decimals, never "-0", never NaN (the engine's `F`).
    static func f(_ v: Double) -> String {
        guard v.isFinite else { return "0" }
        let r = (v * 100).rounded(.toNearestOrEven) / 100
        guard r.isFinite, r != 0 else { return "0" }
        var s = String(format: "%.2f", r)
        if s.contains(".") {
            while s.hasSuffix("0") { s.removeLast() }
            if s.hasSuffix(".") { s.removeLast() }
        }
        return s == "-0" ? "0" : s
    }

    /// Chart kind for a component name (and `chartType` for `Chart`); nil for non-chart names.
    static func kindOf(_ component: String?, _ chartType: String?) -> ChartKind? {
        switch component {
        case "Chart":
            switch chartType {
            case "line": return .line
            case "area": return .area
            case "pie": return .pie
            case "donut": return .donut
            default: return .bar
            }
        case "BarChart": return .bar
        case "LineChart": return .line
        case "AreaChart": return .area
        case "PieChart": return .pie
        case "Sparkline": return .sparkline
        case "Gauge": return .gauge
        default: return nil
        }
    }

    /// Component props + data model to geometry. `data` may be bound (`{"@path": ...}`). Unknown names give an empty geometry.
    static func fromComponent(_ c: [String: JSONValue], model: JSONValue, scope: String) -> ChartGeometry {
        func str(_ p: String) -> String? {
            let s = A2uiBinding.resolveString(c[p], model, scope)
            return s.allSatisfy { $0.isWhitespace } ? nil : s
        }
        func num(_ p: String) -> Double? { A2uiBinding.resolveNumber(c[p], model, scope) }
        func flag(_ p: String) -> Bool { A2uiBinding.resolveBool(c[p], model, scope) }

        guard var kind = kindOf(A2uiBinding.asString(c["component"]), A2uiBinding.resolveString(c["chartType"], model, scope)) else {
            return empty(.bar, defaultHeight, nil, false, 0)
        }
        let format = str("format")
        let unit = str("unit")
        let title = str("title")
        let subtitle = str("subtitle")
        if kind == .gauge {
            var g = buildGauge(num("value") ?? .nan, minValue: num("min") ?? 0, maxValue: num("max") ?? 100, format: format, unit: unit, caption: str("label"))
            g.title = title
            g.subtitle = subtitle
            return g
        }
        let pie = kind == .pie || kind == .donut
        let xKey = str("xKey")
        let series = A2uiChart.parseSeries(A2uiBinding.resolveValue(c["series"], model, scope))
        var raw = A2uiBinding.resolveValue(c["data"], model, scope)
        if pie { raw = pieRows(raw, xKey, series?.first?.key) }
        if kind == .pie, (num("innerRadius") ?? 0) > 0 { kind = .donut }
        let height = num("height").map { toInt($0.rounded(.toNearestOrEven)) } ?? defaultHeight
        let options = ChartOptions(
            kind: kind, stacked: flag("stacked"), horizontal: A2uiBinding.resolveString(c["layout"], model, scope) == "horizontal",
            showDots: flag("showDots"), height: height, format: format, unit: unit, showLegend: c["showLegend"] != nil ? flag("showLegend") : nil)
        var g = build(A2uiChart.normalize(raw, xKey: xKey, series: series, pie: pie), options)
        g.title = title
        g.subtitle = subtitle
        return g
    }

    /// Normalised data + options to geometry.
    static func build(_ data: ChartData, _ o: ChartOptions) -> ChartGeometry {
        let height = clampHeight(o.height)
        if data.isEmpty || o.kind == .gauge { return empty(o.kind, height, data, o.kind == .sparkline, data.dropped) }
        return o.kind == .pie || o.kind == .donut ? pieChart(data, o) : cartesian(data, o, height)
    }

    /// Nice-number axis (Heckbert): about 5 ticks, ends rounded outwards. Non-finite input gives 0..1.
    static func niceTicks(_ low: Double, _ high: Double, maxTicks: Int = 5) -> ChartAxis {
        var lo0 = low
        var hi0 = high
        if !lo0.isFinite || !hi0.isFinite { lo0 = 0; hi0 = 1 }
        if hi0 < lo0 { swap(&lo0, &hi0) }
        if !(hi0 - lo0).isFinite { lo0 = 0; hi0 = 1 } // e.g. -1e308...1e308: the span overflows, ticks would be NaN
        if hi0 == lo0 {
            if lo0 == 0 {
                hi0 = 1
            } else {
                let pad = Swift.abs(lo0) * 0.5
                lo0 -= pad
                hi0 += pad
            }
        }
        let range = niceNum(hi0 - lo0, round: false)
        let step = niceNum(range / Double(Swift.max(1, maxTicks - 1)), round: true)
        let lo = (lo0 / step).rounded(.down) * step
        let hi = (hi0 / step).rounded(.up) * step
        let count = Swift.min(Swift.max(toInt(((hi - lo) / step).rounded(.toNearestOrEven)), 1), 50)
        let ticks = (0...count).map { ((lo + Double($0) * step) * 1e10).rounded(.toNearestOrEven) / 1e10 }
        return ChartAxis(min: ticks.first ?? 0, max: ticks.last ?? 1, step: step, ticks: ticks)
    }

    /// Half-ring gauge (value between min and max). A non-finite value gives the "No data" geometry.
    static func buildGauge(_ value: Double, minValue: Double, maxValue: Double, format: String?, unit: String?, caption: String?) -> ChartGeometry {
        if !value.isFinite {
            var g = empty(.gauge, 120, nil, false, 1)
            g.viewW = 200
            g.viewH = 120
            g.height = 120
            return g
        }
        let lo = minValue.isFinite ? minValue : 0
        let hi = maxValue.isFinite && maxValue > lo ? maxValue : lo + 1
        let o = ChartOptions(kind: .gauge, format: format, unit: unit)
        var g = ChartGeometry()
        g.kind = .gauge
        g.viewW = 200
        g.viewH = 120
        g.height = 120
        g.gaugeFraction = Swift.min(Swift.max((value - lo) / (hi - lo), 0), 1)
        g.centerText = fmt(value, o)
        g.caption = caption
        g.labels = [ChartText(text: fmt(lo, o), x: 20, y: 116, anchor: "middle"), ChartText(text: fmt(hi, o), x: 180, y: 116, anchor: "middle")]
        g.tableHeader = ["Value", "Min", "Max"]
        g.tableRows = [[fmt(value, o), fmt(lo, o), fmt(hi, o)]]
        return g
    }

    // MARK: - shared helpers (also used by ChartGeometryLayout.swift)

    static func fmt(_ v: Double, _ o: ChartOptions) -> String { A2uiFormat.number(v, format: o.format, unit: o.unit) }

    /// Double to Int without trapping: non-finite gives 0, huge values clamp.
    static func toInt(_ d: Double) -> Int { d.isFinite ? Int(Swift.max(-1e15, Swift.min(1e15, d))) : 0 }

    static func tickLabel(_ v: Double, _ format: String?) -> String {
        switch format {
        case "currency": (v < 0 ? "-$" : "$") + A2uiFormat.compact(Swift.abs(v))
        case "percent": A2uiFormat.number(v, format: "percent")
        default: A2uiFormat.compact(v)
        }
    }

    /// Axis category label: at most 14 UTF-16 units, cut with an ellipsis (never inside a surrogate pair).
    static func short(_ s: String) -> String {
        let u = Array(s.utf16)
        if u.count <= maxLabelChars { return s }
        var cut = maxLabelChars - 1
        if UTF16.isLeadSurrogate(u[cut - 1]) { cut -= 1 }
        return String(decoding: u[0..<cut], as: UTF16.self) + "…"
    }

    static func empty(_ kind: ChartKind, _ height: Int, _ data: ChartData?, _ spark: Bool, _ dropped: Int) -> ChartGeometry {
        let pie = kind == .pie || kind == .donut
        var g = ChartGeometry()
        g.kind = kind
        g.height = height
        g.viewW = spark ? sparkW : width
        g.viewH = spark ? sparkH : Double(height)
        g.isEmpty = true
        g.message = noData
        g.truncated = data?.truncated ?? false
        g.truncationNote = data.flatMap { note($0, pie: pie) }
        g.dropped = dropped
        g.ignoredNote = ignored(dropped, pie: pie)
        return g
    }

    static func ignored(_ count: Int, pie: Bool) -> String? {
        count <= 0 ? nil : "\(count) \(count == 1 ? "value" : "values") ignored (not a finite number\(pie ? " above zero" : ""))"
    }

    /// What a cap cut: rows past the per-series/slice limit, and/or series past the series/total-point limit.
    static func note(_ data: ChartData, pie: Bool = false) -> String? {
        var parts: [String] = []
        if data.rowsCut {
            let n = data.categories.count
            parts.append(pie ? "only the first \(n) slices were read" : "showing first \(n) points")
        }
        if data.seriesCut {
            parts.append("series or points beyond the limits (\(A2uiChart.maxSeries) series, \(A2uiChart.maxPoints) points) were omitted")
        }
        return parts.isEmpty ? nil : parts.joined(separator: "; ")
    }

    // MARK: - private

    private static func niceNum(_ x: Double, round: Bool) -> Double {
        let exp = log10(x).rounded(.down)
        let fr = x / pow(10.0, exp)
        let nf: Double
        if round {
            nf = fr < 1.5 ? 1 : fr < 3 ? 2 : fr < 7 ? 5 : 10
        } else {
            nf = fr <= 1 ? 1 : fr <= 2 ? 2 : fr <= 5 ? 5 : 10
        }
        return nf * pow(10.0, exp)
    }

    /// Standard-shape pie data (`xKey` + a numeric field) becomes `{label, value}` rows; rows that already have `value` pass through.
    private static func pieRows(_ data: JSONValue?, _ xKey: String?, _ seriesKey: String?) -> JSONValue? {
        guard case .array(let all)? = data else { return data }
        let rows = all.compactMap { $0.object }
        guard let first = rows.first, first["value"] == nil else { return data }
        let labelKey = xKey ?? first.keys.sorted().first(where: { A2uiBinding.asString(first[$0]) != nil }) ?? "label"
        let valueKey = seriesKey ?? first.keys.sorted().first(where: { $0 != labelKey && A2uiChart.isNumberKind(first[$0]) && A2uiChart.number(first[$0]) != nil })
        guard let valueKey else { return data }
        return .array(rows.map { .object(["label": $0[labelKey] ?? .null, "value": $0[valueKey] ?? .null]) })
    }

    /// One decimal, half up on the exact binary value (the engine's `decimal.Round`/BigDecimal HALF_UP); "0" for zero.
    private static func pct1(_ v: Double) -> String {
        guard v.isFinite else { return "0" }
        var x = v
        // printf rounds exact ties (x.25, x.75) to even; the engine rounds them up.
        let quarter = v * 4
        if quarter == quarter.rounded(), Int64(exactly: quarter).map({ $0 % 2 != 0 }) == true {
            x = (v * 10).rounded(.up) / 10
        }
        var s = String(format: "%.1f", x)
        if s.hasSuffix(".0") { s.removeLast(2) }
        return s == "-0" || s == "0" ? "0" : s
    }

    private static func pieChart(_ data: ChartData, _ o: ChartOptions) -> ChartGeometry {
        let radius = pieSize / 2 - 8
        let inner = radius * 0.58
        let values = data.series.first?.values ?? []
        var slices: [(label: String, value: Double)] = []
        var dropped = data.dropped
        for (i, v) in values.enumerated() {
            guard let v else { continue }
            if v > 0, i < data.categories.count { slices.append((data.categories[i], v)) } else { dropped += 1 }
        }
        let total = slices.reduce(0) { $0 + $1.value }
        if slices.isEmpty || total <= 0 {
            var g = empty(o.kind, defaultHeight, data, false, dropped)
            g.height = clampHeight(o.height)
            g.viewW = pieSize
            g.viewH = pieSize
            return g
        }
        var arcs: [ChartArc] = []
        var legend: [ChartLegendItem] = []
        var rows: [[String]] = []
        var start = 0.0
        for (k, slice) in slices.enumerated() {
            let degrees = slice.value / total * 360
            let pct = pct1(slice.value / total * 100)
            let text = fmt(slice.value, o)
            arcs.append(ChartArc(series: k % paletteSize, tone: k / paletteSize, start: start, degrees: degrees, title: "\(slice.label): \(text) (\(pct)%)"))
            legend.append(ChartLegendItem(series: k % paletteSize, tone: k / paletteSize, label: slice.label))
            rows.append([slice.label, text, "\(pct)%"])
            start += degrees
        }
        var g = ChartGeometry()
        g.kind = o.kind
        g.viewW = pieSize
        g.viewH = pieSize
        g.height = clampHeight(o.height)
        g.truncated = data.truncated
        g.truncationNote = note(data, pie: true)
        g.dropped = dropped
        g.ignoredNote = ignored(dropped, pie: true)
        g.showLegend = o.showLegend ?? true
        g.arcs = arcs
        g.legend = legend
        g.tableHeader = ["Slice", "Value", "Share"]
        g.tableRows = rows
        g.pieRadius = radius
        g.pieInner = o.kind == .donut ? inner : 0
        return g
    }
}

/// The renderer's entry point: geometry for a chart node (props, data model and template scope come from the node).
@MainActor
extension ChartGeometry {
    static func from(node: A2uiNode) -> ChartGeometry {
        fromComponent(node.props, model: node.model, scope: node.scope)
    }
}
