import Foundation

/// One user bubble of a turn: the instruction (with its image chip) or one injected comment.
nonisolated struct FeedBubble: Equatable, Sendable {
    var text: String
    var imageCount: Int
    var images: [TurnImageDto]
    var isComment: Bool
}

/// What one turn shows: user bubbles, the agent message, the question card and (classic sessions) the tool-count chip.
nonisolated struct FeedTurn: Equatable, Sendable {
    var turn: TurnDto
    var bubbles: [FeedBubble]
    /// `assistantText` (markdown decision is the view's: `kind`); nil when blank or hidden.
    var agentText: String?
    var question: QuestionDto?
    /// `conv_tool_calls` chip count; 0 = no chip.
    var toolCalls: Int
}

/// One item of the feed. `id` is stable (Android keys): `t-<turnId>`, `p-<clientMessageId>`. Parts 3-6 add kinds
/// (`a-` tail, `agent:`, `i-`, `c-`, `h-`).
nonisolated enum FeedEntry: Equatable, Sendable, Identifiable {
    case turn(FeedTurn)
    case pending(PendingSend)
    /// S6.d10: the message actions of a Meta turn, right under it (`x-<turnId>`).
    case actions(turnId: String, actions: [ActionDto])

    var id: String {
        switch self {
        case .turn(let t): "t-" + t.turn.id
        case .pending(let p): "p-" + p.clientMessageId
        case .actions(let id, _): "x-" + id
        }
    }
}

nonisolated enum Feed {
    /// Hidden DisplayInfo text (the voice summary of a Meta turn).
    static let spokenPrefix = "[spoken] "

    /// The feed in order: turns that make a bubble (an empty turn renders nothing), then the pending sends.
    static func entries(turns: [TurnDto], pending: [PendingSend], isMetaRoot: Bool) -> [FeedEntry] {
        var out: [FeedEntry] = []
        for t in turns {
            var bubbles: [FeedBubble] = []
            if !(t.instruction ?? "").isBlank || t.imageCount > 0 {
                bubbles.append(FeedBubble(text: t.instruction ?? "", imageCount: t.imageCount, images: t.images, isComment: false))
            }
            if isMetaRoot {
                for c in t.comments where !c.isBlank { bubbles.append(FeedBubble(text: c, imageCount: 0, images: [], isComment: true)) }
            }
            var agent = t.assistantText
            if let a = agent, a.isBlank || a.hasPrefix(spokenPrefix) { agent = nil }
            let chip = !isMetaRoot ? t.toolCallCount : 0
            let acts = isMetaRoot ? t.actions : []
            if !(bubbles.isEmpty && agent == nil && t.question == nil && chip == 0) {
                out.append(.turn(FeedTurn(turn: t, bubbles: bubbles, agentText: agent, question: t.question, toolCalls: chip)))
            }
            if !acts.isEmpty { out.append(.actions(turnId: t.id, actions: acts)) }
        }
        return out + pending.map { .pending($0) }
    }
}

nonisolated extension String {
    var isBlank: Bool { allSatisfy(\.isWhitespace) }
}

nonisolated extension QuestionDto {
    var isOpen: Bool { answer == nil }
}

/// The lowest open (unanswered, not submitting) question card among the visible feed items, by question id; nil if none.
/// The primary-action rule: only that card's Submit is the prominent button (and the composer Send is demoted meanwhile).
nonisolated func lowestVisibleOpenQuestion(visibleIds: [String], turns: [TurnDto], submitting: Set<String>) -> String? {
    var byKey: [String: String] = [:]
    for t in turns {
        if let q = t.question, q.isOpen, !submitting.contains(q.id) { byKey["t-" + t.id] = q.id }
    }
    return visibleIds.compactMap { byKey[$0] }.last
}
