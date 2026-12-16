import SwiftUI

/// S10.g: the open questions, oldest first. A row tap opens its answer card (one at a time) with Show in chat.
struct QuestionsTab: View {
    /// The collapsed preview parses at most this much of the (full, uncapped) message.
    static let previewChars = 400

    let panel: MetaPanelModel
    let rows: [PendingQuestionDto]

    var body: some View {
        ScrollView {
            LazyVStack(spacing: 10) {
                ForEach(rows, id: \.question.id) { r in row(r) }
            }
            .padding(12)
        }
        .region("S10.g")
    }

    private func row(_ r: PendingQuestionDto) -> some View {
        let open = panel.expandedQuestion == r.question.id
        return VStack(alignment: .leading, spacing: 10) {
            Button { panel.toggleQuestion(r.question.id) } label: {
                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "questionmark.bubble").foregroundStyle(DysonTheme.accent).accessibilityHidden(true)
                    VStack(alignment: .leading, spacing: 4) {
                        Text(MarkdownText.inline(r.question.question)).font(.subheadline.weight(.semibold)).lineLimit(2)
                        // Collapsed: a 2-line preview (inline markdown, so no raw `**`); expanded: the full message below.
                        if !open && !r.message.isBlank {
                            Text(MarkdownText.inline(String(r.message.prefix(Self.previewChars))))
                                .font(.caption).foregroundStyle(.secondary).lineLimit(2)
                        }
                        if let t = relativeTime(r.postedUtc) { Text(t).font(.caption2).foregroundStyle(.tertiary) }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    Image(systemName: open ? "chevron.up" : "chevron.down").font(.footnote).foregroundStyle(.secondary)
                        .accessibilityHidden(true)
                }
                .frame(minHeight: 44)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .accessibilityElement(children: .combine)
            .accessibilityValue(L(open ? "meta_panel_state_open" : "meta_panel_state_closed"))
            .accessibilityIdentifier("S10.g.row")
            if open {
                if !r.message.isBlank && r.message != r.question.question {
                    MarkdownText(text: r.message).font(.callout).textSelection(.enabled).accessibilityIdentifier("S10.g.message")
                }
                QuestionCardView(
                    card: panel.card(for: r), isPrimary: true, submitting: panel.questionSubmitting.contains(r.question.id),
                    hasError: panel.questionErrors.contains(r.question.id)
                ) { selected, custom in
                    panel.answerQuestion(r.question.id, selected: selected, customText: custom)
                }
                Button { panel.showQuestionInChat(r.turnId) } label: {
                    Label(L("meta_question_show_in_chat"), systemImage: "text.bubble").frame(minHeight: 44)
                }
                .accessibilityIdentifier("S10.g.chat")
            }
        }
        .padding(12)
        .background(Color(.secondarySystemBackground), in: RoundedRectangle(cornerRadius: 14))
    }
}
