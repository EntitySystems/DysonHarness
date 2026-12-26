import Foundation
import Testing
@testable import DysonKit

struct FeedBuilderTests {
    private func turn(_ json: [String: JSONValue]) throws -> TurnDto {
        var o = json
        o["kind"] = o["kind"] ?? .string("Normal")
        o["startedUtc"] = .string("2026-12-06T08:00:00Z")
        return try JSONValue.object(o).decoded(TurnDto.self)
    }

    private func turnEntries(_ e: [FeedEntry]) -> [FeedTurn] { e.compactMap { if case .turn(let t) = $0 { t } else { nil } } }

    @Test func metaFixtureRules() throws {
        let c: ConversationDto = try TestFixtures.decode("hub-conversation-meta")
        let e = Feed.entries(turns: c.turns, pending: [], isMetaRoot: true)
        // turn 1: instruction bubble only; turn 2: agent text only; turn 3: bubble with 2 images; turn 4: empty instruction + 1 image.
        #expect(e.map(\.id) == c.turns.map { "t-" + $0.id })
        let t = turnEntries(e)
        #expect(t[0].bubbles.map(\.text) == ["open the plan"] && t[0].agentText == nil)
        #expect(t[1].bubbles.isEmpty && t[1].agentText == "Opened plan 446 for you.")
        #expect(t[2].bubbles[0].imageCount == 2 && t[2].bubbles[0].images.count == 2)
        #expect(t[3].bubbles.count == 1 && t[3].bubbles[0].text == "" && t[3].bubbles[0].imageCount == 1)
        #expect(t.allSatisfy { $0.toolCalls == 0 })
    }

    @Test func commentsSpokenAndEmptyTurns() throws {
        let t = [
            try turn(["id": .string("a"), "instruction": .string(""), "comments": .array([.string("one"), .string("  "), .string("two")])]),
            try turn(["id": .string("b"), "kind": .string("DisplayInfo"), "assistantText": .string("[spoken] hi")]),
            try turn(["id": .string("c"), "kind": .string("DisplayInfo"), "assistantText": .string("shown")]),
            try turn(["id": .string("d")]),
        ]
        let e = turnEntries(Feed.entries(turns: t, pending: [], isMetaRoot: true))
        #expect(e.map(\.turn.id) == ["a", "c"])
        #expect(e[0].bubbles.map(\.text) == ["one", "two"] && e[0].bubbles.allSatisfy(\.isComment))
        #expect(e[1].agentText == "shown")
    }

    @Test func classicShowsToolChipAndNotComments() throws {
        let c: ConversationDto = try TestFixtures.decode("hub-conversation-page")
        let e = turnEntries(Feed.entries(turns: c.turns, pending: [], isMetaRoot: false))
        let branch = try #require(e.first { $0.turn.id == "a7b8c9d0-e1f2-4a3b-8c5d-6e7f8091a2b3" })
        #expect(branch.toolCalls == 2 && branch.question?.id == "11111111-2222-4333-8444-555555555555")
        #expect(branch.question?.isOpen == true)
        let answered = try #require(e.first { $0.turn.id == "b8c9d0e1-f2a3-4b4c-9d6e-7f8091a2b3c4" })
        #expect(answered.question?.isOpen == false && answered.agentText == "Which platforms should I cover?")
    }

    @Test func pendingGoesLastWithStableKeys() throws {
        let c: ConversationDto = try TestFixtures.decode("hub-conversation-minimal")
        let e = Feed.entries(turns: c.turns, pending: [PendingSend(clientMessageId: "m1", text: "hi")], isMetaRoot: false)
        #expect(e.last?.id == "p-m1")
    }

    @Test func metaActionsFollowTheirTurn() throws {
        let v = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-event-turn-upserted-actions"))
        let t = try #require(v.array?[1]).decoded(TurnDto.self)
        let meta = Feed.entries(turns: [t], pending: [], isMetaRoot: true)
        #expect(meta.map(\.id) == ["t-" + t.id, "x-" + t.id])
        if case .actions(let id, let a)? = meta.last {
            #expect(id == t.id && a.count == 8 && a[0].fn == "open_plan:464")
        } else { Issue.record("no actions entry") }
        #expect(Feed.entries(turns: [t], pending: [], isMetaRoot: false).map(\.id) == ["t-" + t.id])
        // A turn with only actions still shows them (and no empty turn row).
        var bare = t
        bare.assistantText = nil
        #expect(Feed.entries(turns: [bare], pending: [], isMetaRoot: true).map(\.id) == ["x-" + t.id])
    }

    @Test func primaryIsTheLowestVisibleOpenCard() throws {
        func q(_ id: String, answered: Bool) -> JSONValue {
            var o: [String: JSONValue] = ["id": .string(id), "question": .string("?"), "choices": .array([.string("x")])]
            if answered { o["answer"] = .object(["selected": .array([.string("x")]), "answeredUtc": .string("2026-12-06T08:00:00Z")]) }
            return .object(o)
        }
        func card(_ id: String) -> JSONValue { .object(["surfaceId": .string("dyson_question_" + id), "questionId": .string(id)]) }
        let turns = [
            try turn(["id": .string("a"), "question": q("qa", answered: false), "a2ui": card("qa")]),
            try turn(["id": .string("b"), "question": q("qb", answered: true), "a2ui": card("qb")]),
            try turn(["id": .string("c"), "question": q("qc", answered: false), "a2ui": card("qc")]),
            // An agent surface bound to another question, and an old-server question (no card): never primary.
            try turn(["id": .string("d"), "question": q("qd", answered: false), "a2ui": card("other")]),
            try turn(["id": .string("e"), "question": q("qe", answered: false)]),
        ]
        let all = ["t-a", "k-a", "k-b", "k-c", "k-d", "t-e"]
        #expect(lowestVisibleOpenQuestion(visibleIds: all, turns: turns, busyTurns: []) == "qc")
        #expect(lowestVisibleOpenQuestion(visibleIds: all, turns: turns, busyTurns: ["c"]) == "qa")
        #expect(lowestVisibleOpenQuestion(visibleIds: ["k-b", "t-c", "k-d", "t-e"], turns: turns, busyTurns: []) == nil)
    }

    /// C34c: a question turn with its card draws the card only (one surface entry, no fallback); without `a2ui` the note shows.
    @Test func questionCardIsTheSurfaceOnly() throws {
        let v = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-event-turn-upserted-question-card"))
        let t = try #require(v.array?[1]).decoded(TurnDto.self)
        let e = Feed.entries(turns: [t], pending: [], isMetaRoot: true)
        #expect(e.map(\.id) == ["t-" + t.id, "k-" + t.id, "x-" + t.id])
        #expect(turnEntries(e).allSatisfy { $0.question == nil })
        #expect(e.filter { if case .surface = $0 { true } else { false } }.count == 1)
        #expect(lowestVisibleOpenQuestion(visibleIds: e.map(\.id), turns: [t], busyTurns: []) == t.question?.id)
        var old = t
        old.a2ui = nil
        let fallback = turnEntries(Feed.entries(turns: [old], pending: [], isMetaRoot: true))
        #expect(fallback.count == 1 && fallback[0].question?.id == t.question?.id)
        #expect(lowestVisibleOpenQuestion(visibleIds: ["t-" + t.id], turns: [old], busyTurns: []) == nil)
        // A question-only turn (no text) with its card makes no empty turn row.
        var bare = t
        bare.assistantText = nil
        #expect(Feed.entries(turns: [bare], pending: [], isMetaRoot: true).map(\.id) == ["k-" + t.id, "x-" + t.id])
    }
}
