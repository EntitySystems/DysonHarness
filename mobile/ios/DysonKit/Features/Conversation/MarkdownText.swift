import SwiftUI

/// One block of the small markdown subset the agent text uses.
enum MarkdownBlock: Equatable {
    case heading(level: Int, text: String)
    case paragraph(String)
    /// A `-` / `*` / `+` bullet (marker "•") or an ordered item (marker "1.").
    case item(marker: String, text: String)
    case code(String)
}

/// Agent messages and question prompts: paragraphs, `#` headings, `-` / `1.` lists and fenced code blocks, with inline syntax
/// (bold, italic, `code`, links) through `AttributedString`. ponytail: no tables, quotes or nested lists; swap in a block parser
/// if the desktop starts sending them.
struct MarkdownText: View {
    let text: String

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            ForEach(Array(Self.blocks(text).enumerated()), id: \.offset) { _, block in
                view(block)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder private func view(_ block: MarkdownBlock) -> some View {
        switch block {
        case .heading(let level, let t):
            Text(Self.inline(t))
                .font(Self.headingFont(level))
                .accessibilityAddTraits(.isHeader)
        case .paragraph(let t):
            Text(Self.inline(t))
        case .item(let marker, let t):
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(marker).accessibilityHidden(marker == "•")
                Text(Self.inline(t))
            }
        case .code(let code):
            ScrollView(.horizontal, showsIndicators: false) {
                Text(verbatim: code)
                    .font(.system(.callout, design: .monospaced))
                    .padding(10)
            }
            .background(Color(.tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8))
        }
    }

    /// Dynamic Type styles, 22 / 20 / 17 pt semibold at the default size: an h3 (and deeper) is never smaller than the 17 pt body.
    private static func headingFont(_ level: Int) -> Font {
        switch level {
        case 1: .title2.weight(.semibold)
        case 2: .title3.weight(.semibold)
        default: .headline
        }
    }

    /// Link schemes that stay tappable (LAYOUT S13, as Android); any other link (mailto:, javascript:, file:, app schemes)
    /// renders as plain text.
    static let linkSchemes: Set<String> = ["http", "https"]

    /// Splits `text` into blocks: blank lines end paragraphs; ``` fences open and close code blocks (an open fence runs to the end).
    static func blocks(_ text: String) -> [MarkdownBlock] {
        var out: [MarkdownBlock] = []
        var para: [String] = []
        var code: [String]?
        func flush() {
            if !para.isEmpty { out.append(.paragraph(para.joined(separator: "\n"))) }
            para = []
        }
        for raw in text.components(separatedBy: "\n") {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if var lines = code {
                if line.hasPrefix("```") {
                    out.append(.code(lines.joined(separator: "\n")))
                    code = nil
                } else {
                    lines.append(raw)
                    code = lines
                }
                continue
            }
            if line.hasPrefix("```") { flush(); code = []; continue }
            if line.isEmpty { flush(); continue }
            if let b = heading(line) ?? item(line) { flush(); out.append(b); continue }
            para.append(line)
        }
        if let code { out.append(.code(code.joined(separator: "\n"))) }
        flush()
        return out
    }

    private static func heading(_ line: String) -> MarkdownBlock? {
        let hashes = line.prefix { $0 == "#" }.count
        guard (1...6).contains(hashes), line.dropFirst(hashes).first == " " else { return nil }
        return .heading(level: hashes, text: String(line.dropFirst(hashes + 1)))
    }

    private static func item(_ line: String) -> MarkdownBlock? {
        for m in ["- ", "* ", "+ "] where line.hasPrefix(m) { return .item(marker: "•", text: String(line.dropFirst(2))) }
        let digits = line.prefix { $0.isASCII && $0.isNumber }
        guard !digits.isEmpty, digits.count <= 3 else { return nil }
        let rest = line.dropFirst(digits.count)
        guard rest.hasPrefix(". ") || rest.hasPrefix(") ") else { return nil }
        return .item(marker: String(digits) + ".", text: String(rest.dropFirst(2)))
    }

    /// Inline markdown; code spans get zero-width break points after `_`, `/` and `,` so long identifiers and paths wrap
    /// instead of overflowing the line.
    static func inline(_ s: String) -> AttributedString {
        let parsed = (try? AttributedString(markdown: s, options: .init(interpretedSyntax: .inlineOnlyPreservingWhitespace)))
            ?? AttributedString(s)
        var out = AttributedString()
        for run in parsed.runs {
            guard run.inlinePresentationIntent?.contains(.code) == true else {
                var part = AttributedString(parsed[run.range])
                if let link = run.link, !linkSchemes.contains(link.scheme?.lowercased() ?? "") { part.link = nil }
                out.append(part)
                continue
            }
            let wrapped = String(parsed[run.range].characters).reduce(into: "") { r, c in
                r.append(c)
                if c == "_" || c == "/" || c == "," { r.append("\u{200B}") }
            }
            var code = AttributedString(wrapped)
            code.mergeAttributes(run.attributes)
            if let link = run.link, !linkSchemes.contains(link.scheme?.lowercased() ?? "") { code.link = nil }
            out.append(code)
        }
        return out
    }
}
