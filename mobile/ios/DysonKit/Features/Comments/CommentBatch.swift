import Foundation

/// What a comment batch is about: one plan's body (S10.f) or the Meta chat bubbles (S6). Each target has its own independent batch.
nonisolated enum CommentTarget: Hashable, Sendable {
    case plan(Int)
    case session
}

/// One pending comment: the quoted `excerpt` (already folded and capped) and the trimmed comment `text`. Session comments also carry
/// the bubble's `turnId` and whether the bubble is the Meta Agent's (`fromAgent`); plan comments leave both default.
nonisolated struct CommentItem: Equatable, Sendable, Identifiable {
    var id: String
    var excerpt: String
    var text: String
    var turnId: String?
    var fromAgent = false
}

/// The open comment editor: the `quote` it is about, the `text` typed so far, and `editingId` when it edits a pending item.
nonisolated struct CommentEditor: Equatable, Sendable {
    var quote: String
    var text = ""
    var editingId: String?
    var turnId: String?
    var fromAgent = false
}

nonisolated enum CommentBatch {
    /// The batch as it would be after Add / Save for `editor`: replaces the item being edited, else appends.
    static func with(_ items: [CommentItem], editor: CommentEditor, newId: String = "") -> [CommentItem] {
        let item = CommentItem(
            id: editor.editingId ?? newId, excerpt: editor.quote, text: editor.text.trimmingCharacters(in: .whitespacesAndNewlines),
            turnId: editor.turnId, fromAgent: editor.fromAgent)
        if let editing = editor.editingId, items.contains(where: { $0.id == editing }) {
            return items.map { $0.id == editing ? item : $0 }
        }
        return items + [item]
    }

    /// True when the batched message with `editor` applied would pass the SendPrompt limit (UTF-16 units).
    static func tooLong(
        _ target: CommentTarget, planTitle: String?, sessionId: String, items: [CommentItem], editor: CommentEditor
    ) -> Bool {
        let next = with(items, editor: editor)
        return message(target, planTitle: planTitle, sessionId: sessionId, items: next).utf16.count > ComposerModel.maxMessageChars
    }

    static func message(_ target: CommentTarget, planTitle: String?, sessionId: String, items: [CommentItem]) -> String {
        switch target {
        case .plan(let id): CommentFormatter.planMessage(planId: id, title: planTitle, items: items)
        case .session: CommentFormatter.sessionMessage(sessionId: sessionId, items: items)
        }
    }
}
