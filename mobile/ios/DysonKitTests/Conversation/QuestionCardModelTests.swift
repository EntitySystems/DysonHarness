import Foundation
import Testing
@testable import DysonKit

@MainActor
struct QuestionCardModelTests {
    private func question(multi: Bool, custom: Bool = true, choices: [String] = ["a", "b"]) throws -> QuestionDto {
        try JSONValue.object([
            "id": .string("q"), "question": .string("?"), "choices": .array(choices.map { JSONValue.string($0) }),
            "multiSelect": .bool(multi), "allowCustomAnswer": .bool(custom),
        ]).decoded(QuestionDto.self)
    }

    @Test func singleSelectChoiceAndCustomExcludeEachOther() throws {
        let m = QuestionCardModel(question: try question(multi: false))
        #expect(!m.canSubmit)
        m.pick("a")
        #expect(m.selected == ["a"] && m.canSubmit)
        m.setCustom("mine")
        #expect(m.selected.isEmpty && m.custom == "mine" && m.canSubmit)
        m.pick("b")
        #expect(m.selected == ["b"] && m.custom == "")
        m.pick("a")
        #expect(m.selected == ["a"])
        m.setCustom("   ") // blank does not clear the choice
        #expect(m.selected == ["a"])
    }

    @Test func multiSelectCoexists() throws {
        let m = QuestionCardModel(question: try question(multi: true))
        m.pick("a"); m.pick("b"); m.setCustom("more")
        #expect(m.selected == ["a", "b"] && m.custom == "more")
        m.pick("a")
        #expect(m.selected == ["b"])
        #expect(m.submission.selected == ["b"] && m.submission.customText == "more")
    }

    @Test func customOnlyAndBlankIsNil() throws {
        let m = QuestionCardModel(question: try question(multi: true))
        m.setCustom("  ")
        #expect(!m.canSubmit && m.submission.customText == nil)
        m.setCustom(String(repeating: "x", count: 20_050))
        #expect(m.custom.utf16.count == 20_000 && m.canSubmit)
        m.setCustom(String(repeating: "\u{1F600}", count: 10_001)) // UTF-16 units, like the server
        #expect(m.custom.utf16.count == 20_000 && m.custom.count == 10_000)
    }

    @Test func lockOnSubmitErrorUnlocks() throws {
        let m = QuestionCardModel(question: try question(multi: false))
        m.pick("a")
        m.lock()
        #expect(m.locked && !m.canSubmit)
        m.pick("b") // ignored while locked
        #expect(m.selected == ["a"])
        m.fail()
        #expect(!m.locked && m.hasError && m.canSubmit)
    }

    @Test func answeredIsReadOnlyAndChangedChoicesReset() throws {
        let m = QuestionCardModel(question: try question(multi: false))
        m.pick("a")
        m.update(try question(multi: false, choices: ["a", "b", "c"]))
        #expect(m.selected.isEmpty)
        var answered = try question(multi: false)
        answered.answer = QuestionAnswerDto(selected: ["a"], customText: nil, answeredUtc: "2026-12-06T08:00:00Z")
        m.update(answered)
        #expect(!m.isOpen && m.answer?.selected == ["a"] && !m.canSubmit)
        m.pick("b")
        #expect(m.selected.isEmpty)
    }
}
