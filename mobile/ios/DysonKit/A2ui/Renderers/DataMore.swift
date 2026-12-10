import SwiftUI

// Timeline, TagList, Avatar, AvatarGroup, Agenda, Map (registered in Data.swift).

/// Map without tiles: markers fitted equirectangular into a 240x140 box (port of `DysonA2uiMapPlot` / Android `MapPlot`); checked
/// against the `mapPlot` cases of `a2ui-chart-cases.json`.
nonisolated enum A2uiMapMath {
    static let width: Double = 240
    static let height: Double = 140
    private static let pad: Double = 14

    /// `markers` are (lat, lng); points are (x, y) in the 240x140 box, input order.
    static func plot(_ markers: [(Double, Double)]) -> [CGPoint] {
        guard !markers.isEmpty else { return [] }
        let lats = markers.map { $0.0 }, lngs = markers.map { $0.1 }
        let minLat = lats.min()!, maxLat = lats.max()!, minLng = lngs.min()!, maxLng = lngs.max()!
        // Degrees of longitude shrink with latitude; keep the aspect so the plot is not stretched.
        let scaleX = cos((minLat + maxLat) / 2 * .pi / 180)
        let spanX = max((maxLng - minLng) * scaleX, 1e-9)
        let spanY = max(maxLat - minLat, 1e-9)
        let scale = min((width - 2 * pad) / spanX, (height - 2 * pad) / spanY)
        let offX = (width - spanX * scale) / 2
        let offY = (height - spanY * scale) / 2
        return markers.map { m in
            CGPoint(x: maxLng == minLng ? width / 2 : offX + (m.1 - minLng) * scaleX * scale,
                    y: maxLat == minLat ? height / 2 : offY + (maxLat - m.0) * scale)
        }
    }

    /// Index of the plotted point nearest to `tap` (both in view points, `size` the canvas) within `radius`, else nil.
    static func hit(_ points: [CGPoint], tap: CGPoint, size: CGSize, radius: CGFloat = 32) -> Int? {
        let sx = size.width / CGFloat(width), sy = size.height / CGFloat(height)
        let d = points.map { p in
            let dx = p.x * sx - tap.x, dy = p.y * sy - tap.y
            return (dx * dx + dy * dy).squareRoot()
        }
        guard let best = d.indices.min(by: { d[$0] < d[$1] }), d[best] <= radius else { return nil }
        return best
    }
}

/// Timeline: a rail with one status dot per item (done green, active accent, error red, warning orange, pending hollow), the
/// title (with an optional icon glyph), time and description.
struct A2uiTimeline: View {
    let node: A2uiNode

    var body: some View {
        let items = node.layoutObjects("items", max: 100)
        VStack(alignment: .leading, spacing: 0) {
            A2uiDataTitle(text: node.string("title")).padding(.bottom, 6)
            ForEach(items.indices, id: \.self) { i in row(items[i], last: i == items.count - 1) }
        }
    }

    private func row(_ o: [String: JSONValue], last: Bool) -> some View {
        let status = A2uiDataMath.status(node.str(o["status"]))
        let color: Color = switch status {
        case "done": .green
        case "active": DysonTheme.accent
        case "error": .red
        case "warning": .orange
        default: Color(uiColor: .tertiaryLabel)
        }
        let r: CGFloat = status == "active" ? 6 : 5
        let time = node.str(o["time"]), description = node.str(o["description"])
        return HStack(alignment: .top, spacing: 8) {
            Color.clear.frame(width: 16, height: 1)
            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    if o["icon"] != nil {
                        Image(systemName: A2uiIcons.symbol(node.str(o["icon"]))).font(.footnote).foregroundStyle(color).accessibilityHidden(true)
                    }
                    Text(verbatim: node.str(o["title"])).fontWeight(.medium)
                }
                if !time.isEmpty { Text(verbatim: time).font(.caption).foregroundStyle(.secondary) }
                if !description.isEmpty { Text(verbatim: description).font(.footnote).foregroundStyle(.secondary) }
            }
            .padding(.bottom, last ? 0 : 12)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        // The rail is a background, so it spans exactly the row the text column makes.
        .background(alignment: .topLeading) {
            ZStack(alignment: .top) {
                if !last { Rectangle().fill(Color(uiColor: .separator)).frame(width: 2).padding(.top, 10).frame(maxHeight: .infinity) }
                Group {
                    if status == "pending" { Circle().strokeBorder(color, lineWidth: 2) } else { Circle().fill(color) }
                }
                .frame(width: r * 2, height: r * 2)
                .padding(.top, 10 - r)
            }
            .frame(width: 16)
            .frame(maxHeight: .infinity, alignment: .top)
            .accessibilityHidden(true)
        }
        .accessibilityElement(children: .combine)
    }
}

/// TagList: up to 50 tone-tinted pills, wrapping.
struct A2uiTagList: View {
    let node: A2uiNode

    var body: some View {
        let tone = node.string("tone")
        let base = A2uiTone.color(tone.isEmpty ? nil : tone, fallback: .secondary)
        let tags = Array(node.stringList("tags").prefix(50))
        A2uiWrapLayout(gap: 6) {
            ForEach(tags.indices, id: \.self) { i in
                Text(verbatim: tags[i])
                    .font(.footnote.weight(.medium))
                    .foregroundStyle(base)
                    .padding(.horizontal, 10)
                    .padding(.vertical, 4)
                    .background(Capsule().fill(base.opacity(0.16)))
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Initials circle (colour from the name hash), optional status dot and surface ring. Never loads an image.
struct A2uiAvatarCircle: View {
    let name: String
    let size: CGFloat
    var status: String?
    var ring = false

    private static let palette: [Color] = [DysonTheme.accent, .green, .orange, .red, .purple, .gray]

    var body: some View {
        Circle()
            .fill(Self.palette[A2uiDataMath.colorIndex(name)])
            .overlay { Text(verbatim: A2uiDataMath.initials(name)).font(.system(size: size * 0.38, weight: .semibold)).foregroundStyle(.white) }
            .overlay { if ring { Circle().strokeBorder(Color(uiColor: .systemBackground), lineWidth: 2) } }
            .frame(width: size, height: size)
            .overlay(alignment: .bottomTrailing) {
                if let status {
                    Circle()
                        .fill(status == "online" ? Color.green : status == "away" ? Color.orange : Color(uiColor: .systemGray))
                        .overlay(Circle().strokeBorder(Color(uiColor: .systemBackground), lineWidth: 1.5))
                        .frame(width: max(8, size / 4), height: max(8, size / 4))
                }
            }
            .accessibilityHidden(true)
    }
}

/// Avatar: circle (sm 28 / md 40 / lg 56 pt) + name and subtitle; the status is spoken after the name (agent text, verbatim).
struct A2uiAvatar: View {
    let node: A2uiNode

    var body: some View {
        let name = node.string("name"), subtitle = node.string("subtitle")
        let size: CGFloat = switch node.string("size") {
        case "sm": 28
        case "lg": 56
        default: 40
        }
        let status = ["online", "away", "offline"].contains(node.string("status")) ? node.string("status") : nil
        HStack(spacing: 10) {
            A2uiAvatarCircle(name: name, size: size, status: status)
            if !name.isEmpty || !subtitle.isEmpty {
                VStack(alignment: .leading, spacing: 1) {
                    if !name.isEmpty { Text(verbatim: name).font(.subheadline.weight(.medium)) }
                    if !subtitle.isEmpty { Text(verbatim: subtitle).font(.footnote).foregroundStyle(.secondary) }
                }
            }
        }
        .accessibilityElement(children: .combine)
        .accessibilityValue(Text(verbatim: status ?? ""))
    }
}

/// AvatarGroup: up to `max` (1...20, default 4) overlapping 32 pt circles, "+N" for the rest, label.
struct A2uiAvatarGroup: View {
    let node: A2uiNode

    var body: some View {
        let people = node.layoutObjects("people", max: 50).map { node.str($0["name"]) }
        let limit = min(max(node.literalInt("max") ?? 4, 1), 20)
        let shown = Array(people.prefix(limit))
        let label = node.string("label")
        var spoken = [shown.joined(separator: ", ")]
        if people.count > limit { spoken.append(L("a2ui_more", String(people.count - limit))) }
        if !label.isEmpty { spoken.append(label) }
        return HStack(spacing: 8) {
            HStack(spacing: -10) {
                ForEach(shown.indices, id: \.self) { i in A2uiAvatarCircle(name: shown[i], size: 32, ring: true) }
                if people.count > limit {
                    Text(verbatim: "+\(people.count - limit)")
                        .font(.caption2.weight(.semibold))
                        .frame(width: 32, height: 32)
                        .background(Circle().fill(Color(uiColor: .tertiarySystemFill)))
                        .overlay(Circle().strokeBorder(Color(uiColor: .systemBackground), lineWidth: 2))
                        .accessibilityHidden(true)
                }
            }
            if !label.isEmpty { Text(verbatim: label).font(.footnote).foregroundStyle(.secondary) }
        }
        .accessibilityElement(children: .combine)
        .accessibilityLabel(Text(verbatim: spoken.joined(separator: ", ")))
    }
}

/// Agenda: up to 31 days (label or date heading, date beside a label), each with up to 50 events (time column, title,
/// description, location).
struct A2uiAgenda: View {
    let node: A2uiNode

    var body: some View {
        let days = node.layoutObjects("days", max: 31)
        VStack(alignment: .leading, spacing: 10) {
            A2uiDataTitle(text: node.string("title"))
            ForEach(days.indices, id: \.self) { d in day(days[d]) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func day(_ o: [String: JSONValue]) -> some View {
        let label = node.str(o["label"])
        let date = A2uiFormat.date(node.str(o["date"]))
        let events = Array((node.valueOf(o["events"])?.array ?? []).compactMap(\.object).prefix(50))
        return VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .lastTextBaseline, spacing: 8) {
                Text(verbatim: label.isEmpty ? date : label).font(.subheadline.weight(.semibold)).foregroundStyle(DysonTheme.accent)
                if !label.isEmpty && !date.isEmpty { Text(verbatim: date).font(.caption).foregroundStyle(.secondary) }
            }
            .accessibilityElement(children: .combine)
            .accessibilityAddTraits(.isHeader)
            ForEach(events.indices, id: \.self) { i in event(events[i]) }
        }
    }

    private func event(_ e: [String: JSONValue]) -> some View {
        let description = node.str(e["description"]), location = node.str(e["location"])
        return HStack(alignment: .firstTextBaseline, spacing: 10) {
            Text(verbatim: node.str(e["time"])).font(.footnote.monospacedDigit()).foregroundStyle(.secondary).frame(minWidth: 56, alignment: .leading)
            VStack(alignment: .leading, spacing: 1) {
                Text(verbatim: node.str(e["title"])).font(.subheadline)
                if !description.isEmpty { Text(verbatim: description).font(.footnote).foregroundStyle(.secondary) }
                if !location.isEmpty { Text(verbatim: location).font(.caption).foregroundStyle(.secondary) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .accessibilityElement(children: .combine)
    }
}

/// Map: no tiles (desktop parity). Two or more markers draw a Canvas plot of their relative positions (optional `route`
/// polyline); a tap near a dot or a tap on a list row selects that marker (written to a bound `selected`, kept locally otherwise).
struct A2uiMap: View {
    let node: A2uiNode
    @State private var local: String?
    @State private var plotSize: CGSize = .zero

    private struct Marker {
        let label: String, lat: Double, lng: Double, category: String, description: String
    }

    var body: some View {
        let markers: [Marker] = node.layoutObjects("markers", max: 100).compactMap { o in
            guard let lat = node.num(o["lat"]), let lng = node.num(o["lng"]), (-90...90).contains(lat), (-180...180).contains(lng) else { return nil }
            return Marker(label: node.str(o["label"]), lat: lat, lng: lng, category: node.str(o["category"]), description: node.str(o["description"]))
        }
        let selected = local ?? node.string("selected")
        let points = A2uiMapMath.plot(markers.map { ($0.lat, $0.lng) })
        VStack(alignment: .leading, spacing: 6) {
            A2uiDataTitle(text: node.string("title"))
            if markers.isEmpty {
                Text(L("a2ui_map_no_places")).font(.subheadline).foregroundStyle(.secondary)
            } else {
                if markers.count >= 2 { plot(points, markers.map { $0.label == selected }) { select(markers[$0].label) } }
                VStack(alignment: .leading, spacing: 0) {
                    ForEach(markers.indices, id: \.self) { i in row(markers[i], on: markers[i].label == selected) }
                }
            }
        }
    }

    private func select(_ label: String) {
        local = label
        _ = node.write("selected", .string(label))
    }

    private func plot(_ points: [CGPoint], _ on: [Bool], tap: @escaping (Int) -> Void) -> some View {
        let route = node.bool("route")
        let accent = DysonTheme.accent
        return Canvas { ctx, size in
            let sx = size.width / CGFloat(A2uiMapMath.width), sy = size.height / CGFloat(A2uiMapMath.height)
            let scaled = points.map { CGPoint(x: $0.x * sx, y: $0.y * sy) }
            if route, let first = scaled.first {
                var line = Path()
                line.move(to: first)
                for p in scaled.dropFirst() { line.addLine(to: p) }
                ctx.stroke(line, with: .color(accent.opacity(0.6)), style: StrokeStyle(lineWidth: 2, lineCap: .round, lineJoin: .round))
            }
            for (i, p) in scaled.enumerated() {
                let r: CGFloat = on[i] ? 6 : 4
                ctx.fill(Path(ellipseIn: CGRect(x: p.x - r, y: p.y - r, width: r * 2, height: r * 2)), with: .color(on[i] ? .purple : accent))
            }
        }
        .aspectRatio(CGFloat(A2uiMapMath.width / A2uiMapMath.height), contentMode: .fit)
        .frame(maxWidth: 480)
        .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .onGeometryChange(for: CGSize.self) { $0.size } action: { plotSize = $0 }
        .contentShape(Rectangle())
        .onTapGesture { at in
            if let i = A2uiMapMath.hit(points, tap: at, size: plotSize) { tap(i) }
        }
        .accessibilityElement()
        .accessibilityLabel(L("a2ui_map_plot"))
        .accessibilityIdentifier("a2ui:Map.plot")
    }

    private func row(_ m: Marker, on: Bool) -> some View {
        let sub = [m.category, A2uiDataMath.coord(m.lat) + ", " + A2uiDataMath.coord(m.lng)].filter { !$0.isEmpty }.joined(separator: " · ")
        return Button { select(m.label) } label: {
            VStack(alignment: .leading, spacing: 1) {
                Text(verbatim: m.label).font(.subheadline.weight(on ? .semibold : .regular)).foregroundStyle(Color.primary)
                Text(verbatim: sub).font(.caption).foregroundStyle(.secondary)
                if !m.description.isEmpty { Text(verbatim: m.description).font(.footnote).foregroundStyle(.secondary) }
            }
            .padding(.horizontal, 8)
            .padding(.vertical, 6)
            .frame(maxWidth: .infinity, minHeight: 44, alignment: .leading)
            .background(on ? DysonTheme.accent.opacity(0.14) : Color.clear, in: RoundedRectangle(cornerRadius: 6, style: .continuous))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? .isSelected : [])
        .accessibilityIdentifier("a2ui:Map.marker")
    }
}
