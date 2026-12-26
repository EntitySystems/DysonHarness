import Foundation
import Observation

/// S7 question card state (LAYOUT S7.d). One per open card; `update(_:)` keeps it in step with the turn it lives in.
@Observable @MainActor
final class QuestionCardModel {
    /// UTF-16 units, like the server's prompt cap.
    static let maxCustomChars = 20_000

    private(set) var question: QuestionDto
    /// In pick order.
    private(set) var selected: [String] = []
    private(set) var custom = ""
    /// True while the answer is in flight; the whole card is read-only.
    private(set) var locked = false
    private(set) var hasError = false

    init(question: QuestionDto) { self.question = question }

    var isOpen: Bool { question.isOpen }
    /// The answer, read-only (answered card).
    var answer: QuestionAnswerDto? { question.answer }

    var canSubmit: Bool { isOpen && !locked && (!selected.isEmpty || !custom.isBlank) }

    /// What `onSubmit` sends: blank custom text is nil.
    var submission: (selected: [String], customText: String?) { (selected, custom.isBlank ? nil : custom) }

    func isSelected(_ choice: String) -> Bool { selected.contains(choice) }

    /// Single-select: picking a choice replaces the selection and clears the custom text. Multi-select: toggles it.
    func pick(_ choice: String) {
        guard isOpen, !locked else { return }
        hasError = false
        if question.multiSelect {
            if let i = selected.firstIndex(of: choice) { selected.remove(at: i) } else { selected.append(choice) }
        } else {
            selected = [choice]
            custom = ""
        }
    }

    /// Single-select: non-blank custom text drops the chosen choice (the server rejects both). Multi-select: they coexist.
    func setCustom(_ text: String) {
        guard isOpen, !locked, question.allowCustomAnswer else { return }
        hasError = false
        custom = text.prefixUTF16(Self.maxCustomChars)
        if !question.multiSelect && !custom.isBlank { selected = [] }
    }

    func lock() { locked = true; hasError = false }

    /// The answer failed: unlocked again, with the error line.
    func fail() { locked = false; hasError = true }

    /// The turn was upserted again. A changed choice list or flags resets the in-progress selection; an answer arriving
    /// (here or elsewhere) makes the card read-only.
    func update(_ q: QuestionDto) {
        let reset = q.id != question.id || q.choices != question.choices || q.multiSelect != question.multiSelect
            || q.allowCustomAnswer != question.allowCustomAnswer
        question = q
        if reset { selected = []; custom = ""; hasError = false }
        if q.answer != nil { locked = false; hasError = false }
    }
}
