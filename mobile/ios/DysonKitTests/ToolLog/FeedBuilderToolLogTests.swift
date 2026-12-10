import Foundation
import Testing
@testable import DysonKit

struct FeedBuilderToolLogTests {
    private let t1 = "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d"
    private let t2 = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e"

    private func turn(_ json: [String: JSONValue]) throws -> TurnDto {
        var o = json
        o["kind"] = o["kind"] ?? .string("Normal")
        o["startedUtc"] = .string("2026-12-06T08:00:00Z")
        return try JSONValue.object(o).decoded(TurnDto.self)
    }

    private func conversation() throws -> [TurnDto] { try TestFixtures.decode(ConversationDto.self, "hub-conversation-tool-calls").turns }

    @Test func collapsedOlderTurnAndExpandedNewestTurn() throws {
        let e = Feed.entries(turns: try conversation(), pending: [], isMetaRoot: false, showToolLog: true)
        #expect(e.map(\.id) == [
            "t-\(t1)", "h-\(t1)", "a-\(t1)",
            "t-\(t2)", "i-\(t2)-0", "c-\(t2)-call_r0_a", "c-\(t2)-call_r0_b", "c-\(t2)-call_r0_c",
            "i-\(t2)-1", "c-\(t2)-call_r1_a", "c-\(t2)-call_r1_b", "c-\(t2)-call_r1_c", "c-\(t2)-call_r1_d", "a-\(t2)",
        ])
        // The head keeps the user bubble only; the agent text lives in the tail.
        guard case .turn(let head) = e[0], case .tail(let tail) = e[2] else { Issue.record("shape"); return }
        #expect(head.bubbles.map(\.text) == ["Find the retry tests"] && head.agentText == nil && head.toolCalls == 0)
        #expect(tail.agentText == "They live in `RetryTests.cs`." && tail.bubbles.isEmpty)
    }

    @Test func headerCarriesTheOmittedNote() throws {
        let e = Feed.entries(turns: try conversation(), pending: [], isMetaRoot: false, showToolLog: true)
        guard case .logHeader(let id, let count, let omitted, let expanded, let toggleable) = e[1] else { Issue.record("header"); return }
        #expect(id == t1 && count == 312 && omitted == 311 && !expanded && toggleable)
        // The newest, unfinished turn lists all 7 calls: no header at all.
        #expect(!e.contains { $0.id == "h-\(t2)" })
    }

    @Test func expandingAnOlderTurnShowsItsCalls() throws {
        let e = Feed.entries(turns: try conversation(), pending: [], isMetaRoot: false, showToolLog: true, expandedTurnLogs: [t1])
        #expect(Array(e.map(\.id).prefix(4)) == ["t-\(t1)", "h-\(t1)", "c-\(t1)-call_old_1", "a-\(t1)"])
        guard case .logHeader(_, _, _, let expanded, _) = e[1] else { Issue.record("header"); return }
        #expect(expanded)
    }

    @Test func callsKeepTheirStatusAndRedaction() throws {
        let e = Feed.entries(turns: try conversation(), pending: [], isMetaRoot: false, showToolLog: true)
        let calls = e.compactMap { if case .call(_, let c) = $0 { c } else { nil } }
        #expect(calls.map(\.status).suffix(4) == ["Completed", "Working", "Queued", "Paused"])
        #expect(calls.first { $0.callId == "call_r0_c" }?.redacted == true)
        let interim = e.compactMap { if case .interim(_, let r, let text) = $0 { (r, text) } else { nil } }
        #expect(interim.map(\.0) == [0, 1] && interim[1].1.contains("seconds"))
    }

    @Test func withoutTheToolLogTheChipCountStays() throws {
        let e = Feed.entries(turns: try conversation(), pending: [], isMetaRoot: false)
        #expect(e.map(\.id) == ["t-\(t1)", "t-\(t2)"])
        guard case .turn(let a) = e[0], case .turn(let b) = e[1] else { Issue.record("shape"); return }
        #expect(a.toolCalls == 312 && b.toolCalls == 7 && a.agentText != nil)
    }

    @Test func metaRootNeverShowsTheLog() throws {
        let e = Feed.entries(turns: try conversation(), pending: [], isMetaRoot: true, showToolLog: false)
        #expect(e.map(\.id) == ["t-\(t1)", "t-\(t2)"])
        guard case .turn(let a) = e[0] else { Issue.record("shape"); return }
        #expect(a.toolCalls == 0)
    }

    @Test func oldServerWithoutToolCallsKeepsTheSingleEntryAndChip() throws {
        let t = try turn(["id": .string("o"), "instruction": .string("hi"), "assistantText": .string("done"), "toolCallCount": .int(2)])
        let e = Feed.entries(turns: [t], pending: [], isMetaRoot: false, showToolLog: true)
        #expect(e.map(\.id) == ["t-o"])
        guard case .turn(let f) = e[0] else { Issue.record("shape"); return }
        #expect(f.toolCalls == 2 && f.agentText == "done")
    }

    @Test func questionFallbackMovesToTheTailAndACardMakesNoTail() throws {
        let q: JSONValue = .object(["id": .string("qq"), "question": .string("?"), "choices": .array([.string("x")])])
        let call: JSONValue = .object(["callId": .string("c1"), "name": .string("Grep"), "status": .string("Completed"), "round": .int(0)])
        let t = try turn(["id": .string("q1"), "question": q, "toolCalls": .array([call])])
        let e = Feed.entries(turns: [t], pending: [], isMetaRoot: false, showToolLog: true)
        #expect(e.map(\.id) == ["t-q1", "c-q1-c1", "a-q1"])
        guard case .tail(let tail) = e[2] else { Issue.record("tail"); return }
        #expect(tail.question?.id == "qq") // no `a2ui` (an old server): the S6.d4 note
        #expect(lowestVisibleOpenQuestion(visibleIds: e.map(\.id), turns: [t], busyTurns: []) == nil)
        // C34c: with its card the question is the surface only; the tail exists only for assistant text.
        let card: JSONValue = .object(["surfaceId": .string("dyson_question_qq"), "questionId": .string("qq")])
        let withCard = try turn(["id": .string("q1"), "question": q, "toolCalls": .array([call]), "a2ui": card])
        let c = Feed.entries(turns: [withCard], pending: [], isMetaRoot: false, showToolLog: true)
        #expect(c.map(\.id) == ["t-q1", "c-q1-c1", "k-q1"])
        #expect(lowestVisibleOpenQuestion(visibleIds: c.map(\.id), turns: [withCard], busyTurns: []) == "qq")
    }

    @Test func chipsFollowTheirTurnAndOrphansGoBeforePending() throws {
        let a = try turn(["id": .string("a"), "instruction": .string("a")]), b = try turn(["id": .string("b"), "instruction": .string("b")])
        let chips = [
            AgentChip(id: "c1", subagentId: 1, title: "one", afterTurnId: "a"),
            AgentChip(id: "c2", subagentId: 2, title: nil, afterTurnId: nil),
            AgentChip(id: "c3", subagentId: 3, title: nil, afterTurnId: "gone"),
        ]
        let e = Feed.entries(turns: [a, b], pending: [PendingSend(clientMessageId: "m1", text: "x")], isMetaRoot: true, chips: chips)
        #expect(e.map(\.id) == ["t-a", "agent:c1", "t-b", "agent:c2", "agent:c3", "p-m1"])
    }
}
