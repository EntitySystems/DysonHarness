import SwiftUI

/// A table cell as shown (`text`) and as sorted (`number`, nil when not numeric). Port of Android `DCell`.
nonisolated struct A2uiCell: Equatable, Sendable {
    let text: String
    let number: Double?
    static let empty = A2uiCell(text: "", number: nil)
}

/// One DataTable page: source row indexes in display order, the match count, the clamped page and the page count.
nonisolated struct A2uiTablePage: Equatable, Sendable {
    let rows: [Int]
    let matches: Int
    let page: Int
    let pageCount: Int
}

/// A column of Table / DataTable: header text, `align` name, optional header node (Table) or row key + format (DataTable).
nonisolated struct A2uiColSpec: Sendable {
    var label = ""
    var align = ""
    var componentId = ""
    var key = ""
    var format: String?
}

/// Pure table math (port of Android `A2uiTables.kt` helpers / engine `DysonA2uiTable`), unit-tested in `A2uiDataTablesTests`.
/// Mobile limits: a table fills its width and shares it between the columns by content weight (min 80 pt each); when they cannot
/// fit, every column is 120 pt and the body scrolls horizontally. At most 20 columns, 200 rows and 2000 cells are drawn.
nonisolated enum A2uiTableMath {
    static let maxColumns = 20
    static let maxRows = 200
    static let maxCells = 2000
    static let cellWidth: CGFloat = 120
    static let minColumnWidth: CGFloat = 80
    /// ComparisonTable frozen feature column and minimum option column.
    static let featureWidth: CGFloat = 112
    static let optionMinWidth: CGFloat = 100

    /// Widths that add up to `avail`, each at least 80 pt and the rest shared by `weights`; nil when they cannot fit (the caller
    /// then uses 120 pt columns and scrolls), for no columns, or for an unknown/unbounded width.
    static func fitColumnWidths(_ avail: CGFloat?, _ weights: [Int]) -> [CGFloat]? {
        guard let avail, avail.isFinite, !weights.isEmpty else { return nil }
        // 0.5 pt less than the exact share (Android parity): rounding must never push the last column past the edge.
        let spare = avail - 0.5 - minColumnWidth * CGFloat(weights.count)
        guard spare >= 0 else { return nil }
        let total = CGFloat(max(weights.reduce(0, +), 1))
        return weights.map { minColumnWidth + spare * CGFloat($0) / total }
    }

    /// `fitColumnWidths`, else 120 pt per column.
    static func columnWidths(_ avail: CGFloat?, _ weights: [Int]) -> [CGFloat] {
        fitColumnWidths(avail, weights) ?? weights.map { _ in cellWidth }
    }

    /// Width of column `i`, 120 pt when out of range.
    static func width(_ widths: [CGFloat], _ i: Int) -> CGFloat { widths.indices.contains(i) ? widths[i] : cellWidth }

    /// Share of the width a column asks for: its longest text, 6...40 characters.
    static func columnWeight(_ texts: [String]) -> Int { min(max(texts.map(\.count).max() ?? 0, 6), 40) }

    /// A break opportunity after each underscore, so `NS_MEDIA_RETENTION_FAIL` wraps at `_`, not mid-word (F55/F58).
    static func softWrap(_ text: String) -> String {
        text.contains("_") ? text.replacingOccurrences(of: "_", with: "_\u{200B}") : text
    }

    /// TableCell `colSpan`: an integral number clamped to 1...20, anything else 1.
    static func span(_ value: Double?) -> Int {
        guard let value, value.isFinite, value == value.rounded(.down) else { return 1 }
        return Int(min(max(value, 1), Double(maxColumns)))
    }

    /// A literal JSON number (no binding), for structure counting.
    static func literalDouble(_ v: JSONValue?) -> Double? {
        switch v {
        case .int(let i)?: Double(i)
        case .double(let d)?: d
        default: nil
        }
    }

    /// DataTable `pageSize`: integral -> 1...100; absent or fractional -> 0 (no paging).
    static func pageSize(_ value: Double?) -> Int {
        guard let value, value.isFinite, value == value.rounded(.down) else { return 0 }
        return Int(min(max(value, 1), 100))
    }

    /// ComparisonTable option width: the options share what the frozen feature column leaves, at least 100 pt each.
    static func optionWidth(_ avail: CGFloat?, count: Int) -> CGFloat {
        guard count > 0, let avail, avail.isFinite else { return optionMinWidth }
        return max(optionMinWidth, (avail - featureWidth) / CGFloat(count))
    }

    /// JSON value -> cell: formatted numbers, `date` format, Yes/No for booleans; null, objects and arrays are empty.
    static func display(_ v: JSONValue?, format: String?) -> A2uiCell {
        switch v {
        case .string(let s)?:
            if format == "date" { return A2uiCell(text: A2uiFormat.date(s), number: nil) }
            let parsed = parseNumber(s)
            if let parsed, ["number", "currency", "percent", "compact"].contains(format ?? "") {
                return A2uiCell(text: A2uiFormat.number(parsed, format: format), number: parsed)
            }
            return A2uiCell(text: s, number: parsed)
        case .bool(let b)?:
            // Android/desktop parity: the literal words (no strings key).
            return A2uiCell(text: b ? "Yes" : "No", number: nil)
        case .int(let i)?:
            return A2uiCell(text: A2uiFormat.number(Double(i), format: format), number: Double(i))
        case .double(let d)? where d.isFinite:
            return A2uiCell(text: A2uiFormat.number(d, format: format), number: d)
        default:
            return .empty
        }
    }

    /// Stable permutation of positions: numeric when every non-empty cell is numeric, else case-insensitive text; empty cells last.
    static func sortCells(_ column: [A2uiCell], descending: Bool) -> [Int] {
        var numeric = false, text = false
        for c in column {
            if c.number != nil { numeric = true } else if !c.text.isEmpty { text = true }
        }
        let byNumber = numeric && !text
        func isEmpty(_ c: A2uiCell) -> Bool { c.number == nil && c.text.isEmpty }
        return column.indices.sorted { a, b in
            let x = column[a], y = column[b]
            let xe = isEmpty(x), ye = isEmpty(y)
            if xe || ye { return xe && ye ? a < b : !xe }
            var c: Int
            if byNumber {
                let l = x.number ?? 0, r = y.number ?? 0
                c = l < r ? -1 : (l > r ? 1 : 0)
            } else {
                let l = x.text.lowercased(), r = y.text.lowercased()
                c = l < r ? -1 : (l > r ? 1 : 0)
            }
            if descending { c = -c }
            return c != 0 ? c < 0 : a < b
        }
    }

    /// Indexes of rows where any cell contains `query` (case-insensitive, trimmed). A blank query keeps all.
    static func filterRows(_ rows: [[A2uiCell]], _ query: String?) -> [Int] {
        let needle = (query ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if needle.isEmpty { return Array(rows.indices) }
        return rows.indices.filter { r in rows[r].contains { $0.text.range(of: needle, options: .caseInsensitive) != nil } }
    }

    /// Filter, sort by `sortColumn` (out of range = source order), then one page. `pageSize` <= 0 shows everything.
    static func queryRows(_ rows: [[A2uiCell]], query: String?, sortColumn: Int, descending: Bool, page: Int, pageSize: Int) -> A2uiTablePage {
        var matches = filterRows(rows, query)
        if sortColumn >= 0, matches.count > 1 {
            let column = matches.map { sortColumn < rows[$0].count ? rows[$0][sortColumn] : A2uiCell.empty }
            matches = sortCells(column, descending: descending).map { matches[$0] }
        }
        let size = pageSize <= 0 ? max(1, matches.count) : pageSize
        let pageCount = max(1, (matches.count + size - 1) / size)
        let current = min(max(page, 0), pageCount - 1)
        let start = min(current * size, matches.count)
        let count = min(size, matches.count - start)
        return A2uiTablePage(rows: Array(matches[start..<(start + count)]), matches: matches.count, page: current, pageCount: pageCount)
    }

    private static func parseNumber(_ text: String) -> Double? {
        let s = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard s.wholeMatch(of: #/[+-]?([0-9]+\.?[0-9]*|\.[0-9]+)([eE][+-]?[0-9]+)?/#) != nil, let d = Double(s), d.isFinite else { return nil }
        return d
    }
}

extension A2uiNode {
    /// A nested value shown like a table cell (bindings resolved; numbers grouped, bools Yes/No).
    func dataText(_ dyn: JSONValue?) -> String { A2uiTableMath.display(valueOf(dyn), format: nil).text }

    /// `emptyLabel`, else "No data".
    func tableEmptyLabel() -> String {
        let s = string("emptyLabel")
        return s.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty ? L("a2ui_no_data") : s
    }
}

/// Width of one cell unit (a colSpan 1 TableCell) inside a Table built from TableSection/TableRow/TableCell children.
nonisolated struct A2uiCellWidthKey: EnvironmentKey {
    static let defaultValue: CGFloat = 120
}

/// True inside a header TableSection / TableRow.
nonisolated struct A2uiTableHeaderKey: EnvironmentKey {
    static let defaultValue = false
}

nonisolated extension EnvironmentValues {
    var a2uiCellWidth: CGFloat {
        get { self[A2uiCellWidthKey.self] }
        set { self[A2uiCellWidthKey.self] = newValue }
    }

    var a2uiTableHeader: Bool {
        get { self[A2uiTableHeaderKey.self] }
        set { self[A2uiTableHeaderKey.self] = newValue }
    }
}

/// `align` name -> text and frame alignment (start default).
func a2uiTextAlign(_ name: String) -> TextAlignment {
    switch name {
    case "center": .center
    case "end", "right": .trailing
    default: .leading
    }
}

func a2uiFrameAlign(_ name: String) -> Alignment {
    switch name {
    case "center": .top
    case "end", "right": .topTrailing
    default: .topLeading
    }
}

extension View {
    /// One table cell: 8/6 pt padding inside a fixed column width.
    func a2uiCell(width: CGFloat, align: Alignment = .topLeading) -> some View {
        padding(.horizontal, 8).padding(.vertical, 6).frame(width: width, alignment: align)
    }

    /// Hairline under a table row.
    func a2uiRowLine() -> some View {
        overlay(alignment: .bottom) { Rectangle().fill(Color(uiColor: .separator)).frame(height: 0.5) }
    }

    /// Rounded outline around a table body.
    func a2uiTableCard() -> some View {
        let shape = RoundedRectangle(cornerRadius: 10, style: .continuous)
        return clipShape(shape).overlay(shape.strokeBorder(Color(uiColor: .separator)))
    }
}

let a2uiHeaderFill = Color(uiColor: .tertiarySystemFill)

/// Cell text: wraps `_`-tokens at `_`, grows to show all of it unless `lines` caps it. VoiceOver reads the original text.
struct A2uiCellText: View {
    let text: String
    var header = false
    var align = ""
    var lines: Int?

    var body: some View {
        Text(verbatim: A2uiTableMath.softWrap(text))
            .font(header ? .subheadline.weight(.semibold) : .subheadline)
            .multilineTextAlignment(a2uiTextAlign(align))
            .lineLimit(lines)
            .fixedSize(horizontal: false, vertical: lines == nil)
            .accessibilityLabel(Text(verbatim: text))
    }
}

/// The scroll frame of a table body: `weights` (one per column) give the widths passed to `content`. They fill the measured width
/// when the columns fit, else every column is 120 pt and the body scrolls horizontally (same pattern as the Row layout).
struct A2uiFitTable<Content: View>: View {
    let weights: [Int]
    var identifier = "a2ui:Table.body"
    @ViewBuilder let content: ([CGFloat]) -> Content
    @State private var width: CGFloat?

    var body: some View {
        let widths = A2uiTableMath.columnWidths(width, weights)
        ScrollView(.horizontal) {
            VStack(alignment: .leading, spacing: 0) { content(widths) }
        }
        .scrollBounceBehavior(.basedOnSize, axes: .horizontal)
        .defaultScrollAnchor(.leading)
        .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
        .accessibilityIdentifier(identifier)
    }
}
