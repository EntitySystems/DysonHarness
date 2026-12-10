import SwiftUI

/// Text group (23). Desktop: A2uiTextNode.razor / A2uiMediaNode.razor; Android: A2uiText.kt. Mobile limits: Text h1 is capped to the
/// phone type ladder (22 pt, as the chat's markdown h1); Code / CodeBlock / Math show their source in monospace (no highlighting, no
/// TeX); Markdown links are inert and images show their alt text; Link and VideoEmbed only fire funcs through `A2uiNode.openFunc`
/// (FuncRouter); VideoEmbed is a link card (no thumbnail); ImageGrid draws placeholders (nothing is fetched, as Android); ImageGallery
/// loads work-dir `@media` images and remote https images only after the consent tap. Media-ish views are in TextMedia.swift.
let textRenderers: [String: A2uiRenderer] = [
    "Text": { n in
        let variant = n.literal("variant")
        let heading = A2uiTextMath.isHeading(variant)
        return AnyView(
            Text(verbatim: n.string("text"))
                .font(.system(A2uiTextMath.textStyle(variant), weight: heading ? .semibold : .regular))
                .foregroundStyle(variant == "caption" ? Color.secondary : Color.primary)
                .accessibilityAddTraits(heading ? .isHeader : [])
        )
    },
    "Title": { n in
        AnyView(
            Text(verbatim: n.string("text"))
                .font(.system(A2uiTextMath.titleStyle(n.literal("size")), weight: .semibold))
                .accessibilityAddTraits(.isHeader)
        )
    },
    "Heading": { AnyView(A2uiHeading(node: $0)) },
    "Caption": { n in AnyView(Text(verbatim: n.string("text")).font(.footnote).foregroundStyle(.secondary)) },
    "Label": { n in AnyView(Text(verbatim: n.string("text")).font(.subheadline.weight(.medium))) },
    "Bold": { n in AnyView(Text(verbatim: n.string("text")).bold()) },
    "Italic": { n in AnyView(Text(verbatim: n.string("text")).italic()) },
    "Underline": { n in AnyView(Text(verbatim: n.string("text")).underline()) },
    "Strikethrough": { n in AnyView(Text(verbatim: n.string("text")).strikethrough()) },
    "ShimmerText": { n in AnyView(A2uiShimmerText(text: n.string("text"))) },
    "Badge": { AnyView(A2uiBadge(node: $0)) },
    "Blockquote": { AnyView(A2uiQuote(node: $0)) },
    "Quote": { AnyView(A2uiQuote(node: $0)) },
    "Code": { AnyView(A2uiCode(node: $0)) },
    "CodeBlock": { AnyView(A2uiCode(node: $0)) },
    "Kbd": { AnyView(A2uiKbd(node: $0)) },
    "Markdown": { n in
        let source = n.string("text").isEmpty ? n.string("content") : n.string("text")
        // Agent-authored: links never open (inert openURL) and images show their alt text (nothing is fetched).
        return AnyView(MarkdownText(text: A2uiTextMath.imagesAsAlt(source)).environment(\.openURL, OpenURLAction { _ in .handled }))
    },
    "Math": { AnyView(A2uiMath(node: $0)) },
    "Link": { n in
        let href = n.string("href")
        // A func the host router rejects (e.g. `open_file:../x`) renders disabled rather than live-but-inert.
        let fn = A2uiTextMath.safeFunc(href).flatMap { FuncRouter.route($0) == nil ? nil : $0 }
        let text = n.string("text").isEmpty ? href : n.string("text")
        return AnyView(
            Button { if let fn { n.openFunc(fn) } } label: { Text(verbatim: text).underline() }
                .buttonStyle(.borderless)
                .disabled(fn == nil)
        )
    },
    "Tooltip": { AnyView(A2uiTooltip(node: $0)) },
    "VideoEmbed": { AnyView(A2uiVideoCard(node: $0)) },
    "ImageGrid": { AnyView(A2uiImageGrid(node: $0)) },
    "ImageGallery": { AnyView(A2uiImageGallery(node: $0)) },
]

/// Pure helpers of the Text group (type ladder, safe funcs, hosts, gallery stepping).
nonisolated enum A2uiTextMath {
    /// Text `variant` on the phone ladder: h1 22 pt, h2 20, h3 17 semibold, h4/h5 15, caption 12, else body.
    static func textStyle(_ variant: String?) -> Font.TextStyle {
        switch variant {
        case "h1": .title2
        case "h2": .title3
        case "h3": .headline
        case "h4", "h5": .subheadline
        case "caption": .caption
        default: .body
        }
    }

    static func isHeading(_ variant: String?) -> Bool { ["h1", "h2", "h3", "h4"].contains(variant ?? "") }

    /// Title `size`: xl and up -> title3, xs/sm -> subheadline, else headline.
    static func titleStyle(_ size: String?) -> Font.TextStyle {
        switch size {
        case "xl", "2xl", "3xl": .title3
        case "xs", "sm": .subheadline
        default: .headline
        }
    }

    /// Heading `level` "1".."4" (default 2).
    static func headingStyle(_ level: String) -> Font.TextStyle {
        switch level {
        case "1": .title2
        case "3": .headline
        case "4": .subheadline
        default: .title3
        }
    }

    static let funcPrefixes = ["open_url:", "open_plan:", "open_scratch:", "open_file:", "open_folder:"]

    static func isHttpUrl(_ s: String) -> Bool {
        let t = s.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        return t.hasPrefix("http://") || t.hasPrefix("https://")
    }

    /// The func an agent href may fire: a reserved built-in func (open_url only for http/https), or a raw http(s) URL as
    /// `open_url:`. Else nil (`javascript:`, `mailto:` ...). The host's FuncRouter re-validates.
    static func safeFunc(_ href: String) -> String? {
        let h = href.trimmingCharacters(in: .whitespacesAndNewlines)
        if h.hasPrefix("open_url:") { return isHttpUrl(String(h.dropFirst("open_url:".count))) ? h : nil }
        if funcPrefixes.contains(where: { h.hasPrefix($0) }) { return h }
        return isHttpUrl(h) ? "open_url:" + h : nil
    }

    /// Lower-case host without "www." ("" when none); parsed only through FuncRouter.
    static func host(_ url: String) -> String {
        guard case .openUrl(let u)? = FuncRouter.route("open_url:" + url), let h = u.host()?.lowercased() else { return "" }
        return h.hasPrefix("www.") ? String(h.dropFirst(4)) : h
    }

    static func fileName(_ path: String) -> String {
        String(path.split(whereSeparator: { $0 == "/" || $0 == "\\" }).last ?? "")
    }

    /// Markdown images `![alt](src)` -> `alt`.
    static func imagesAsAlt(_ s: String) -> String {
        guard let re = try? NSRegularExpression(pattern: #"!\[([^\]]*)\]\([^)]*\)"#) else { return s }
        return re.stringByReplacingMatches(in: s, range: NSRange(s.startIndex..., in: s), withTemplate: "$1")
    }

    /// Next gallery slide: clamped inline, wrapped when `wrap` (port of `DysonA2uiImageGallery.Step`).
    static func galleryStep(_ index: Int, _ delta: Int, count: Int, wrap: Bool) -> Int {
        guard count > 0 else { return 0 }
        let next = index + delta
        return wrap ? ((next % count) + count) % count : min(max(next, 0), count - 1)
    }

    /// One gallery slide from a string item (url or path) or an object's resolved fields (exactly one of url / path).
    static func galleryItem(string: String?, fields: [String: String]) -> A2uiGalleryItem {
        let f = { (k: String) in (fields[k] ?? "").trimmingCharacters(in: .whitespacesAndNewlines) }
        var raw = string?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        if string == nil {
            let u = f("url"), p = f("path")
            raw = u.isEmpty == p.isEmpty ? "" : (u.isEmpty ? p : u)
        }
        let title = (fields["title"] ?? "").split(whereSeparator: \.isWhitespace).joined(separator: " ")
        let fallback = isHttpUrl(raw) ? host(raw) : fileName(raw)
        let name = [f("alt"), f("description"), title].first { !$0.isEmpty } ?? fallback
        return A2uiGalleryItem(raw: raw, name: name, title: title, caption: f("caption"))
    }
}

/// One ImageGallery slide: `raw` url or work-relative path ("" = invalid item), `name` the alt text, `title` the band text.
nonisolated struct A2uiGalleryItem: Equatable, Sendable {
    let raw: String
    let name: String
    let title: String
    let caption: String
    var isUrl: Bool { A2uiTextMath.isHttpUrl(raw) }
}

struct A2uiHeading: View {
    let node: A2uiNode

    var body: some View {
        let eyebrow = node.string("eyebrow"), subtitle = node.string("subtitle")
        VStack(alignment: .leading, spacing: 2) {
            if !eyebrow.isEmpty { Text(verbatim: eyebrow).font(.caption.weight(.semibold)).foregroundStyle(DysonTheme.accent) }
            Text(verbatim: node.string("text")).font(.system(A2uiTextMath.headingStyle(node.string("level")), weight: .semibold))
            if !subtitle.isEmpty { Text(verbatim: subtitle).font(.subheadline).foregroundStyle(.secondary) }
        }
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.isHeader)
    }
}

/// A gradient sweeping across the text; plain secondary text under Reduce Motion.
struct A2uiShimmerText: View {
    let text: String
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        if reduceMotion {
            Text(verbatim: text).foregroundStyle(.secondary)
        } else {
            TimelineView(.animation) { ctx in
                let t = ctx.date.timeIntervalSinceReferenceDate.truncatingRemainder(dividingBy: 1.6) / 1.6
                Text(verbatim: text).foregroundStyle(LinearGradient(
                    colors: [.secondary, .primary, .secondary],
                    startPoint: UnitPoint(x: t * 3 - 1.5, y: 0.5), endPoint: UnitPoint(x: t * 3 - 0.5, y: 0.5)
                ))
            }
        }
    }
}

/// Pill: `variant` soft (default) / solid / outline, `color` tone, `size` sm / md / lg.
struct A2uiBadge: View {
    let node: A2uiNode

    var body: some View {
        let tone = A2uiTone.color(node.literal("color"), fallback: .secondary)
        let variant = node.literal("variant")
        let size = node.literal("size")
        let font: Font = size == "sm" ? .caption2 : size == "lg" ? .subheadline : .caption
        let pad: CGFloat = size == "sm" ? 6 : size == "lg" ? 12 : 8
        let text = node.string("text").isEmpty ? node.string("label") : node.string("text")
        Text(verbatim: text)
            .font(font.weight(.medium))
            .lineLimit(1)
            .padding(.horizontal, pad)
            .padding(.vertical, 2)
            .foregroundStyle(variant == "solid" ? Color.white : tone)
            .background(Capsule().fill(variant == "solid" ? tone : variant == "outline" ? Color.clear : tone.opacity(0.18)))
            .overlay(Capsule().stroke(variant == "outline" ? tone : Color.clear, lineWidth: 1))
    }
}

/// Blockquote / Quote: a bar, the italic text, then "author · source · ...".
struct A2uiQuote: View {
    let node: A2uiNode

    var body: some View {
        let by = ["author", "source", "attribution", "cite"].map { node.string($0) }
            .filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }.joined(separator: " · ")
        HStack(alignment: .top, spacing: 12) {
            RoundedRectangle(cornerRadius: 1.5).fill(Color.secondary.opacity(0.5)).frame(width: 3)
            VStack(alignment: .leading, spacing: 4) {
                Text(verbatim: node.string("text")).italic()
                if !by.isEmpty { Text(verbatim: by).font(.footnote).foregroundStyle(.secondary) }
            }
        }
        .fixedSize(horizontal: false, vertical: true)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Code / CodeBlock: monospace source, horizontal scroll, selectable. ponytail: no syntax highlighting.
struct A2uiCode: View {
    let node: A2uiNode

    var body: some View {
        let code = node.string("code").isEmpty ? node.string("text") : node.string("code")
        let header = [node.string("title"), node.string("language")].filter { !$0.trimmingCharacters(in: .whitespaces).isEmpty }
            .joined(separator: " · ")
        VStack(alignment: .leading, spacing: 6) {
            if !header.isEmpty { Text(verbatim: header).font(.caption).foregroundStyle(.secondary) }
            ScrollView(.horizontal, showsIndicators: false) {
                Text(verbatim: code).font(.system(.footnote, design: .monospaced)).textSelection(.enabled).fixedSize()
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
    }
}

/// Math: the TeX source in monospace (no typesetting); `display` centres it.
struct A2uiMath: View {
    let node: A2uiNode

    var body: some View {
        let tex = node.string("tex").isEmpty ? node.string("text") : node.string("tex")
        let display = node.bool("display")
        VStack(alignment: .leading, spacing: 2) {
            Text(verbatim: "TeX").font(.caption2).foregroundStyle(.secondary).accessibilityHidden(true)
            ScrollView(.horizontal, showsIndicators: false) {
                Text(verbatim: tex).font(.system(.callout, design: .monospaced)).fixedSize()
            }
            .frame(maxWidth: .infinity, alignment: display ? .center : .leading)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Kbd: optional label, then up to 8 keycaps joined by "+", wrapping.
struct A2uiKbd: View {
    let node: A2uiNode

    var body: some View {
        let keys = Array(node.stringList("keys").prefix(8))
        let label = node.string("label")
        VStack(alignment: .leading, spacing: 4) {
            if !label.isEmpty { Text(verbatim: label).font(.caption).foregroundStyle(.secondary) }
            A2uiWrapLayout(gap: 4) {
                ForEach(Array(keys.enumerated()), id: \.offset) { i, key in
                    HStack(spacing: 4) {
                        if i > 0 { Text(verbatim: "+").font(.caption) }
                        Text(verbatim: key)
                            .font(.system(.caption, design: .monospaced))
                            .padding(.horizontal, 8)
                            .padding(.vertical, 2)
                            .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 6))
                            .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.secondary.opacity(0.4)))
                    }
                }
            }
        }
        .accessibilityElement(children: .combine)
    }
}
