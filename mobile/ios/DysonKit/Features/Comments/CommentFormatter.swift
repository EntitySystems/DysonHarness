import Foundation

/// The comment messages, byte-exact with the desktop (LF endings). Drift judges: contract-fixtures plan-comment-message.json and
/// session-comment-message.json (CommentFormatterTests).
nonisolated enum CommentFormatter {
    static let excerptMaxLength = 120

    /// Port of DysonFileManager.SanitizeSlug: lower-case, ASCII letters and digits kept, ' ' '-' '_' '.' become one '-' (never
    /// leading or doubled), everything else dropped, trailing '-' trimmed, empty -> "plan".
    /// ponytail: Unicode lower-casing can differ from .NET ToLowerInvariant for exotic titles; only the slug in the heading would
    /// differ, the plan id still parses. Upgrade path: a fixture case per offending character.
    static func slug(_ title: String?) -> String {
        guard let title, !title.isBlank else { return "plan" }
        var out = ""
        var lastDash = false
        // Unicode scalars, not Characters: "e" + a combining mark keeps the "e", like the desktop's char loop.
        for ch in title.trimmingCharacters(in: .whitespacesAndNewlines).lowercased().unicodeScalars {
            let a = ch.value
            if (a >= 97 && a <= 122) || (a >= 48 && a <= 57) {
                out.unicodeScalars.append(ch)
                lastDash = false
            } else if ch == " " || ch == "-" || ch == "_" || ch == "." {
                if out.isEmpty || lastDash { continue }
                out.append("-")
                lastDash = true
            }
        }
        while out.hasSuffix("-") { out.removeLast() }
        return out.isEmpty ? "plan" : out
    }

    /// Port of DysonFileViewerComments.FormatExcerpt: trim, CRLF -> LF, LF -> space, first 120 UTF-16 units.
    static func excerpt(_ selection: String) -> String {
        selection.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "\r\n", with: "\n").replacingOccurrences(of: "\n", with: " ")
            .prefixUTF16(excerptMaxLength)
    }

    static func planMessage(planId: Int, title: String?, items: [CommentItem]) -> String {
        var s = "# Plan comments on `metaplan:\(planId)/\(slug(title)).md`\n"
        s += "\nPlan \(planId) can be edited in place with EditMetaPlan (ReadMetaPlan first for the exact text). "
        s += "Apply small fixes yourself; relay substantive revisions to the authoring drone. Do not ask for a new plan.\n"
        for (i, item) in items.enumerated() {
            if i > 0 { s += "\n---\n" }
            s += "\n**On:** \(item.excerpt)\n\n\(item.text)\n"
        }
        return s
    }

    private static let sessionNote =
        "Each comment quotes a message from this Meta chat. Turn is that message's turn id: for the user's messages "
        + "it matches a [turnId=…] header in your history; for your own posts it matches the turnId returned by the tool call that posted it."

    /// `sessionId` is the Meta root id (lowercase D GUID).
    static func sessionMessage(sessionId: String, items: [CommentItem]) -> String {
        var s = "# Session comments on `metasession:\(sessionId)`\n\n\(sessionNote)\n"
        for (i, item) in items.enumerated() {
            if i > 0 { s += "\n---\n" }
            s += "\n**Turn:** `\(item.turnId ?? "")` · \(item.fromAgent ? "Meta Agent" : "user")\n"
            s += "\n**On:** \(item.excerpt)\n\n\(item.text)\n"
        }
        return s
    }
}
