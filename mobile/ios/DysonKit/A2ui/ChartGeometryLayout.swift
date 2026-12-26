import Foundation

/// Cartesian layout (bar, line, area, sparkline) of `ChartGeometry`: scales, grid, labels, bars, runs, dots, table. Port of the
/// engine's `DysonA2uiChartGeometry.Cartesian` (Android `ChartGeometry.cartesian`). Pure; never crashes on ragged data.
nonisolated extension ChartGeometry {
    static func cartesian(_ data: ChartData, _ o: ChartOptions, _ height: Int) -> ChartGeometry {
        let kind = o.kind
        let spark = kind == .sparkline
        let series = spark ? Array(data.series.prefix(1)) : data.series
        let cats = data.categories
        let n = cats.count
        let count = series.count
        let horizontal = kind == .bar && o.horizontal
        let stacked = o.stacked && count > 1 && (kind == .bar || kind == .area)
        let filled = kind == .area || spark

        func value(_ s: Int, _ i: Int) -> Double? {
            guard s < series.count, i < series[s].values.count else { return nil }
            return series[s].values[i]
        }

        // lower/upper edge per series and category; nil = no value (a gap).
        var lower = [[Double?]](repeating: [Double?](repeating: nil, count: n), count: count)
        var upper = lower
        for i in 0..<n {
            var pos = 0.0
            var neg = 0.0
            for s in 0..<count {
                let v = value(s, i)
                if stacked {
                    let x = v ?? 0
                    if x >= 0 {
                        lower[s][i] = pos
                        upper[s][i] = pos + x
                        pos += x
                    } else {
                        lower[s][i] = neg
                        upper[s][i] = neg + x
                        neg += x
                    }
                } else if let v {
                    lower[s][i] = 0
                    upper[s][i] = v
                }
            }
        }
        var lo = Double.greatestFiniteMagnitude
        var hi = -Double.greatestFiniteMagnitude
        for row in upper { for case let v? in row { lo = Swift.min(lo, v); hi = Swift.max(hi, v) } }
        if stacked { for row in lower { for case let v? in row { lo = Swift.min(lo, v); hi = Swift.max(hi, v) } } }
        if lo > hi { return empty(kind, height, data, spark, data.dropped) }
        if kind != .line && !spark { lo = Swift.min(lo, 0); hi = Swift.max(hi, 0) }
        let axis = spark ? ChartAxis(min: lo, max: hi == lo ? lo + 1 : hi, step: 0, ticks: []) : niceTicks(lo, hi)
        let span = axis.max - axis.min

        let w = spark ? sparkW : width
        let h = spark ? sparkH : Double(height)
        let left = spark ? 2.0 : horizontal ? 84.0 : 44.0
        let right = spark ? 2.0 : 12.0
        let top = spark ? 2.0 : 12.0
        let bottom = spark ? 2.0 : horizontal ? 20.0 : 28.0
        let pw = w - left - right
        let ph = h - top - bottom
        func valueY(_ v: Double) -> Double { top + ph - (v - axis.min) / span * ph }
        func valueX(_ v: Double) -> Double { left + (v - axis.min) / span * pw }
        func catX(_ i: Int) -> Double { left + (Double(i) + 0.5) * pw / Double(n) }
        func catY(_ i: Int) -> Double { top + (Double(i) + 0.5) * ph / Double(n) }

        var grid: [ChartLine] = []
        var labels: [ChartText] = []
        if !spark {
            for t in axis.ticks {
                let text = tickLabel(t, o.format)
                if horizontal {
                    let x = valueX(t)
                    grid.append(ChartLine(x1: x, y1: top, x2: x, y2: top + ph))
                    labels.append(ChartText(text: text, x: x, y: h - 6, anchor: "middle"))
                } else {
                    let y = valueY(t)
                    grid.append(ChartLine(x1: left, y1: y, x2: left + pw, y2: y))
                    labels.append(ChartText(text: text, x: left - 6, y: y + 4, anchor: "end"))
                }
            }
            let room = horizontal ? ph / 16 : pw / 56
            let every = Swift.max(1, toInt((Double(n) / Swift.max(1, room.rounded(.down))).rounded(.up)))
            var i = 0
            while i < n {
                labels.append(horizontal
                    ? ChartText(text: short(cats[i]), x: left - 6, y: catY(i) + 4, anchor: "end")
                    : ChartText(text: short(cats[i]), x: catX(i), y: h - 8, anchor: "middle"))
                i += every
            }
        }

        func pointTitle(_ s: Int, _ i: Int, _ v: Double) -> String {
            count > 1 ? "\(cats[i]): \(series[s].label) \(fmt(v, o))" : "\(cats[i]): \(fmt(v, o))"
        }

        var paths: [ChartPath] = []
        var dots: [ChartDot] = []
        var rects: [ChartRect] = []
        if kind == .bar {
            let band = (horizontal ? ph : pw) / Double(n)
            let group = band * 0.8
            let barW = stacked ? group : group / Double(count)
            for s in 0..<count {
                for i in 0..<n {
                    guard let b = upper[s][i], let a = lower[s][i], a != b else { continue }
                    let along = Double(i) * band + (band - group) / 2 + (stacked ? 0 : Double(s) * barW)
                    let title = pointTitle(s, i, value(s, i) ?? 0)
                    let thick = Swift.max(0.5, barW - (stacked ? 0 : 1))
                    if horizontal {
                        let x1 = valueX(a)
                        let x2 = valueX(b)
                        rects.append(ChartRect(series: s % paletteSize, x: Swift.min(x1, x2), y: top + along, w: Swift.abs(x2 - x1), h: thick, title: title))
                    } else {
                        let y1 = valueY(a)
                        let y2 = valueY(b)
                        rects.append(ChartRect(series: s % paletteSize, x: left + along, y: Swift.min(y1, y2), w: thick, h: Swift.abs(y2 - y1), title: title))
                    }
                }
            }
        } else {
            let dotted = o.showDots && !spark && kind == .line
            for s in 0..<count {
                var runs: [ChartRun] = []
                var run: [Int] = []
                func flush() {
                    if run.isEmpty { return }
                    // A one-point run has no segment: draw it as a dot so isolated points stay visible.
                    if run.count == 1, !dotted, let only = run.first, let u = upper[s][only] {
                        dots.append(ChartDot(series: s % paletteSize, x: catX(only), y: valueY(u), title: pointTitle(s, only, value(s, only) ?? 0)))
                    }
                    runs.append(ChartRun(
                        x: run.map { catX($0) },
                        y: run.map { valueY(upper[s][$0] ?? 0) },
                        base: run.map { (i: Int) -> Double in
                            if !filled { return 0 }
                            if spark { return top + ph }
                            return valueY(lower[s][i] ?? 0)
                        }))
                    run.removeAll()
                }
                for i in 0..<n {
                    guard let u = upper[s][i] else { flush(); continue }
                    run.append(i)
                    if dotted { dots.append(ChartDot(series: s % paletteSize, x: catX(i), y: valueY(u), title: pointTitle(s, i, value(s, i) ?? 0))) }
                }
                flush()
                if !runs.isEmpty { paths.append(ChartPath(series: s % paletteSize, runs: runs, filled: filled)) }
            }
        }

        var g = ChartGeometry()
        g.kind = kind
        g.viewW = w
        g.viewH = h
        g.height = spark ? Int(sparkH) : height
        g.truncated = data.truncated
        g.truncationNote = note(data)
        g.dropped = data.dropped
        g.ignoredNote = ignored(data.dropped, pie: false)
        g.description = spark ? series.first.map { sparkDescription($0, cats, o) } : nil
        g.showDots = o.showDots
        g.showLegend = !spark && (o.showLegend ?? (count > 1))
        g.grid = grid
        g.labels = labels
        g.paths = paths
        g.dots = dots
        g.rects = rects
        g.legend = series.enumerated().map { ChartLegendItem(series: $0.offset % paletteSize, tone: 0, label: $0.element.label) }
        g.tableHeader = ["Category"] + series.map(\.label)
        var tableRows: [[String]] = []
        for i in 0..<n {
            var row = [cats[i]]
            for s in 0..<count {
                if let v = value(s, i) { row.append(fmt(v, o)) } else { row.append("") }
            }
            tableRows.append(row)
        }
        g.tableRows = tableRows
        g.plotLeft = left
        g.plotTop = top
        g.plotW = pw
        g.plotH = ph
        g.horizontal = horizontal
        return g
    }

    private static func sparkDescription(_ s: ChartSeries, _ cats: [String], _ o: ChartOptions) -> String {
        let plotted = s.values.compactMap { $0 }
        guard let first = plotted.first, let lastIndex = s.values.lastIndex(where: { $0 != nil }),
              let last = s.values[lastIndex], lastIndex < cats.count else { return "" }
        let lo = plotted.reduce(first, Swift.min)
        let hi = plotted.reduce(first, Swift.max)
        return "\(plotted.count) \(plotted.count == 1 ? "point" : "points"), from \(fmt(lo, o)) to \(fmt(hi, o)), last \(cats[lastIndex]): \(fmt(last, o))"
    }
}
