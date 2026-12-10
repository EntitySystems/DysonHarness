import Foundation
import Testing
@testable import DysonKit

@MainActor
struct ComposerModelTests {
    private func page(_ turns: [JSONValue] = [], hasMore: Bool = false) -> JSONValue {
        .object(["turns": .array(turns), "hasMore": .bool(hasMore)])
    }

    private func turnJSON(_ id: String, completed: Bool = true, cmid: String? = nil, started: String = "2026-12-06T08:00:00Z") -> JSONValue {
        var o: [String: JSONValue] = ["id": .string(id), "kind": .string("Normal"), "startedUtc": .string(started)]
        if completed { o["completedUtc"] = .string(started) }
        if let cmid { o["clientMessageId"] = .string(cmid) }
        return .object(o)
    }

    private func make(
        _ reply: @escaping @Sendable (String, [JSONValue]) throws -> JSONValue?
    ) -> (ConversationModel, Box<Call>, RemoteRepository, AppEventBus) {
        let bus = AppEventBus()
        let (repo, calls) = makeRepo(bus: bus, reply: reply)
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        var n = 0
        let m = ConversationModel(supervisor: sup, bus: bus, sessionId: "s", isMetaRoot: false, workDirName: nil, title: nil, newId: { n += 1; return "id-\(n)" })
        return (m, calls, repo, bus)
    }

    private func png() throws -> PreparedImage { PreparedImage(id: "i", fileName: "photo-1.jpg", dataBase64: "QUJD", thumbJPEG: nil) }

    @Test func buttonRules() throws {
        let (m, _, _, _) = make { _, _ in nil }
        let c = m.composer
        #expect(!c.canSend && !c.showStop)
        c.setDraft("  ")
        #expect(!c.canSend)
        c.setDraft("hi")
        #expect(c.canSend)
        c.setDraft("")
        c.addImages(PreparedBatch(images: [try png()], failed: 0))
        #expect(c.canSend)
        // Busy: Stop only when the field is empty and there are no images.
        m.store.apply(try JSONValue.object(["id": .string("t"), "kind": .string("Normal"), "startedUtc": .string("2026-12-06T08:00:00Z")]).decoded(TurnDto.self))
        #expect(m.isBusy && !c.showStop)
        c.removeImage("i")
        #expect(c.showStop && !c.canSend)
        c.setDraft("x")
        #expect(!c.showStop)
    }

    @Test func draftCapAndCharCounter() {
        let (m, _, _, _) = make { _, _ in nil }
        m.composer.setDraft(String(repeating: "a", count: 25_000))
        #expect(m.composer.draft.utf16.count == 20_000 && m.composer.showCharCount)
        #expect(m.composer.charCountText == "20000 / 20000")
        m.composer.setDraft(String(repeating: "a", count: 18_999))
        #expect(!m.composer.showCharCount)
    }

    /// The server and Android count UTF-16 units: an emoji is 2, so 10,001 of them are over the cap.
    @Test func draftCapCountsUTF16Units() {
        let (m, _, _, _) = make { _, _ in nil }
        m.composer.setDraft(String(repeating: "\u{1F600}", count: 10_001))
        #expect(m.composer.draft.utf16.count == 20_000 && m.composer.draft.count == 10_000)
        #expect(m.composer.charCountText == "20000 / 20000")
        // A pair is never cut in half: one unit of room left, the emoji does not fit.
        m.composer.setDraft(String(repeating: "\u{1F600}", count: 9_999) + "a\u{1F600}")
        #expect(m.composer.draft.utf16.count == 19_999 && m.composer.draft.hasSuffix("a"))
        // 9,500 emojis are 19,000 units: the counter shows although only 9,500 characters are typed.
        m.composer.setDraft(String(repeating: "\u{1F600}", count: 9_500))
        #expect(m.composer.showCharCount && m.composer.charCountText == "19000 / 20000")
    }

    @Test func attachmentLimits() {
        let (m, _, _, _) = make { _, _ in nil }
        func img(_ i: Int, _ size: Int = 10) -> PreparedImage { PreparedImage(id: "\(i)", fileName: "photo-\(i).jpg", dataBase64: String(repeating: "A", count: size), thumbJPEG: nil) }
        m.composer.addImages(PreparedBatch(images: (1...6).map { img($0) }, failed: 0))
        #expect(m.composer.attachments.count == 4 && m.composer.attachError)
        m.composer.removeImage("1")
        #expect(!m.composer.attachError)
        let big = ImageDownscaler.fit(current: [], picked: [img(1, 4 * 1024 * 1024), img(2, 4 * 1024 * 1024), img(3)], budget: ImageDownscaler.maxTotalBase64Chars)
        #expect(big.map(\.id) == ["1"]) // the longest prefix that fits
    }

    @Test func sendWithoutImagesUsesSendPromptAndReconcilesByEcho() async throws {
        let (m, calls, _, _) = make { t, a in
            t == "SendPrompt" ? .object(["turnId": .string("t1"), "queued": .bool(false), "clientMessageId": a[2]]) : nil
        }
        m.composer.setDraft("hello")
        await m.composer.send()?.value
        #expect(calls.all.map(\.target) == ["SendPrompt"])
        #expect(calls.all[0].args == [.string("s"), .string("hello"), .string("id-1")])
        #expect(m.composer.draft == "" && !m.composer.sendError)
        #expect(m.pending.map(\.turnId) == ["t1"]) // accepted, waiting for its turn
        m.store.apply(try JSONDecoder().decode(TurnDto.self, from: JSONEncoder().encode(turnJSON("t1", cmid: "id-1"))))
        #expect(m.pending.isEmpty)
    }

    @Test func sendWithImagesUsesSendPromptWithImagesAndNilTextWhenBlank() async throws {
        let (m, calls, _, _) = make { _, _ in .object(["turnId": .string("t1"), "queued": .bool(true)]) }
        m.composer.addImages(PreparedBatch(images: [try png()], failed: 0))
        await m.composer.send()?.value
        let c = try #require(calls.all.first)
        #expect(c.target == "SendPromptWithImages" && c.args[1] == .null && c.args[2] == .string("id-1"))
        #expect(c.args[3].array?.first?.object?["fileName"] == .string("photo-1.jpg"))
        #expect(m.pending.first?.queued == true)
    }

    @Test func failureMarksBubbleRestoresDraftAndRetryUsesAFreshId() async throws {
        let attempts = Box<Int>()
        let (m, calls, _, _) = make { t, _ in
            attempts.append(1)
            if attempts.all.count == 1 { throw HubError.closed }
            return .object(["turnId": .string("t2"), "queued": .bool(false)])
        }
        m.composer.setDraft("hello")
        m.composer.addImages(PreparedBatch(images: [try png()], failed: 0))
        await m.composer.send()?.value
        #expect(m.pending.map(\.failed) == [true])
        #expect(m.composer.draft == "hello" && m.composer.attachments.count == 1 && m.composer.sendError)
        await m.composer.retry("id-1")?.value
        #expect(calls.all.count == 2 && calls.all[1].args[2] == .string("id-2"))
        #expect(m.pending.map(\.clientMessageId) == ["id-2"] && m.pending[0].turnId == "t2")
        #expect(m.composer.draft == "" && m.composer.attachments.isEmpty && !m.composer.sendError)
    }

    @Test func sendMessageDoesNotTouchComposerAndDropsBubbleOnFailure() async throws {
        let (m, _, _, _) = make { _, _ in throw HubError.closed }
        m.composer.setDraft("keep me")
        #expect(await m.composer.sendMessage("plan comment") == false)
        #expect(m.pending.isEmpty && m.composer.draft == "keep me" && !m.composer.sendError)
    }

    @Test func stopCancelsThePrompt() async throws {
        let (m, calls, _, _) = make { _, _ in nil }
        await m.composer.stop()?.value
        #expect(calls.all.map(\.target) == ["CancelPrompt"] && !m.composer.stopError)
    }

    @Test func stopFailureSetsTheErrorNoteUntilTheNextSend() async throws {
        let (m, _, _, _) = make { t, _ in
            if t == "CancelPrompt" { throw HubError.closed }
            return .object(["turnId": .string("t1"), "queued": .bool(false)])
        }
        await m.composer.stop()?.value
        #expect(m.composer.stopError)
        m.composer.setDraft("x")
        await m.composer.send()?.value
        #expect(!m.composer.stopError)
    }

    @Test func modelPickerRules() async throws {
        let fixture = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-session-model"))
        let (m, calls, _, _) = make { t, a in
            t == "GetSessionModel" ? fixture : t == "SetSessionModel" ? .object(["current": .object([
                "slug": a[1], "label": .string("Opus · x"), "efforts": .array([]), "effort": a[2]]), "models": .array([])]) : nil
        }
        let p = m.modelPicker
        await p.load()
        #expect(p.supported && p.buttonLabel == "claude-sonnet-5-5 · medium")
        p.open()
        p.select("claude-opus-5-5")
        #expect(p.selectedEffort == "high") // the new model's default
        p.select("claude-sonnet-5-5")
        #expect(p.selectedEffort == "medium") // the current model keeps its effort
        p.select("local-small")
        #expect(p.selectedEffort == nil && p.efforts.isEmpty)
        p.select("claude-opus-5-5")
        p.selectEffort("xhigh")
        await p.applySelection()
        #expect(calls.all.last?.args == [.string("s"), .string("claude-opus-5-5"), .string("xhigh")])
        #expect(!p.sheetOpen && p.current?.slug == "claude-opus-5-5" && !p.error)
    }

    @Test func modelPickerHidesWhenUnsupportedAndShowsErrorOnFailure() async throws {
        let (m, _, _, _) = make { _, _ in throw HubError.server("Method does not exist") }
        await m.modelPicker.load()
        #expect(!m.modelPicker.supported && m.modelPicker.buttonLabel == nil && !m.modelPicker.error)

        let (m0, _, _, _) = make { _, _ in throw HubError.server("boom") }
        await m0.modelPicker.load()
        #expect(m0.modelPicker.loadFailed && !m0.modelPicker.error) // a load failure is not swallowed, nor shown as an apply failure

        let fixture = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-session-model"))
        let (m2, _, _, _) = make { t, _ in
            if t == "GetSessionModel" { return fixture }
            throw HubError.server("boom")
        }
        await m2.modelPicker.load()
        m2.modelPicker.open()
        await m2.modelPicker.applySelection()
        #expect(m2.modelPicker.error && m2.modelPicker.sheetOpen && m2.modelPicker.supported)

        let (m3, _, _, _) = make { t, _ in
            if t == "GetSessionModel" { return fixture }
            throw HubError.server("model_switch_unsupported")
        }
        await m3.modelPicker.load()
        m3.modelPicker.open()
        await m3.modelPicker.applySelection()
        #expect(!m3.modelPicker.supported)
    }
}
