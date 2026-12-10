import SwiftUI

/// Table group (6): Table, TableSection, TableRow, TableCell, DataTable, ComparisonTable. Desktop: A2uiTableNode.razor; Android:
/// A2uiTables.kt. Mobile limits: a table fills the width it is given and shares it between the columns by content weight (min 80 pt
/// each, `A2uiTableMath.fitColumnWidths`); when the columns cannot fit, each is 120 pt and the body scrolls horizontally. `_`-tokens
/// wrap at `_` (F55/F58). TableCell `rowSpan` is ignored (the text stays), `colSpan` is a width multiple. A header row is styled, not
/// pinned. ComparisonTable keeps the feature column frozen while the options scroll.
/// ponytail: rows are built eagerly (at most 200 rows / 2000 cells, the server caps the same); upgrade path: LazyVStack in a bounded
/// height.
let tableRenderers: [String: A2uiRenderer] = [
    "Table": { n in n.has("children") ? AnyView(A2uiStructuredTable(node: n)) : AnyView(A2uiGridTable(node: n)) },
    "TableSection": { AnyView(A2uiTableSection(node: $0)) },
    "TableRow": { AnyView(A2uiTableRow(node: $0)) },
    "TableCell": { AnyView(A2uiTableCell(node: $0)) },
    "DataTable": { AnyView(A2uiDataTable(node: $0)) },
    "ComparisonTable": { AnyView(A2uiComparisonTable(node: $0)) },
]

extension A2uiNode {
    /// Columns of a Table made of TableSection/TableRow/TableCell children (a row's `label` is one more); 0 when unknown (templates).
    func structuredTableColumns() -> Int {
        func ids(_ v: JSONValue?) -> [String] { v?.array?.compactMap(\.string) ?? [] }
        func cells(_ id: String, _ depth: Int) -> Int {
            guard depth < A2uiNode.maxDepth, let c = componentOf(id) else { return 0 }
            switch c["component"]?.string {
            case "TableCell": return A2uiTableMath.span(A2uiTableMath.literalDouble(c["colSpan"]))
            case "TableRow":
                let label = (c["label"]?.string ?? "").trimmingCharacters(in: .whitespaces).isEmpty ? 0 : 1
                return label + ids(c["children"]).reduce(0) { $0 + cells($1, depth + 1) }
            case "TableSection": return ids(c["children"]).map { cells($0, depth + 1) }.max() ?? 0
            default: return 0
            }
        }
        return min(children().map { cells($0.id, 0) }.max() ?? 0, A2uiTableMath.maxColumns)
    }

    /// Literal or bound array under `prop`, capped.
    func tableEntries(_ prop: String, max: Int) -> [JSONValue] { Array((value(prop)?.array ?? []).prefix(max)) }
}

/// The caption is the table's VoiceOver label (and shown under it).
private struct A2uiTableFrame<Content: View>: View {
    let caption: String
    @ViewBuilder let content: () -> Content

    var body: some View {
        let stack = VStack(alignment: .leading, spacing: 4) {
            content().a2uiTableCard()
            if !caption.isEmpty { Text(verbatim: caption).font(.footnote).foregroundStyle(.secondary).accessibilityHidden(true) }
        }
        .accessibilityElement(children: .contain)
        if caption.isEmpty { stack } else { stack.accessibilityLabel(Text(verbatim: caption)) }
    }
}

/// Table from `columns` + `rows`: header row (strings, `{label, align}` or `{componentId}`), cells text / number / `{componentId}`.
struct A2uiGridTable: View {
    let node: A2uiNode

    var body: some View {
        let cols: [A2uiColSpec] = node.tableEntries("columns", max: A2uiTableMath.maxColumns).map { e in
            guard let o = e.object else { return A2uiColSpec(label: A2uiTableMath.display(e, format: nil).text) }
            return A2uiColSpec(label: node.dataText(o["label"]), align: node.dataText(o["align"]), componentId: node.str(o["componentId"]))
        }
        var rows: [[JSONValue]] = []
        var cells = 0
        for e in node.tableEntries("rows", max: A2uiTableMath.maxRows) {
            guard let row = e.array.map({ Array($0.prefix(A2uiTableMath.maxColumns)) }) else { continue }
            cells += row.count
            if cells > A2uiTableMath.maxCells { break }
            rows.append(row)
        }
        let count = max(cols.count, rows.map(\.count).max() ?? 0)
        let weights = (0..<count).map { c in
            A2uiTableMath.columnWeight((c < cols.count ? [cols[c].label] : []) + rows.compactMap { c < $0.count ? cellText($0[c]) : nil })
        }
        return A2uiTableFrame(caption: node.string("caption")) {
            A2uiFitTable(weights: weights) { widths in
                if !cols.isEmpty {
                    HStack(alignment: .top, spacing: 0) {
                        ForEach(cols.indices, id: \.self) { i in
                            Group {
                                if !cols[i].componentId.isEmpty {
                                    node.render(id: cols[i].componentId)
                                } else {
                                    A2uiCellText(text: cols[i].label, header: true, align: cols[i].align).accessibilityAddTraits(.isHeader)
                                }
                            }
                            .a2uiCell(width: A2uiTableMath.width(widths, i), align: a2uiFrameAlign(cols[i].align))
                        }
                    }
                    .background(a2uiHeaderFill)
                    .a2uiRowLine()
                }
                if rows.isEmpty {
                    A2uiCellText(text: node.tableEmptyLabel()).a2uiCell(width: max(A2uiTableMath.cellWidth, widths.reduce(0, +)))
                }
                ForEach(rows.indices, id: \.self) { r in
                    HStack(alignment: .top, spacing: 0) {
                        ForEach(rows[r].indices, id: \.self) { c in
                            let align = c < cols.count ? cols[c].align : ""
                            cell(rows[r][c], align: align).a2uiCell(width: A2uiTableMath.width(widths, c), align: a2uiFrameAlign(align))
                        }
                    }
                    .a2uiRowLine()
                    .accessibilityElement(children: .combine)
                }
            }
        }
    }

    private func cellText(_ v: JSONValue) -> String {
        A2uiTableMath.display(node.valueOf(v), format: nil).text
    }

    @ViewBuilder private func cell(_ v: JSONValue, align: String) -> some View {
        let id = v.object.map { node.str($0["componentId"]) } ?? ""
        if !id.isEmpty {
            node.render(id: id)
        } else {
            A2uiCellText(text: cellText(v), align: align)
        }
    }
}

/// Table from TableSection / TableRow / TableCell children: one cell unit = the width of one of `structuredTableColumns()` equal
/// columns (fitted to the width, else 120 pt and scrolling).
struct A2uiStructuredTable: View {
    let node: A2uiNode

    var body: some View {
        let kids = node.children()
        let weights = Array(repeating: 1, count: node.structuredTableColumns())
        A2uiTableFrame(caption: node.string("caption")) {
            A2uiFitTable(weights: weights) { widths in
                let unit = widths.first ?? A2uiTableMath.cellWidth
                ForEach(kids.indices, id: \.self) { i in node.render(kids[i]) }
                    .environment(\.a2uiCellWidth, unit)
                    .environment(\.a2uiTableHeader, false)
                if kids.isEmpty { A2uiCellText(text: node.tableEmptyLabel()).a2uiCell(width: A2uiTableMath.cellWidth) }
            }
        }
    }
}

/// TableSection: its rows stacked; `header` styles them as header rows.
struct A2uiTableSection: View {
    let node: A2uiNode

    var body: some View {
        VStack(alignment: .leading, spacing: 0) { node.renderChildren() }
            .environment(\.a2uiTableHeader, node.bool("header"))
    }
}

/// TableRow: optional `label` cell, then its TableCell children side by side; header rows get the header fill.
struct A2uiTableRow: View {
    let node: A2uiNode
    @Environment(\.a2uiTableHeader) private var sectionHeader
    @Environment(\.a2uiCellWidth) private var unit

    var body: some View {
        let header = sectionHeader || node.bool("header")
        let label = node.string("label")
        HStack(alignment: .top, spacing: 0) {
            if !label.trimmingCharacters(in: .whitespaces).isEmpty {
                A2uiCellText(text: label, header: true).a2uiCell(width: unit)
            }
            node.renderChildren()
        }
        .background(header ? a2uiHeaderFill : Color.clear)
        .a2uiRowLine()
        .environment(\.a2uiTableHeader, header)
        .accessibilityAddTraits(header ? .isHeader : [])
    }
}

/// TableCell: `colSpan` cell units wide (rowSpan ignored); its `child` node, else `text`.
struct A2uiTableCell: View {
    let node: A2uiNode
    @Environment(\.a2uiTableHeader) private var header
    @Environment(\.a2uiCellWidth) private var unit

    var body: some View {
        let span = A2uiTableMath.span(node.number("colSpan"))
        Group {
            if let inner = node.child() {
                node.render(inner)
            } else {
                A2uiCellText(text: node.string("text"), header: header, align: node.literal("align") ?? "")
            }
        }
        .a2uiCell(width: unit * CGFloat(span), align: a2uiFrameAlign(node.literal("align") ?? ""))
    }
}

/// DataTable: `columns` `{key, label, format, align}` (numeric formats align end), object `rows`; tap a header to sort (again to
/// reverse); `searchable` adds a filter field; `pageSize` pages with Previous / Next. Local state only (never written to the model).
struct A2uiDataTable: View {
    let node: A2uiNode
    @State private var query = ""
    @State private var sort = -1
    @State private var desc = false
    @State private var page = 0

    private static let numeric: Set<String> = ["number", "currency", "percent", "compact"]

    var body: some View {
        let cols: [A2uiColSpec] = node.tableEntries("columns", max: A2uiTableMath.maxColumns).compactMap { e in
            guard let o = e.object else { return nil }
            let format = node.dataText(o["format"])
            var align = node.dataText(o["align"])
            if align.isEmpty && Self.numeric.contains(format) { align = "end" }
            return A2uiColSpec(label: node.dataText(o["label"]), align: align, key: node.str(o["key"]), format: format.isEmpty ? nil : format)
        }
        let rows: [[A2uiCell]] = node.tableEntries("rows", max: A2uiTableMath.maxRows).compactMap(\.object).map { row in
            cols.map { A2uiTableMath.display($0.key.isEmpty ? nil : row[$0.key], format: $0.format) }
        }
        let result = A2uiTableMath.queryRows(rows, query: query, sortColumn: sort < cols.count ? sort : -1, descending: desc,
                                             page: page, pageSize: A2uiTableMath.pageSize(node.number("pageSize")))
        let weights = cols.indices.map { c in A2uiTableMath.columnWeight([cols[c].label] + rows.map { $0[c].text }) }
        VStack(alignment: .leading, spacing: 6) {
            A2uiDataTitle(text: node.string("title"))
            if node.bool("searchable") {
                TextField(L("a2ui_filter_rows"), text: Binding(get: { query }, set: { query = String($0.prefix(100)); page = 0 }))
                    .textFieldStyle(.roundedBorder)
                    .autocorrectionDisabled()
                    .textInputAutocapitalization(.never)
                    .frame(minHeight: 44)
                    .accessibilityIdentifier("a2ui:DataTable.search")
            }
            A2uiFitTable(weights: weights, identifier: "a2ui:DataTable.body") { widths in
                HStack(alignment: .top, spacing: 0) {
                    ForEach(cols.indices, id: \.self) { i in headerCell(cols[i], i, width: A2uiTableMath.width(widths, i)) }
                }
                .background(a2uiHeaderFill)
                .a2uiRowLine()
                if result.rows.isEmpty {
                    A2uiCellText(text: query.isEmpty ? node.tableEmptyLabel() : L("a2ui_no_rows"))
                        .a2uiCell(width: max(A2uiTableMath.cellWidth, widths.reduce(0, +)))
                }
                ForEach(result.rows, id: \.self) { r in
                    HStack(alignment: .top, spacing: 0) {
                        ForEach(cols.indices, id: \.self) { c in
                            A2uiCellText(text: rows[r][c].text, align: cols[c].align)
                                .a2uiCell(width: A2uiTableMath.width(widths, c), align: a2uiFrameAlign(cols[c].align))
                        }
                    }
                    .a2uiRowLine()
                    .accessibilityElement(children: .combine)
                }
            }
            .a2uiTableCard()
            if result.pageCount > 1 { pager(result) }
        }
    }

    private func headerCell(_ c: A2uiColSpec, _ i: Int, width: CGFloat) -> some View {
        let mark = sort != i ? "" : (desc ? " \u{25BC}" : " \u{25B2}")
        return Button {
            if sort == i { desc.toggle() } else { sort = i; desc = false }
            page = 0
        } label: {
            A2uiCellText(text: c.label + mark, header: true, align: c.align)
                .frame(maxWidth: .infinity, minHeight: 32, alignment: a2uiFrameAlign(c.align))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .a2uiCell(width: width, align: a2uiFrameAlign(c.align))
        .accessibilityAddTraits(.isHeader)
        .accessibilityLabel(Text(verbatim: c.label))
        .accessibilityValue(Text(verbatim: sort != i ? "" : (desc ? "\u{25BC}" : "\u{25B2}")))
    }

    private func pager(_ p: A2uiTablePage) -> some View {
        HStack {
            Button(L("a2ui_previous")) { page = p.page - 1 }
                .disabled(p.page <= 0)
                .frame(minHeight: 44)
                .accessibilityIdentifier("a2ui:DataTable.previous")
            Spacer(minLength: 8)
            Text(L("a2ui_page_of", String(p.page + 1), String(p.pageCount), String(p.matches)))
                .font(.footnote).foregroundStyle(.secondary).multilineTextAlignment(.center)
            Spacer(minLength: 8)
            Button(L("a2ui_next")) { page = p.page + 1 }
                .disabled(p.page >= p.pageCount - 1)
                .frame(minHeight: 44)
                .accessibilityIdentifier("a2ui:DataTable.next")
        }
    }
}

/// ComparisonTable: frozen "Feature" column; up to 8 `options` share the rest (at least 100 pt each, scrolling when wider);
/// `highlight` tints one option; `true` / `false` values draw a check / cross. Rows have one fixed height so both sides line up
/// (longer text ends in an ellipsis after 2 lines).
struct A2uiComparisonTable: View {
    let node: A2uiNode
    @State private var width: CGFloat?
    @ScaledMetric(relativeTo: .subheadline) private var rowHeight: CGFloat = 56

    var body: some View {
        let options = Array(node.stringList("options").prefix(8))
        let h = node.number("highlight").flatMap { $0 == $0.rounded(.down) && $0 >= 0 && $0 < Double(options.count) ? Int($0) : nil } ?? -1
        let rows = node.tableEntries("rows", max: 50).compactMap(\.object)
        let optW = A2uiTableMath.optionWidth(width, count: options.count)
        VStack(alignment: .leading, spacing: 6) {
            A2uiDataTitle(text: node.string("title"))
            HStack(alignment: .top, spacing: 0) {
                VStack(alignment: .leading, spacing: 0) {
                    box(A2uiCellText(text: L("a2ui_feature"), header: true, lines: 2), width: A2uiTableMath.featureWidth, fill: a2uiHeaderFill)
                        .accessibilityAddTraits(.isHeader)
                    ForEach(rows.indices, id: \.self) { r in
                        box(A2uiCellText(text: node.dataText(rows[r]["feature"]), header: true, lines: 2), width: A2uiTableMath.featureWidth)
                    }
                }
                ScrollView(.horizontal) {
                    VStack(alignment: .leading, spacing: 0) {
                        HStack(spacing: 0) {
                            ForEach(options.indices, id: \.self) { i in
                                box(A2uiCellText(text: options[i], header: true, lines: 2), width: optW,
                                    fill: i == h ? DysonTheme.accent.opacity(0.12) : a2uiHeaderFill)
                                    .accessibilityAddTraits(.isHeader)
                            }
                        }
                        ForEach(rows.indices, id: \.self) { r in
                            let values = node.valueOf(rows[r]["values"])?.array ?? []
                            HStack(spacing: 0) {
                                ForEach(options.indices, id: \.self) { i in
                                    box(value(i < values.count ? values[i] : nil), width: optW,
                                        fill: i == h ? DysonTheme.accent.opacity(0.12) : .clear)
                                }
                            }
                        }
                    }
                }
                .scrollBounceBehavior(.basedOnSize, axes: .horizontal)
                .defaultScrollAnchor(.leading)
            }
            .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
            .a2uiTableCard()
            .accessibilityIdentifier("a2ui:ComparisonTable.body")
        }
    }

    private func box(_ content: some View, width: CGFloat, fill: Color = .clear) -> some View {
        content
            .padding(8)
            .frame(width: width, height: rowHeight, alignment: .leading)
            .background(fill)
            .a2uiRowLine()
    }

    @ViewBuilder private func value(_ v: JSONValue?) -> some View {
        switch v {
        case .bool(true)?:
            Image(systemName: "checkmark").fontWeight(.bold).foregroundStyle(.green).accessibilityLabel(Text(verbatim: "Yes"))
        case .bool(false)?:
            Image(systemName: "xmark").fontWeight(.bold).foregroundStyle(.red).accessibilityLabel(Text(verbatim: "No"))
        default:
            A2uiCellText(text: A2uiTableMath.display(v, format: nil).text, lines: 2)
        }
    }
}
