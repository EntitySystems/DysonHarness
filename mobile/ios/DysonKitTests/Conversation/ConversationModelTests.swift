import Foundation
import Testing
@testable import DysonKit

nonisolated func turnJSON(_ id: String, minute: Int, completed: Bool = true, question: JSONValue? = nil) -> JSONValue {
        let t = String(format: "2026-12-06T08:%02d:00Z", minute)
        var o: [String: JSONValue] = ["id": .string(id), "kind": .string("Normal"), "startedUtc": .string(t), "instruction": .string(id)]
        if completed { o["completedUtc"] = .string(t) }
        if let question { o["question"] = question }
        return .object(o)
}

nonisolated func page(_ turns: [JSONValue], hasMore: Bool = false) -> JSONValue { .object(["turns": .array(turns), "hasMore": .bool(hasMore)]) }

@MainActor
struct ConversationModelTests {

    private func model(_ reply: @escaping @Sendable (String, [JSONValue]) throws -> JSONValue?, meta: Bool = false)
        -> (ConversationModel, Box<Call>, RemoteRepository, AppEventBus) {
        let bus = AppEventBus()
        let (repo, calls) = makeRepo(bus: bus, reply: reply)
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        return (ConversationModel(supervisor: sup, bus: bus, sessionId: "s", isMetaRoot: meta, workDirName: "Site", title: nil), calls, repo, bus)
    }

    private func seed(_ m: ConversationModel, _ turns: [JSONValue]) throws {
        for t in turns { m.store.apply(try t.decoded(TurnDto.self)) }
    }

    @Test func subscribesBeforeLoadingTheNewestPage() async throws {
        let (m, calls, _, _) = model { t, _ in t == "GetConversation" ? page([turnJSON("a", minute: 1)], hasMore: true) : nil }
        await m.resync()
        // The model-picker load (GetSessionModel) runs concurrently, so ignore it when checking the order.
        let feedCalls = calls.all.filter { $0.target != "GetSessionModel" }
        #expect(Array(feedCalls.map(\.target).prefix(2)) == ["Subscribe", "GetConversation"])
        #expect(feedCalls[1].args == [.string("s"), .null, .null, .int(50)])
        #expect(m.turns.map(\.id) == ["a"] && m.hasMore && !m.loading && !m.error)
    }

    @Test func reconnectCatchesUpFromOldestUnfinishedAndLoopsWhileHasMore() async throws {
        let n = Box<Int>()
        let (m, calls, _, _) = model { t, a in
            guard t == "GetConversation" else { return nil }
            n.append(1)
            return n.all.count == 1
                ? page([turnJSON("b", minute: 2), turnJSON("c", minute: 3)], hasMore: true) // b finished meanwhile
                : page([turnJSON("d", minute: 4)])
        }
        try seed(m, [turnJSON("a", minute: 1), turnJSON("b", minute: 2, completed: false)])
        await m.resync()
        let gets = calls.all.filter { $0.target == "GetConversation" }
        #expect(gets.map { $0.args[2] } == [.string("b"), .string("c")]) // since = oldest unfinished, then the last returned id
        #expect(m.turns.map(\.id) == ["a", "b", "c", "d"])
        #expect(m.turns[1].completedUtc != nil)
    }

    @Test func unknownTurnReloadsTheNewestPageWithReplace() async throws {
        let (m, calls, _, _) = model { t, a in
            guard t == "GetConversation" else { return nil }
            if a[2] != .null { throw HubError.server("An unexpected error: unknown_turn") }
            return page([turnJSON("x", minute: 9)])
        }
        try seed(m, [turnJSON("a", minute: 1)])
        await m.resync()
        #expect(calls.all.filter { $0.target == "GetConversation" }.count == 2)
        #expect(m.turns.map(\.id) == ["x"])
    }

    @Test func resyncResetsBusyAndQueuedAndFallsBackToTheLastTurn() async throws {
        let (m, _, repo, _) = model { t, _ in t == "GetConversation" ? page([turnJSON("a", minute: 1, completed: false)]) : nil }
        let task = Task { await m.run() }
        #expect(await eventually { !m.loading })
        #expect(m.isBusy) // derived: the last turn has no completedUtc
        repo.route(target: "SessionStatus", arguments: [.string("s"), .object(["status": .string("Active"), "isBusy": .bool(false), "queuedCount": .int(3)])])
        #expect(await eventually { m.busy == false })
        #expect(m.queuedCount == 3 && !m.isBusy)
        await m.resync()
        #expect(m.busy == nil && m.queuedCount == 0 && m.isBusy)
        repo.route(target: "TurnUpserted", arguments: [.string("s"), turnJSON("b", minute: 2)])
        #expect(await eventually { m.turns.count == 2 })
        repo.route(target: "TurnUpserted", arguments: [.string("other"), turnJSON("z", minute: 3)])
        task.cancel()
        #expect(m.turns.map(\.id) == ["a", "b"])
    }

    @Test func loadOlderUsesBeforeTurnIdAndPageSize() async throws {
        let (m, calls, _, _) = model { t, _ in t == "GetConversation" ? page([turnJSON("a", minute: 1)]) : nil }
        try seed(m, [turnJSON("b", minute: 2)])
        m.store.hasMore = true
        await m.loadOlder()
        #expect(calls.all.last?.args == [.string("s"), .string("b"), .null, .int(50)])
        #expect(m.turns.map(\.id) == ["a", "b"] && !m.hasMore)
    }

    /// C34c: the turn's derived question card answers through C35 (`SubmitA2uiAction` under `dyson_question_<N>`), then the turn is
    /// refetched; the card reads answered at once, and the server's answered copy replaces it.
    @Test func questionCardAnswersThroughSubmitA2uiAction() async throws {
        let open = try TestFixtures.decode([JSONValue].self, "hub-event-turn-upserted-question-card")[1]
        let answered = try TestFixtures.decode([JSONValue].self, "hub-event-turn-upserted-question-card-answered")[1]
        let (m, calls, _, _) = model({ t, _ in t == "GetConversation" ? page([answered]) : t == "SubmitA2uiAction" ? .object(["ok": .bool(true)]) : nil }, meta: true)
        try seed(m, [open])
        let t = m.turns[0]
        let surface = try #require(t.a2ui)
        let sid = try #require(surface["surfaceId"]?.string)
        let ctx = m.a2uiContext(turnId: t.id, surface: surface) { _ in }
        #expect(ctx.questionBound && !ctx.answered && ctx.onAction != nil)
        let local: JSONValue = .object(["selected": .array([.string("eu-west")]), "custom": .string("")])
        await m.submitA2uiAction(turnId: t.id, surfaceId: sid, sourceComponentId: "submit", localModel: local)
        let submit = try #require(calls.all.first { $0.target == "SubmitA2uiAction" })
        #expect(submit.args == [.string("s"), .string(t.id), .string(sid), .string("submit"), local])
        let qid = try #require(t.question?.id)
        #expect(calls.all.last?.target == "GetConversation" && m.a2uiAnswered.contains(qid))
        #expect(m.turns[0].question?.answer?.selected == ["eu-west"] && m.turns[0].a2ui?["components"]?.array?.count == 5)
        #expect(m.a2uiContext(turnId: t.id, surface: try #require(m.turns[0].a2ui)) { _ in }.answered)
    }

    /// A QuestionSlot card answers under its own surface id on the host turn; its question (not the layout's) is marked answered.
    @Test func questionSlotCardMarksItsOwnQuestionAnswered() async throws {
        let pair = try TestFixtures.decode([JSONValue].self, "hub-event-turn-upserted-a2ui-question")
        let (m, calls, _, _) = model({ t, _ in t == "SubmitA2uiAction" ? .object(["ok": .bool(true)]) : t == "GetConversation" ? page([]) : nil }, meta: true)
        try seed(m, [pair[1]])
        let t = m.turns[0]
        let surface = try #require(t.a2ui)
        let ctx = m.a2uiContext(turnId: t.id, surface: surface) { _ in }
        let cardId = "dyson_question_7c8d9e0f1a2b4c3d8e4f5a6b7c8d9e0f"
        ctx.onCardAction?(cardId, "submit", .object(["selected": .array([.string("staging")])]))
        #expect(await eventually { calls.all.contains { $0.target == "GetConversation" } && m.a2uiBusy.isEmpty })
        let submit = try #require(calls.all.first { $0.target == "SubmitA2uiAction" })
        #expect(submit.args[1] == .string(t.id) && submit.args[2] == .string(cardId))
        #expect(m.a2uiAnswered == ["7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f"])
    }

    @Test func agentLogContextHasNoActions() throws {
        let bus = AppEventBus()
        let (repo, _) = makeRepo(bus: bus) { _, _ in nil }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = ConversationModel(supervisor: sup, bus: bus, sessionId: "s", isMetaRoot: false, workDirName: nil, title: nil, readOnly: true)
        let ctx = m.a2uiContext(turnId: "t", surface: .object(["surfaceId": .string("f"), "questionId": .string("q")])) { _ in }
        #expect(ctx.onAction == nil && ctx.onCardAction == nil)
    }

    @Test func loadOlderFailureSetsTheErrorAndTheNextAttemptClearsIt() async throws {
        let gets = Box<Int>()
        let (m, _, _, _) = model { t, _ in
            if t == "GetConversation" {
                gets.append(1)
                if gets.all.count == 1 { throw HubError.closed } // only the first attempt fails
                return page([turnJSON("a", minute: 1)])
            }
            return nil
        }
        try seed(m, [turnJSON("b", minute: 2)])
        m.store.hasMore = true
        await m.loadOlder()
        #expect(m.olderError != nil && m.turns.map(\.id) == ["b"] && m.hasMore)
        await m.loadOlder()
        #expect(m.olderError == nil && m.turns.map(\.id) == ["a", "b"])
    }

    @Test func catchUpFailureOtherThanUnknownTurnMarksNeedsResync() async throws {
        let ok = Box<Bool>()
        let (m, _, _, _) = model { t, _ in
            guard t == "GetConversation" else { return nil }
            if ok.all.isEmpty { throw HubError.server("boom") }
            return page([turnJSON("a", minute: 1)])
        }
        try seed(m, [turnJSON("a", minute: 1, completed: false)])
        await m.resync()
        #expect(m.needsResync && m.turns.map(\.id) == ["a"] && !m.loading)
        ok.append(true)
        await m.resync()
        #expect(!m.needsResync)
    }

    @Test func subscribeFailureKeepsHeldTurnsAndMarksNeedsResync() async throws {
        let (empty, _, _, _) = model { t, _ in if t == "Subscribe" { throw HubError.closed }; return nil }
        await empty.resync()
        #expect(empty.error && !empty.needsResync && empty.showsError)

        let (m, _, _, _) = model { t, _ in if t == "Subscribe" { throw HubError.closed }; return nil }
        try seed(m, [turnJSON("a", minute: 1)])
        m.store.hasMore = true
        await m.loadOlder() // fails: GetConversation answers nil
        await m.resync()
        #expect(m.needsResync && !m.error && !m.showsError && m.olderError == nil && m.turns.map(\.id) == ["a"])
    }

    @Test func idleStatusClearsAFailedStop() async throws {
        let (m, _, repo, _) = model { t, _ in
            if t == "CancelPrompt" { throw HubError.closed }
            return t == "GetConversation" ? page([turnJSON("a", minute: 1, completed: false)]) : nil
        }
        let task = Task { await m.run() }
        #expect(await eventually { !m.loading })
        await m.composer.stop()?.value
        #expect(m.composer.stopError)
        repo.route(target: "SessionStatus", arguments: [.string("s"), .object(["status": .string("Active"), "isBusy": .bool(false), "queuedCount": .int(0)])])
        #expect(await eventually { !m.composer.stopError })
        task.cancel()
    }

    /// C45 / S6.l: GetMetaHud on subscribe stays collapsed (first observation); a newer pushed revision opens the drawer; the same
    /// revision does not; a null push clears the HUD; a re-created HUD on another turn opens it again.
    @Test func metaHudLoadsThenFollowsPushes() async throws {
        let fixture = try TestFixtures.decode(JSONValue.self, "hub-meta-hud")
        let (m, calls, repo, _) = model({ t, _ in t == "GetConversation" ? page([]) : t == "GetMetaHud" ? fixture : nil }, meta: true)
        let task = Task { await m.run() }
        #expect(await eventually { m.hud != nil })
        #expect(calls.all.first { $0.target == "GetMetaHud" }?.args == [.string("s")])
        #expect(m.hud?.revision == 3 && !m.hudOpen)
        func hud(_ turnId: String, _ revision: Int) -> JSONValue {
            .object(["turnId": .string(turnId), "surface": .object(["surfaceId": .string("meta_hud_surface"), "revision": .int(Int64(revision)),
                     "components": .array([.object(["id": .string("root"), "component": .string("Text"), "text": .string("r\(revision)")])])])])
        }
        let turnId = try #require(m.hud?.turnId)
        repo.route(target: "MetaHudChanged", arguments: [.string("s"), hud(turnId, 3)])
        repo.route(target: "MetaHudChanged", arguments: [.string("other"), hud(turnId, 9)])
        repo.route(target: "MetaHudChanged", arguments: [.string("s"), hud(turnId, 4)])
        #expect(await eventually { m.hud?.revision == 4 })
        #expect(m.hudOpen)
        m.toggleHud()
        #expect(!m.hudOpen)
        m.toggleHud()
        #expect(m.hudOpen)
        m.toggleHud()
        repo.route(target: "MetaHudChanged", arguments: [.string("s"), .null])
        #expect(await eventually { m.hud == nil })
        #expect(!m.hudOpen)
        repo.route(target: "MetaHudChanged", arguments: [.string("s"), hud("new-turn", 1)])
        #expect(await eventually { m.hud?.turnId == "new-turn" })
        #expect(m.hudOpen)
        task.cancel()
    }

    /// C45: the HUD takes every catalog component. A same-revision re-push whose embedded question changed (answered) replaces the
    /// HUD without auto-opening, and its QuestionSlot card and `@media` parse like a chat surface's.
    @Test func metaHudSameRevisionRePushCarriesEmbeddedQuestionsAndMedia() async throws {
        let (m, calls, repo, _) = model({ t, _ in t == "GetConversation" ? page([]) : t == "GetMetaHud" ? .null : nil }, meta: true)
        let task = Task { await m.run() }
        // GetMetaHud goes out after the HUD topic subscription, so a push routed from here on is seen.
        #expect(await eventually { calls.all.contains { $0.target == "GetMetaHud" } })
        func hud(answered: Bool) -> JSONValue {
            var q: [String: JSONValue] = [
                "id": .string("q1"), "question": .string("Pick?"), "choices": .array([.string("A")]),
                "card": .object(["surfaceId": .string("dyson_question_q1"), "questionId": .string("q1"), "revision": .int(1),
                                 "components": .array([.object(["id": .string("root"), "component": .string("Text"), "text": .string("Pick?")])])]),
            ]
            if answered { q["answer"] = .object(["selected": .array([.string("A")]), "answeredUtc": .string("2026-12-16T10:00:00Z")]) }
            return .object(["turnId": .string("h1"), "surface": .object([
                "surfaceId": .string("meta_hud_surface"), "revision": .int(4),
                "components": .array([
                    .object(["id": .string("root"), "component": .string("Column"), "children": .array([.string("slot"), .string("img")])]),
                    .object(["id": .string("slot"), "component": .string("QuestionSlot"), "questionId": .string("q1")]),
                    .object(["id": .string("img"), "component": .string("Image"), "path": .string("a.png"), "@media": .object([
                        "token": .string("mt-1"), "contentType": .string("image/png"), "size": .int(10), "kind": .string("image")])]),
                ]),
                "embeddedQuestions": .array([.object(q)]),
            ])])
        }
        repo.route(target: "MetaHudChanged", arguments: [.string("s"), hud(answered: false)])
        #expect(await eventually { m.hud != nil })
        let open = m.hudOpen
        repo.route(target: "MetaHudChanged", arguments: [.string("s"), hud(answered: true)])
        #expect(await eventually { m.hud?.surface["embeddedQuestions"]?.array?.first?["answer"] != nil })
        #expect(m.hud?.revision == 4 && m.hudOpen == open)
        let data = A2uiSurfaceData.parse(try #require(m.hud?.surface))
        guard case .present(let q, let card?)? = data.embedded["q1"] else { Issue.record("no embedded card"); return task.cancel() }
        #expect(q.answer != nil && card["surfaceId"]?.string == "dyson_question_q1")
        #expect(A2uiMediaMath.media(try #require(data.components["img"]))?.token == "mt-1")
        task.cancel()
    }

    /// A HUD QuestionSlot card answers on the HUD turn, which is never in the feed: the refresh is GetMetaHud (not a since-cursor
    /// page) and the card's question is marked answered from the HUD surface.
    @Test func hudQuestionSlotCardActionReloadsTheHud() async throws {
        let card: JSONValue = .object(["surfaceId": .string("dyson_question_q1"), "questionId": .string("q1"), "revision": .int(1),
                                       "components": .array([.object(["id": .string("root"), "component": .string("Text"), "text": .string("Pick?")])])])
        let hudJSON: JSONValue = .object(["turnId": .string("h1"), "surface": .object([
            "surfaceId": .string("meta_hud_surface"), "revision": .int(2),
            "components": .array([.object(["id": .string("root"), "component": .string("QuestionSlot"), "questionId": .string("q1")])]),
            "embeddedQuestions": .array([.object(["id": .string("q1"), "question": .string("Pick?"), "choices": .array([.string("A")]), "card": card])]),
        ])])
        let (m, calls, _, _) = model({ t, _ in
            switch t {
            case "GetConversation": return page([])
            case "GetMetaHud": return hudJSON
            case "SubmitA2uiAction": return .object(["ok": .bool(true)])
            default: return nil
            }
        }, meta: true)
        let task = Task { await m.run() }
        #expect(await eventually { m.hud != nil })
        let hud = try #require(m.hud)
        let ctx = m.a2uiContext(turnId: hud.turnId, surface: hud.surface) { _ in }
        let before = calls.all.count
        ctx.onCardAction?("dyson_question_q1", "submit", .object(["selected": .array([.string("A")])]))
        #expect(await eventually { calls.all.count >= before + 2 && m.a2uiBusy.isEmpty })
        let after = Array(calls.all[before...])
        #expect(after.map(\.target) == ["SubmitA2uiAction", "GetMetaHud"])
        #expect(after[0].args[1] == .string("h1") && after[0].args[2] == .string("dyson_question_q1"))
        #expect(m.a2uiAnswered == ["q1"] && m.a2uiErrors.isEmpty)
        task.cancel()
    }

    @Test func metaHudOnAnOldServerIsSilentAndOnlyAMetaRootAsks() async throws {
        let (m, _, _, _) = model({ t, _ in
            if t == "GetMetaHud" { throw HubError.server("Method does not exist.") }
            return t == "GetConversation" ? page([turnJSON("a", minute: 1)]) : nil
        }, meta: true)
        await m.resync()
        #expect(await eventually { !m.loading })
        #expect(m.hud == nil && !m.error && !m.needsResync)
        let (plain, calls, _, _) = model { t, _ in t == "GetConversation" ? page([]) : nil }
        await plain.resync()
        try? await Task.sleep(for: .milliseconds(50))
        #expect(!calls.all.contains { $0.target == "GetMetaHud" } && plain.hud == nil)
    }

    @Test func hudRevisionRuleMatchesTheEngine() {
        #expect(!ConversationModel.isNewHudRevision(seen: nil, now: ("a", 1)))
        #expect(!ConversationModel.isNewHudRevision(seen: ("a", 1), now: ("a", 1)))
        #expect(!ConversationModel.isNewHudRevision(seen: ("a", 2), now: ("a", 1)))
        #expect(ConversationModel.isNewHudRevision(seen: ("a", 1), now: ("a", 2)))
        #expect(ConversationModel.isNewHudRevision(seen: ("a", 5), now: ("b", 1)))
    }

    /// F62: Auto follows the revision rule; Manual never opens by itself.
    @Test func hudAutoOpenRespectsTheMode() {
        #expect(ConversationModel.shouldAutoOpenHud(manual: false, seen: ("a", 1), now: ("a", 2)))
        #expect(ConversationModel.shouldAutoOpenHud(manual: false, seen: ("a", 5), now: ("b", 1)))
        #expect(!ConversationModel.shouldAutoOpenHud(manual: false, seen: nil, now: ("a", 1)))
        #expect(!ConversationModel.shouldAutoOpenHud(manual: false, seen: ("a", 1), now: ("a", 1)))
        #expect(!ConversationModel.shouldAutoOpenHud(manual: true, seen: ("a", 1), now: ("a", 2)))
        #expect(!ConversationModel.shouldAutoOpenHud(manual: true, seen: ("a", 5), now: ("b", 1)))
        #expect(!ConversationModel.shouldAutoOpenHud(manual: true, seen: nil, now: ("a", 1)))
    }

    @Test func titleAndFeedFollowTheRoute() throws {
        let (m, _, _, _) = model({ _, _ in nil }, meta: true)
        #expect(m.title == "Meta - Site")
        #expect(m.isEmpty && m.feed.isEmpty)
    }
}
