import SwiftUI

/// S7 question card: label, markdown question, then the choices, the custom answer and Submit while open, or the read-only answer
/// (S7.f) once answered. Submit is the prominent button only when `isPrimary` (the lowest open card on screen).
struct QuestionCardView: View {
    let card: QuestionCardModel
    let isPrimary: Bool
    let submitting: Bool
    let hasError: Bool
    /// False in a read-only agent log (F32): the open card is shown but cannot be answered from there.
    var interactive: Bool = true
    let onSubmit: ([String], String?) -> Void

    /// S7.d focus. Dropped before Submit and whenever the card locks: a vertical TextField that stays first responder while
    /// it is disabled (its binding then rejects every write) and removed from the list can hang the main thread.
    @FocusState private var customFocused: Bool

    private var q: QuestionDto { card.question }
    private var locked: Bool { card.locked || submitting || !interactive }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(L("question_label"))
                .font(.subheadline.weight(.semibold))
                .foregroundStyle(DysonTheme.accent)
                .accessibilityIdentifier("S7.a")
            MarkdownText(text: q.question).region("S7.b")
            if let answer = card.answer { answered(answer) } else { open }
        }
        .padding(16)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color(.secondarySystemBackground), in: RoundedRectangle(cornerRadius: 16))
        .region("S7")
        .onChange(of: locked) { _, now in if now { customFocused = false } }
        // Collapsing the row or a push removing it (answered elsewhere, withdrawn) takes the field away too.
        .onDisappear { customFocused = false }
    }

    private func icon(_ chosen: Bool) -> String {
        q.multiSelect ? (chosen ? "checkmark.square.fill" : "square") : (chosen ? "largecircle.fill.circle" : "circle")
    }

    // MARK: Answered (S7.f)

    private func answered(_ a: QuestionAnswerDto) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(L("question_answered")).font(.caption.weight(.semibold)).foregroundStyle(.secondary)
            ForEach(q.choices, id: \.self) { c in
                let chosen = a.selected.contains(c)
                HStack(spacing: 10) {
                    Image(systemName: icon(chosen)).accessibilityHidden(true)
                    Text(c).fontWeight(chosen ? .semibold : .regular)
                }
                .foregroundStyle(chosen ? Color.primary : Color.secondary)
                .frame(minHeight: 32)
                .accessibilityElement(children: .combine)
                .accessibilityAddTraits(chosen ? .isSelected : [])
            }
            // A selection the choice list no longer has (the question was edited) still shows.
            ForEach(a.selected.filter { !q.choices.contains($0) }, id: \.self) { s in
                Text("• " + s).fontWeight(.semibold)
            }
            if let custom = a.customText, !custom.isBlank {
                Text(custom).accessibilityIdentifier("S7.f.custom")
            }
        }
        .region("S7.f")
    }

    // MARK: Open (S7.c - S7.e)

    private var open: some View {
        VStack(alignment: .leading, spacing: 8) {
            VStack(alignment: .leading, spacing: 0) {
                ForEach(q.choices, id: \.self) { c in
                    let chosen = card.isSelected(c)
                    Button { card.pick(c) } label: {
                        HStack(spacing: 12) {
                            Image(systemName: icon(chosen)).foregroundStyle(chosen ? DysonTheme.accent : .secondary)
                            Text(c).foregroundStyle(.primary).frame(maxWidth: .infinity, alignment: .leading)
                        }
                        .frame(minHeight: 44)
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .disabled(locked)
                    .accessibilityLabel(c)
                    .accessibilityAddTraits(chosen ? .isSelected : [])
                }
            }
            .region("S7.c")
            if q.allowCustomAnswer {
                TextField(L("question_other"), text: Binding(get: { card.custom }, set: { card.setCustom($0) }), axis: .vertical)
                    .lineLimit(1...5)
                    .padding(10)
                    .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Color.secondary.opacity(0.5)))
                    .disabled(locked)
                    .focused($customFocused)
                    .accessibilityIdentifier("S7.d")
            }
            if submitting {
                Text(L("question_submitting")).font(.footnote).foregroundStyle(.secondary).accessibilityIdentifier("S7.f")
            } else if hasError || card.hasError {
                Text(L("question_error")).font(.footnote).foregroundStyle(.red).accessibilityIdentifier("S7.f")
            }
            if interactive {
                HStack {
                    Spacer()
                    submitButton
                }
            }
        }
    }

    @ViewBuilder private var submitButton: some View {
        let button = Button(L("question_submit")) {
            customFocused = false
            let s = card.submission
            onSubmit(s.selected, s.customText)
        }
        .disabled(!card.canSubmit || submitting)
        .accessibilityIdentifier("S7.e")
        if isPrimary { button.buttonStyle(.borderedProminent) } else { button.buttonStyle(.bordered) }
    }
}
