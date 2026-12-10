import Foundation
import Testing
@testable import DysonKit

/// A turn from JSON (the DTOs have no public memberwise init worth using).
func makeTurn(
    _ id: String, started: String = "2026-12-06T08:00:00Z", completed: String? = "2026-12-06T08:00:01Z", cmid: String? = nil,
    instruction: String? = nil, text: String? = nil
) throws -> TurnDto {
    var o: [String: JSONValue] = ["id": .string(id), "kind": .string("Normal"), "startedUtc": .string(started)]
    if let completed { o["completedUtc"] = .string(completed) }
    if let cmid { o["clientMessageId"] = .string(cmid) }
    if let instruction { o["instruction"] = .string(instruction) }
    if let text { o["assistantText"] = .string(text) }
    return try JSONValue.object(o).decoded(TurnDto.self)
}

struct ConversationStoreTests {
    @Test func sameSnapshotTwiceGivesOneTurn() throws {
        var s = ConversationStore()
        let t = try makeTurn("a")
        s.apply(t); s.apply(t)
        #expect(s.turns.map(\.id) == ["a"])
        s.apply(try makeTurn("a", text: "changed"))
        #expect(s.turns.count == 1 && s.turns[0].assistantText == "changed")
    }

    @Test func newTurnsInsertByStartedUtc() throws {
        var s = ConversationStore()
        s.apply(try makeTurn("b", started: "2026-12-06T08:10:00Z"))
        s.apply(try makeTurn("c", started: "2026-12-06T08:20:00Z"))
        s.apply(try makeTurn("a", started: "2026-12-06T08:05:00.1180000Z"))
        #expect(s.turns.map(\.id) == ["a", "b", "c"])
        s.apply(try makeTurn("bad", started: "not a date"))
        #expect(s.turns.last?.id == "bad")
    }

    @Test func olderPagePrependsWithoutDuplicates() throws {
        var s = ConversationStore()
        s.apply([try makeTurn("c", started: "2026-12-06T08:20:00Z")])
        s.prepend(older: [try makeTurn("a", started: "2026-12-06T08:00:00Z"), try makeTurn("b", started: "2026-12-06T08:10:00Z"),
                          try makeTurn("c", started: "2026-12-06T08:20:00Z")], hasMore: true)
        #expect(s.turns.map(\.id) == ["a", "b", "c"])
        #expect(s.hasMore)
    }

    @Test func catchUpCursorIsOldestUnfinishedElseNewest() throws {
        var s = ConversationStore()
        #expect(s.catchUpCursor == nil)
        s.apply([try makeTurn("a", started: "2026-12-06T08:00:00Z"), try makeTurn("b", started: "2026-12-06T08:10:00Z")])
        #expect(s.catchUpCursor == "b")
        s.apply([try makeTurn("c", started: "2026-12-06T08:20:00Z", completed: nil), try makeTurn("d", started: "2026-12-06T08:30:00Z", completed: nil)])
        #expect(s.catchUpCursor == "c")
    }

    @Test func pendingIsReconciledByEchoOrTurnId() throws {
        var s = ConversationStore()
        s.addPending(PendingSend(clientMessageId: "m1", text: "one"))
        s.addPending(PendingSend(clientMessageId: "m2", text: "two"))
        s.apply(try makeTurn("t1", cmid: "m1"))
        #expect(s.pending.map(\.clientMessageId) == ["m2"])
        // The hub answered before the echo: the bubble learns its turn (queued), then the turn upsert drops it.
        s.markAccepted("m2", SendPromptResult(turnId: "t2", queued: true, clientMessageId: "m2"))
        #expect(s.pending.first?.queued == true && s.pending.first?.turnId == "t2")
        s.apply(try makeTurn("t2", started: "2026-12-06T09:00:00Z"))
        #expect(s.pending.isEmpty)
    }

    @Test func acceptedAfterEchoRemovesBubbleAndFailureKeepsIt() throws {
        var s = ConversationStore()
        s.addPending(PendingSend(clientMessageId: "m1", text: "one"))
        s.apply(try makeTurn("t1", cmid: "m1")) // echo first: already gone
        s.addPending(PendingSend(clientMessageId: "m3", text: "three"))
        s.markFailed("m3")
        #expect(s.pending.map(\.failed) == [true])
        s.addPending(PendingSend(clientMessageId: "m4", text: "four"))
        s.markAccepted("m4", SendPromptResult(turnId: "t1", queued: false, clientMessageId: "m4")) // turn already held
        #expect(s.pending.map(\.clientMessageId) == ["m3"])
    }

    @Test func answerShowsAtOnce() throws {
        var s = ConversationStore()
        let t = try JSONValue.object([
            "id": .string("q"), "kind": .string("Normal"), "startedUtc": .string("2026-12-06T08:00:00Z"),
            "question": .object(["id": .string("qq"), "question": .string("?"), "choices": .array([.string("x")])]),
        ]).decoded(TurnDto.self)
        s.apply(t)
        s.setAnswer(QuestionAnswerDto(selected: ["x"], customText: nil, answeredUtc: "2026-12-06T08:01:00Z"), questionId: "qq")
        #expect(s.turns[0].question?.answer?.selected == ["x"])
    }
}
