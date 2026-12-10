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

    @Test func answerShowsAtOnceAndBlankCustomIsNil() async throws {
        let q: JSONValue = .object(["id": .string("q1"), "question": .string("?"), "choices": .array([.string("x")]), "allowCustomAnswer": .bool(true)])
        let (m, calls, _, _) = model { _, _ in nil }
        try seed(m, [turnJSON("a", minute: 1, question: q)])
        let card = m.card(for: try #require(m.turns[0].question))
        card.pick("x")
        await m.submit(questionId: "q1", selected: ["x"], customText: "  ")
        #expect(calls.all.last?.args == [.string("s"), .string("q1"), .array([.string("x")]), .null])
        #expect(m.turns[0].question?.answer?.selected == ["x"] && m.submitting.isEmpty && !card.isOpen)
    }

    @Test func alreadyAnsweredRefetchesThatTurnWithoutAnError() async throws {
        let q: JSONValue = .object(["id": .string("q1"), "question": .string("?"), "choices": .array([.string("x")])])
        var answeredObj = q.object ?? [:]
        answeredObj["answer"] = .object(["selected": .array([.string("x")]), "answeredUtc": .string("2026-12-06T08:05:00Z")])
        let answered = answeredObj
        let (m, calls, _, _) = model { t, _ in
            if t == "AnswerQuestion" { throw HubError.server("HubException: Question already answered") }
            return t == "GetConversation" ? page([turnJSON("a", minute: 1, question: .object(answered))]) : nil
        }
        try seed(m, [turnJSON("a", minute: 1, question: q)])
        let card = m.card(for: try #require(m.turns[0].question))
        card.pick("x")
        await m.submit(questionId: "q1", selected: ["x"], customText: nil)
        #expect(calls.all.last?.args == [.string("s"), .null, .string("a"), .null])
        #expect(m.questionErrors.isEmpty && m.submitting.isEmpty && !card.hasError && !card.locked && !card.isOpen)
    }

    @Test func failedAnswerUnlocksWithAnError() async throws {
        let q: JSONValue = .object(["id": .string("q1"), "question": .string("?"), "choices": .array([.string("x")])])
        let (m, _, _, _) = model { _, _ in throw HubError.closed }
        try seed(m, [turnJSON("a", minute: 1, question: q)])
        let card = m.card(for: try #require(m.turns[0].question))
        card.pick("x")
        await m.submit(questionId: "q1", selected: ["x"], customText: nil)
        #expect(m.questionErrors == ["q1"] && m.submitting.isEmpty && card.hasError && !card.locked && card.isOpen)
    }

    @Test func alreadyAnsweredWithoutAStoredAnswerUnlocksTheCardWithAnError() async throws {
        let q: JSONValue = .object(["id": .string("q1"), "question": .string("?"), "choices": .array([.string("x")])])
        let (m, _, _, _) = model { t, _ in
            if t == "AnswerQuestion" { throw HubError.server("HubException: Question already answered") }
            return t == "GetConversation" ? page([turnJSON("a", minute: 1, question: q)]) : nil // refetch still unanswered
        }
        try seed(m, [turnJSON("a", minute: 1, question: q)])
        let card = m.card(for: try #require(m.turns[0].question))
        card.pick("x")
        await m.submit(questionId: "q1", selected: ["x"], customText: nil)
        #expect(m.questionErrors == ["q1"] && m.submitting.isEmpty && card.hasError && !card.locked && card.isOpen)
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

    @Test func titleAndFeedFollowTheRoute() throws {
        let (m, _, _, _) = model({ _, _ in nil }, meta: true)
        #expect(m.title == "Meta - Site")
        #expect(m.isEmpty && m.feed.isEmpty)
    }
}
