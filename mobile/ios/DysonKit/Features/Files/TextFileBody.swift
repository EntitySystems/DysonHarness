import SwiftUI

/// S13.b text: lines with a line-number gutter (width from the larger of `lineCount` and the lines held), monospaced, one shared
/// horizontal scroll, selectable text. No syntax highlighting.
struct TextFileBody: View {
    let lines: [String]
    let digits: Int
    let truncated: Bool

    init(text: String, lineCount: Int?, truncated: Bool) {
        var l = text.components(separatedBy: "\n").map { $0.hasSuffix("\r") ? String($0.dropLast()) : $0 }
        if l.count > 1, l.last?.isEmpty == true { l.removeLast() }
        lines = l
        digits = String(max(lineCount ?? 0, l.count)).count
        self.truncated = truncated
    }

    var body: some View {
        VStack(spacing: 0) {
            if truncated { TruncatedBanner() }
            ScrollView([.vertical, .horizontal]) {
                LazyVStack(alignment: .leading, spacing: 0) {
                    ForEach(lines.indices, id: \.self) { i in
                        HStack(alignment: .firstTextBaseline, spacing: 12) {
                            Text(verbatim: gutter(i + 1))
                                .foregroundStyle(.secondary)
                                .accessibilityHidden(true)
                            Text(verbatim: lines[i].isEmpty ? " " : lines[i])
                                .fixedSize(horizontal: true, vertical: false)
                                .textSelection(.enabled)
                        }
                    }
                }
                .font(.system(.footnote, design: .monospaced))
                .padding(8)
            }
        }
        .region("S13.text")
    }

    private func gutter(_ n: Int) -> String {
        let s = String(n)
        return String(repeating: " ", count: max(0, digits - s.count)) + s
    }
}

/// `file_truncated` with the PC icon: the rest of the file is only on the PC.
struct TruncatedBanner: View {
    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "desktopcomputer").accessibilityHidden(true)
            Text(L("file_truncated")).font(.footnote)
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 8)
        .background(Color(.secondarySystemBackground))
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("S13.truncated")
    }
}
