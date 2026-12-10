import Foundation

/// A chart series chosen by the `series` prop: the data key and the label shown in legends and tables.
nonisolated struct ChartSeriesSpec: Equatable, Sendable {
    let key: String
    let label: String
}

/// One plotted series; `values` lines up with `ChartData.categories` (nil = no value).
nonisolated struct ChartSeries: Equatable, Sendable {
    let key: String
    let label: String
    let values: [Double?]
}

/// Normalised chart input. `dropped` counts non-finite or non-numeric values; `truncated` is set when a cap cut data.
nonisolated struct ChartData: Equatable, Sendable {
    var categories: [String]
    var series: [ChartSeries]
    var dropped: Int
    var truncated: Bool
    var rowsCut = false
    var seriesCut = false

    var isEmpty: Bool {
        categories.isEmpty || series.isEmpty || series.allSatisfy { $0.values.allSatisfy { $0 == nil } }
    }
}

/// Data extraction and caps: port of the engine's `DysonA2uiChart` (Android `A2uiChart`). Pure and never throws; the shared
/// fixture `mobile/contract-fixtures/v1/a2ui-chart-cases.json` pins every implementation to one behaviour.
///
/// ponytail: `JSONValue` objects lose key order, so "first string key", "all numeric keys" and the pivot's series order use sorted
/// key order (the engine uses insertion order). Give `xKey` and `series` to pin the order; upgrade path: an ordered JSON object.
nonisolated enum A2uiChart {
    static let defaultSeries = "value"
    static let maxSeries = 8
    static let maxPointsPerSeries = 500
    static let maxPoints = 2000
    static let maxPieSlices = 24

    /// Series list from a literal `series` array (names or `{key, label?}`); nil when absent, bound or empty.
    static func parseSeries(_ node: JSONValue?) -> [ChartSeriesSpec]? {
        guard case .array(let array)? = node else { return nil }
        var list: [ChartSeriesSpec] = []
        for item in array {
            if let key = A2uiBinding.asString(item) {
                list.append(ChartSeriesSpec(key: key, label: key))
            } else if case .object(let o) = item, let key = A2uiBinding.asString(o["key"]) {
                list.append(ChartSeriesSpec(key: key, label: A2uiBinding.asString(o["label"]) ?? key))
            }
        }
        return list.isEmpty ? nil : list
    }

    /// Index of the first element of a literal data array that breaks a cap (points per series, total points), or nil.
    /// Counts the points `normalize` would plot: finite values of the selected series only, at most 8 series.
    static func capViolation(_ data: [JSONValue], xKey: String? = nil, series: [ChartSeriesSpec]? = nil) -> Int? {
        let rows = data.compactMap { $0.object }
        guard let firstRow = rows.first else { return nil }
        let x: String? = (xKey == nil || isBlank(xKey ?? "")) ? nil : xKey
        let playground = series == nil && x == nil && isPlayground(firstRow)
        let keys: [String] = playground ? [] : Array(selectedKeys(rows, xKeyOf(rows, x), series).prefix(maxSeries))
        var perSeries: [String: Int] = [:]
        var total = 0

        func over(_ key: String) -> Bool {
            if perSeries[key] == nil && perSeries.count >= maxSeries { return false }
            total += 1
            let n = (perSeries[key] ?? 0) + 1
            perSeries[key] = n
            return n > maxPointsPerSeries || total > maxPoints
        }

        for (i, el) in data.enumerated() {
            guard case .object(let row) = el else { continue }
            if playground {
                if number(row["y"]) != nil, over(text(row["series"]) ?? defaultSeries) { return i }
                continue
            }
            for key in keys where row[key] != nil && number(row[key]) != nil && over(key) { return i }
        }
        return nil
    }

    /// Pivots `data` (playground `{x, y, series?}` or standard `xKey` + `series`); `pie` reads `{label|name, value}` (max 24 slices).
    static func normalize(_ data: JSONValue?, xKey: String? = nil, series: [ChartSeriesSpec]? = nil, pie: Bool = false) -> ChartData {
        let none = ChartData(categories: [], series: [], dropped: 0, truncated: false)
        guard case .array(let all)? = data else { return none }
        let rows = all.compactMap { $0.object }
        guard let firstRow = rows.first else { return none }
        var rowsCut = false
        var seriesCut = false
        var dropped = 0
        var categories: [String] = []
        var byKey: [String: [Double?]] = [:]
        var order: [String] = []
        var labels: [String: String] = [:]
        var categoryIndex: [String: Int] = [:]

        func put(_ category: String, _ seriesKey: String, _ value: Double?) {
            guard let value else { dropped += 1; return }
            let at: Int
            if let existing = categoryIndex[category] {
                at = existing
            } else {
                if categories.count >= (pie ? maxPieSlices : maxPointsPerSeries) { rowsCut = true; return }
                at = categories.count
                categoryIndex[category] = at
                categories.append(category)
                for k in order { byKey[k, default: []].append(nil) }
            }
            if byKey[seriesKey] == nil {
                if byKey.count >= maxSeries { seriesCut = true; return }
                byKey[seriesKey] = [Double?](repeating: nil, count: categories.count)
                order.append(seriesKey)
            }
            byKey[seriesKey]?[at] = value
        }

        if pie {
            for row in rows {
                put(text(row["label"]) ?? text(row["name"]) ?? text(row[xKey ?? "label"]) ?? "", defaultSeries, number(row["value"]))
            }
        } else if series == nil && xKey == nil && isPlayground(firstRow) {
            for row in rows { put(text(row["x"]) ?? "", text(row["series"]) ?? defaultSeries, number(row["y"])) }
        } else {
            let x = xKeyOf(rows, xKey)
            let keys = selectedKeys(rows, x, series)
            for spec in series ?? [] { labels[spec.key] = spec.label }
            for row in rows {
                let category = text(row[x]) ?? ""
                for key in keys where row[key] != nil { put(category, key, number(row[key])) }
            }
        }

        var total = 0
        var result: [ChartSeries] = []
        for key in order {
            var values = byKey[key] ?? []
            while values.count < categories.count { values.append(nil) }
            let count = values.reduce(0) { $0 + ($1 == nil ? 0 : 1) }
            if total + count > maxPoints {
                seriesCut = true
                break
            }
            total += count
            result.append(ChartSeries(key: key, label: labels[key] ?? key, values: values))
        }
        return ChartData(categories: categories, series: result, dropped: dropped, truncated: rowsCut || seriesCut, rowsCut: rowsCut, seriesCut: seriesCut)
    }

    /// A JSON string or number as text; nil for everything else (null, bool, object, array).
    static func text(_ node: JSONValue?) -> String? {
        switch node {
        case .string(let s)?: return s
        case .int(let i)?: return String(i)
        case .double(let d)?: return numberText(d)
        default: return nil
        }
    }

    /// Finite double from a JSON number or numeric string; nil for NaN, Infinity and everything else.
    static func number(_ node: JSONValue?) -> Double? {
        switch node {
        case .int(let i)?:
            return Double(i)
        case .double(let d)?:
            return d.isFinite ? d : nil
        case .string(let s)?:
            let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
            guard t.wholeMatch(of: #/[+-]?([0-9]+\.?[0-9]*|\.[0-9]+)([eE][+-]?[0-9]+)?/#) != nil,
                  let d = Double(t), d.isFinite else { return nil }
            return d
        default:
            return nil
        }
    }

    /// A JSON number (not a string, bool or null).
    static func isNumberKind(_ v: JSONValue?) -> Bool {
        switch v {
        case .int?, .double?: true
        default: false
        }
    }

    // MARK: - private

    private static func isBlank(_ s: String) -> Bool { s.allSatisfy { $0.isWhitespace } }

    private static func isPlayground(_ row: [String: JSONValue]) -> Bool { row["x"] != nil && row["y"] != nil }

    private static func xKeyOf(_ rows: [[String: JSONValue]], _ xKey: String?) -> String {
        if let xKey { return xKey }
        guard let first = rows.first else { return "x" }
        return first.keys.sorted().first(where: { A2uiBinding.asString(first[$0]) != nil }) ?? "x"
    }

    private static func selectedKeys(_ rows: [[String: JSONValue]], _ x: String, _ series: [ChartSeriesSpec]?) -> [String] {
        guard let series else { return numericKeys(rows, x) }
        var seen = Set<String>()
        return series.map(\.key).filter { seen.insert($0).inserted }
    }

    private static func numericKeys(_ rows: [[String: JSONValue]], _ xKey: String) -> [String] {
        var keys: [String] = []
        var seen = Set<String>()
        for row in rows {
            for key in row.keys.sorted() where key != xKey && !seen.contains(key) && isNumberKind(row[key]) {
                seen.insert(key)
                keys.append(key)
            }
        }
        return keys
    }

    /// JSON-style text of a double: integral values drop the ".0", others use the shortest round-trip text.
    private static func numberText(_ d: Double) -> String {
        if d.isFinite, d == d.rounded(), abs(d) < 1e15 { return String(Int64(d)) }
        return "\(d)"
    }
}
