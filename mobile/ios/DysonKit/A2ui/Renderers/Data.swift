import SwiftUI

/// Data group (13). Desktop: A2uiDataNode.razor; Android: A2uiData.kt. Mobile limits: avatar images are never loaded (initials
/// only); Map draws the relative positions of the markers without tiles (`A2uiMapMath`) plus a selectable marker list; a Timeline
/// icon is a small glyph next to the title; KeyValueList uses 1 column below 600 pt. Timeline, TagList, Avatar, AvatarGroup, Agenda
/// and Map live in DataMore.swift; the Table family in Tables.swift.
let dataRenderers: [String: A2uiRenderer] = [
    "ListItem": { AnyView(A2uiListItem(node: $0)) },
    "Stat": { n in AnyView(A2uiStatCard(node: n, item: n.props)) },
    "StatGroup": { AnyView(A2uiStatGroup(node: $0)) },
    "KeyValueList": { AnyView(A2uiKeyValueList(node: $0)) },
    "Timeline": { AnyView(A2uiTimeline(node: $0)) },
    "Progress": { AnyView(A2uiProgressBar(node: $0)) },
    "RadialProgress": { AnyView(A2uiRadialProgress(node: $0)) },
    "Rating": { AnyView(A2uiRating(node: $0)) },
    "TagList": { AnyView(A2uiTagList(node: $0)) },
    "Avatar": { AnyView(A2uiAvatar(node: $0)) },
    "AvatarGroup": { AnyView(A2uiAvatarGroup(node: $0)) },
    "Agenda": { AnyView(A2uiAgenda(node: $0)) },
    "Map": { AnyView(A2uiMap(node: $0)) },
]

/// Pure helpers of the Data group (port of Android `A2uiData.kt` helpers), unit-tested in `A2uiDataTablesTests`.
nonisolated enum A2uiDataMath {
    /// NaN gives `lo`.
    static func clamp(_ v: Double, _ lo: Double, _ hi: Double) -> Double { v.isNaN ? lo : min(max(v, lo), hi) }

    /// Per star 0 empty, 1 half, 2 full (the doubled value rounds half up).
    static func stars(_ value: Double) -> [Int] {
        let halves = Int((clamp(value, 0, 5) * 2 + 0.5).rounded(.down))
        return (0..<5).map { i in halves >= (i + 1) * 2 ? 2 : (halves == 2 * i + 1 ? 1 : 0) }
    }

    /// First letter or digit of each of the first two words, upper-cased; "?" if none.
    static func initials(_ name: String) -> String {
        let s = name.split(whereSeparator: \.isWhitespace).prefix(2)
            .compactMap { word in word.first { c in c.isLetter || c.isNumber } }
            .map { c in String(c).uppercased() }.joined()
        return s.isEmpty ? "?" : s
    }

    /// FNV-1a 32-bit over the UTF-16 units of the trimmed, lower-cased name, modulo 6 (the desktop/Android avatar colour).
    static func colorIndex(_ name: String) -> Int {
        var hash: UInt32 = 2_166_136_261
        for u in name.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().utf16 {
            hash = (hash ^ UInt32(u)) &* 16_777_619
        }
        return Int(hash % 6)
    }

    /// Timeline status synonyms -> done / active / pending / error / warning / default.
    static func status(_ raw: String) -> String {
        switch raw.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() {
        case "done", "complete", "completed", "success": "done"
        case "active", "current", "running", "in_progress": "active"
        case "pending", "upcoming", "todo": "pending"
        case "error", "failed", "failure": "error"
        case "warning": "warning"
        default: "default"
        }
    }

    /// KeyValueList columns: 1 below 600 pt, else `columns` clamped to 1...3 (default 1).
    static func keyValueColumns(width: CGFloat, requested: Int?) -> Int {
        width < 600 ? 1 : min(max(requested ?? 1, 1), 3)
    }

    /// Map coordinate text: 4 decimals at most, trailing zeros dropped.
    static func coord(_ d: Double) -> String {
        var s = String(format: "%.4f", d)
        while s.hasSuffix("0") { s.removeLast() }
        if s.hasSuffix(".") { s.removeLast() }
        return s == "-0" ? "0" : s
    }
}

/// Section title above a data block (StatGroup, KeyValueList, Timeline, Agenda, Map, DataTable, ComparisonTable); nothing when blank.
struct A2uiDataTitle: View {
    let text: String

    var body: some View {
        if !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            Text(verbatim: text).font(.subheadline.weight(.semibold)).accessibilityAddTraits(.isHeader)
        }
    }
}

/// ListItem: icon, label + description (+ children), trailing value.
struct A2uiListItem: View {
    let node: A2uiNode

    var body: some View {
        let description = node.string("description")
        let value = node.dataText(node.props["value"])
        HStack(alignment: .center, spacing: 12) {
            if node.has("icon") {
                Image(systemName: A2uiIcons.symbol(node.string("icon"))).foregroundStyle(DysonTheme.accent).frame(width: 20).accessibilityHidden(true)
            }
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: node.string("label"))
                if !description.isEmpty { Text(verbatim: description).font(.footnote).foregroundStyle(.secondary) }
                node.renderChildren()
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if !value.isEmpty { Text(verbatim: value).font(.subheadline).foregroundStyle(.secondary) }
        }
        .padding(.vertical, 6)
    }
}

/// One stat card; `item` is the Stat component itself or one StatGroup item. Tone wins over the trend colour.
struct A2uiStatCard: View {
    let node: A2uiNode
    let item: [String: JSONValue]

    var body: some View {
        let trend = node.str(item["trend"])
        let toneName = node.str(item["tone"])
        let tone: String? = toneName.isEmpty ? nil : toneName
        let delta = node.str(item["delta"])
        let caption = node.str(item["caption"])
        let trendColor = A2uiTone.color(tone, fallback: trend == "up" ? .green : trend == "down" ? .red : .secondary)
        let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)
        VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 6) {
                if item["icon"] != nil {
                    Image(systemName: A2uiIcons.symbol(node.str(item["icon"]))).font(.footnote).foregroundStyle(A2uiTone.color(tone))
                        .accessibilityHidden(true)
                }
                Text(verbatim: node.str(item["label"])).font(.footnote.weight(.medium)).foregroundStyle(.secondary)
            }
            Text(verbatim: node.dataText(item["value"])).font(.title2.weight(.semibold))
            if !delta.isEmpty || !trend.isEmpty {
                HStack(spacing: 2) {
                    Image(systemName: A2uiIcons.symbol(trend == "up" ? "arrow-up" : trend == "down" ? "arrow-down" : "minus"))
                        .font(.caption.weight(.bold)).accessibilityHidden(true)
                    Text(verbatim: delta).font(.footnote.weight(.medium))
                }
                .foregroundStyle(trendColor)
            }
            if !caption.isEmpty { Text(verbatim: caption).font(.footnote).foregroundStyle(.secondary) }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(uiColor: .secondarySystemBackground), in: shape)
        .overlay(shape.strokeBorder(Color(uiColor: .separator)))
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("a2ui:Stat.card")
    }
}

/// StatGroup: title, then up to 12 stat cards in auto-fit equal columns (at least 140 pt each: 2 side by side on a phone).
struct A2uiStatGroup: View {
    let node: A2uiNode

    var body: some View {
        let items = node.layoutObjects("items", max: 12)
        VStack(alignment: .leading, spacing: 6) {
            A2uiDataTitle(text: node.string("title"))
            A2uiGridLayout(columns: nil, minChildWidth: 140, gap: 8) {
                ForEach(items.indices, id: \.self) { i in A2uiStatCard(node: node, item: items[i]) }
            }
        }
    }
}

/// KeyValueList: label / value / hint pairs in `columns` (1...3) columns, 1 below 600 pt.
struct A2uiKeyValueList: View {
    let node: A2uiNode
    @State private var width: CGFloat = 0

    var body: some View {
        let items = node.layoutObjects("items", max: 100)
        let cols = A2uiDataMath.keyValueColumns(width: width, requested: node.literalInt("columns"))
        let rows = stride(from: 0, to: items.count, by: cols).map { Array(items[$0..<min($0 + cols, items.count)]) }
        VStack(alignment: .leading, spacing: 6) {
            A2uiDataTitle(text: node.string("title"))
            VStack(alignment: .leading, spacing: 8) {
                ForEach(rows.indices, id: \.self) { r in
                    HStack(alignment: .top, spacing: 12) {
                        ForEach(0..<cols, id: \.self) { c in
                            if c < rows[r].count { pair(rows[r][c]) } else { Color.clear.frame(maxWidth: .infinity, maxHeight: 0) }
                        }
                    }
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
        }
    }

    private func pair(_ o: [String: JSONValue]) -> some View {
        let hint = node.str(o["hint"])
        return VStack(alignment: .leading, spacing: 1) {
            Text(verbatim: node.str(o["label"])).font(.footnote.weight(.medium)).foregroundStyle(.secondary)
            Text(verbatim: node.dataText(o["value"])).font(.subheadline)
            if !hint.isEmpty { Text(verbatim: hint).font(.caption).foregroundStyle(.secondary) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .accessibilityElement(children: .combine)
    }
}

/// Progress: label + percent over a linear bar (`tone` colour), optional caption. Value clamped to 0...100.
struct A2uiProgressBar: View {
    let node: A2uiNode

    var body: some View {
        let v = A2uiDataMath.clamp(node.number("value") ?? 0, 0, 100)
        let tone = node.string("tone")
        let caption = node.string("caption")
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(verbatim: node.string("label")).font(.subheadline.weight(.medium))
                Spacer(minLength: 8)
                Text(verbatim: A2uiFormat.number(v, format: "percent")).font(.subheadline).monospacedDigit().foregroundStyle(.secondary)
            }
            ProgressView(value: v, total: 100).tint(A2uiTone.color(tone.isEmpty ? nil : tone)).accessibilityHidden(true)
            if !caption.isEmpty { Text(verbatim: caption).font(.footnote).foregroundStyle(.secondary) }
        }
        .accessibilityElement(children: .combine)
    }
}

/// RadialProgress: a 72 pt ring with `display` (else the percent) inside, optional label below.
struct A2uiRadialProgress: View {
    let node: A2uiNode

    var body: some View {
        let v = A2uiDataMath.clamp(node.number("value") ?? 0, 0, 100)
        let display = node.string("display")
        let text = display.isEmpty ? A2uiFormat.number(v, format: "percent") : display
        let label = node.string("label")
        let tone = node.string("tone")
        VStack(spacing: 4) {
            ZStack {
                Circle().stroke(Color(uiColor: .tertiarySystemFill), lineWidth: 6)
                Circle().trim(from: 0, to: CGFloat(v / 100))
                    .stroke(A2uiTone.color(tone.isEmpty ? nil : tone), style: StrokeStyle(lineWidth: 6, lineCap: .round))
                    .rotationEffect(.degrees(-90))
                Text(verbatim: text).font(.subheadline.weight(.semibold)).lineLimit(1).minimumScaleFactor(0.5).padding(8)
            }
            .frame(width: 72, height: 72)
            if !label.isEmpty { Text(verbatim: label).font(.footnote).foregroundStyle(.secondary) }
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text(verbatim: label.isEmpty ? text : label))
        .accessibilityValue(Text(verbatim: label.isEmpty ? "" : text))
    }
}

/// Rating: 5 star icons (full / leading half / empty) for `value` 0...5, the value, `(count)`, `label`. One VoiceOver element.
struct A2uiRating: View {
    let node: A2uiNode

    var body: some View {
        let v = A2uiDataMath.clamp(node.number("value") ?? 0, 0, 5)
        let text = A2uiFormat.number(v, format: nil)
        let count = node.number("count").flatMap { $0 >= 0 ? A2uiFormat.number($0, format: nil) : nil }
        let label = node.string("label")
        var spoken = [L("a2ui_rating", text)]
        if let count { spoken.append("(" + count + ")") }
        if !label.isEmpty { spoken.append(label) }
        return HStack(spacing: 2) {
            ForEach(Array(A2uiDataMath.stars(v).enumerated()), id: \.offset) { _, s in
                Image(systemName: s == 1 ? "star.leadinghalf.filled" : "star.fill")
                    .foregroundStyle(s == 0 ? Color(uiColor: .tertiaryLabel) : Color.orange)
            }
            Text(verbatim: text).font(.subheadline.weight(.medium)).padding(.leading, 4)
            if let count { Text(verbatim: "(\(count))").font(.footnote).foregroundStyle(.secondary) }
            if !label.isEmpty { Text(verbatim: label).font(.footnote).foregroundStyle(.secondary) }
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(Text(verbatim: spoken.joined(separator: ", ")))
        .accessibilityIdentifier("a2ui:Rating.stars")
    }
}
