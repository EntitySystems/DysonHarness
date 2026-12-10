import SwiftUI

/// One feed item: a turn's user bubbles, agent message and question card (S6.d4), or a pending send (S6.d5 / S6.d6).
struct FeedEntryRow: View {
    let entry: FeedEntry
    let model: ConversationModel
    /// The card that owns the primary action (`lowestVisibleOpenQuestion`), nil if none.
    let primaryQuestionId: String?

    var body: some View {
        switch entry {
        // ponytail: Slice B replaces these placeholders (interim, call, log header, chip) with the S6.d9 views.
        case .interim(_, _, let text):
            Text(text).font(.footnote).foregroundStyle(.secondary).frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 16)
        case .call(_, let c):
            Text("\(c.name) · \(ToolLog.statusLabel(c.status))").font(.caption).frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 16)
        case .logHeader(_, let count, _, _, _):
            Text("\(count)").font(.caption).foregroundStyle(.secondary).frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 16)
        case .chip(let c):
            Text(c.title ?? "#\(c.subagentId)").font(.caption).frame(maxWidth: .infinity, alignment: .leading).padding(.horizontal, 16)
        case .turn(let t), .tail(let t):
            VStack(spacing: 0) {
                ForEach(Array(t.bubbles.enumerated()), id: \.offset) { _, b in
                    UserBubble(text: b.text, imageCount: b.imageCount, images: b.images).region("S6.d2")
                }
                if t.agentText != nil || t.toolCalls > 0 {
                    AgentMessage(turn: t.turn, text: t.agentText, toolCalls: t.toolCalls)
                }
                if let q = t.question {
                    // Own container (hidden spacer + card) so S6.d4 does not replace the card's S7 identifier.
                    ZStack {
                        Color.clear.frame(width: 0, height: 0).accessibilityHidden(true)
                        QuestionCardView(
                            card: model.card(for: q), isPrimary: primaryQuestionId == q.id, submitting: model.submitting.contains(q.id),
                            hasError: model.questionErrors.contains(q.id)
                        ) { selected, custom in
                            Task { await model.submit(questionId: q.id, selected: selected, customText: custom) }
                        }
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 4)
                    .region("S6.d4")
                }
            }
        case .pending(let p):
            PendingBubble(send: p) { _ = model.composer.retry(p.clientMessageId) }
        }
    }
}
