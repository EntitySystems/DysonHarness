import Foundation
import SwiftUI
import Testing
@testable import DysonKit

/// Pure logic of the Text and Inputs groups (slice D): type ladder, safe funcs, gallery stepping, ISO dates, slider maths.
struct A2uiTextInputsTests {
    @Test func headingLadderCapsH1ToThePhoneLadder() {
        #expect(A2uiTextMath.textStyle("h1") == .title2)
        #expect(A2uiTextMath.textStyle("h2") == .title3)
        #expect(A2uiTextMath.textStyle("h3") == .headline)
        #expect(A2uiTextMath.textStyle("h5") == .subheadline)
        #expect(A2uiTextMath.textStyle("caption") == .caption)
        #expect(A2uiTextMath.textStyle(nil) == .body)
        #expect(A2uiTextMath.isHeading("h4") && !A2uiTextMath.isHeading("h5") && !A2uiTextMath.isHeading(nil))
        #expect(A2uiTextMath.headingStyle("1") == .title2)
        #expect(A2uiTextMath.headingStyle("") == .title3)
        #expect(A2uiTextMath.titleStyle("2xl") == .title3)
        #expect(A2uiTextMath.titleStyle("sm") == .subheadline)
    }

    @Test func linkOnlyFiresSafeFuncs() {
        #expect(A2uiTextMath.safeFunc("https://a.b/c") == "open_url:https://a.b/c")
        #expect(A2uiTextMath.safeFunc(" open_url:http://x.y ") == "open_url:http://x.y")
        #expect(A2uiTextMath.safeFunc("open_url:javascript:alert(1)") == nil)
        #expect(A2uiTextMath.safeFunc("javascript:alert(1)") == nil)
        #expect(A2uiTextMath.safeFunc("mailto:a@b.c") == nil)
        #expect(A2uiTextMath.safeFunc("open_plan:7") == "open_plan:7")
        #expect(A2uiTextMath.safeFunc("") == nil)
    }

    @Test func hostsAndMarkdownImages() {
        #expect(A2uiTextMath.host("https://www.YouTube.com/watch?v=1") == "youtube.com")
        #expect(A2uiTextMath.host("ftp://x") == "")
        #expect(A2uiTextMath.imagesAsAlt("a ![cat](http://x/c.png) b") == "a cat b")
        #expect(A2uiTextMath.imagesAsAlt("[link](http://x)") == "[link](http://x)")
    }

    @Test func galleryItemsAndStepping() {
        let s = A2uiTextMath.galleryItem(string: " img/b.png ", fields: [:])
        #expect(s.raw == "img/b.png" && s.name == "b.png" && !s.isUrl)
        let both = A2uiTextMath.galleryItem(string: nil, fields: ["url": "https://e.com/a", "path": "a.png"])
        #expect(both.raw == "")
        let o = A2uiTextMath.galleryItem(string: nil, fields: ["path": "c.jpg", "alt": "C", "title": " T  x "])
        #expect(o.raw == "c.jpg" && o.name == "C" && o.title == "T x")
        #expect(A2uiTextMath.galleryItem(string: "https://www.e.com/d.png", fields: [:]).name == "e.com")
        #expect(A2uiTextMath.galleryStep(0, -1, count: 3, wrap: false) == 0)
        #expect(A2uiTextMath.galleryStep(2, 1, count: 3, wrap: false) == 2)
        #expect(A2uiTextMath.galleryStep(2, 1, count: 3, wrap: true) == 0)
        #expect(A2uiTextMath.galleryStep(0, -1, count: 3, wrap: true) == 2)
        #expect(A2uiTextMath.galleryStep(0, 1, count: 0, wrap: true) == 0)
    }

    @Test func isoParseAcceptsTheDesktopFormatsOnly() {
        #expect(A2uiInputMath.parseIso("2026-06-01") == DateComponents(year: 2026, month: 6, day: 1))
        #expect(A2uiInputMath.parseIso("2026-06-01T09:30") == DateComponents(year: 2026, month: 6, day: 1, hour: 9, minute: 30))
        #expect(A2uiInputMath.parseIso("2026-06-01T09:30:15") == DateComponents(year: 2026, month: 6, day: 1, hour: 9, minute: 30))
        #expect(A2uiInputMath.parseIso("23:05") == DateComponents(hour: 23, minute: 5))
        #expect(A2uiInputMath.parseIso("2026-02-29") == nil)
        #expect(A2uiInputMath.parseIso("2024-02-29") != nil)
        #expect(A2uiInputMath.parseIso("2026-13-01") == nil)
        #expect(A2uiInputMath.parseIso("24:00") == nil)
        #expect(A2uiInputMath.parseIso("June 1") == nil)
        #expect(A2uiInputMath.parseIso("") == nil)
    }

    @Test func isoWriteMatchesTheNativeInputKind() {
        let c = DateComponents(year: 2026, month: 6, day: 1, hour: 9, minute: 5)
        #expect(A2uiInputMath.formatIso(c, date: true, time: false) == "2026-06-01")
        #expect(A2uiInputMath.formatIso(c, date: true, time: true) == "2026-06-01T09:05")
        #expect(A2uiInputMath.formatIso(c, date: false, time: true) == "09:05")
    }

    @Test func minMaxClampTheDate() throws {
        var cal = Calendar(identifier: .gregorian)
        cal.timeZone = try #require(TimeZone(identifier: "UTC"))
        let loC = try #require(A2uiInputMath.parseIso("2026-01-01"))
        let hiC = try #require(A2uiInputMath.parseIso("2026-12-31"))
        let lo = try #require(A2uiInputMath.toDate(loC, cal))
        let hi = try #require(A2uiInputMath.toDate(hiC, cal))
        let early = try #require(A2uiInputMath.toDate(DateComponents(year: 2025, month: 5, day: 5), cal))
        #expect(A2uiInputMath.clamp(early, lo, hi) == lo)
        #expect(A2uiInputMath.clamp(early, nil, nil) == early)
        let (a, b) = A2uiInputMath.range(min: hi, max: lo)
        #expect(a == nil && b == nil)
    }

    @Test func sliderRangeSnapAndNumbers() {
        let r = A2uiInputMath.sliderRange(min: 5, max: 5, step: 0)
        #expect(r.min == 5 && r.max == 6 && r.step == 1)
        #expect(A2uiInputMath.sliderRange(min: nil, max: nil, step: nil).max == 100)
        #expect(A2uiInputMath.snap(3.4, min: 0, max: 10, step: 2) == 4)
        #expect(A2uiInputMath.snap(11, min: 0, max: 10, step: 3) == 10)
        #expect(A2uiInputMath.jsonNumber(4) == .int(4))
        #expect(A2uiInputMath.jsonNumber(0.5) == .double(0.5))
        #expect(A2uiInputMath.numberText(5) == "5")
        #expect(A2uiInputMath.numberText(0.25) == "0.25")
        #expect(A2uiInputMath.numberText(1.0 / 3) == "0.333333")
    }

    @Test func choicePickerToggles() {
        #expect(A2uiInputMath.toggled(["a"], "b", multi: false) == ["b"])
        #expect(A2uiInputMath.toggled(["a"], "b", multi: true) == ["a", "b"])
        #expect(A2uiInputMath.toggled(["a", "b"], "a", multi: true) == ["b"])
    }

    /// A question-bound surface: typing writes the model; the check shows only after the edit (S6.k3).
    @MainActor @Test func textFieldWriteMakesTheSurfaceDirty() {
        let state = A2uiSurfaceState(model: .object(["v": .string("")]))
        #expect(state.write("/v", .string("x")))
        #expect(state.dirty && state.model["v"] == .string("x"))
    }
}
