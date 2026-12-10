import Foundation
import Testing
@testable import DysonKit

@MainActor
struct ToolLogModelTests {
    private let t2 = "2b3c4d5e-6f7a-4b8c-9d0e-1f2a3b4c5d6e"

    private func rig(
        failing: Bool = false
    ) throws -> (ToolLogModel, Box<Call>, TurnsHolder) {
        let detail = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-tool-call"))
        let holder = TurnsHolder(turns: try TestFixtures.decode(ConversationDto.self, "hub-conversation-tool-calls").turns)
        let (repo, calls) = makeRepo { t, _ in
            if t == "GetToolCall" {
                if failing { throw HubError.server("Method does not exist") }
                return detail
            }
            return nil
        }
        return (ToolLogModel(sessionId: "s", repository: { repo }, turns: { holder.turns }), calls, holder)
    }

    final class TurnsHolder { var turns: [TurnDto]; init(turns: [TurnDto]) { self.turns = turns } }

    @Test func expandingARowFetchesItsDetailOnce() async throws {
        let (m, calls, _) = try rig()
        await m.toggle(turnId: t2, callId: "call_r0_b")?.value
        #expect(m.isExpanded(t2, "call_r0_b"))
        guard case .loaded(let dto, let pretty, let forStatus)? = m.detail(t2, "call_r0_b") else { Issue.record("not loaded"); return }
        #expect(dto.callId == "call_r0_b" && forStatus == "Failed" && pretty.contains("\n") && pretty.contains("\"command\""))
        #expect(calls.all.map(\.target) == ["GetToolCall"])
        #expect(calls.all[0].args == [.string("s"), .string(t2), .string("call_r0_b")])
        // Collapse and expand again: the loaded detail is reused.
        #expect(m.toggle(turnId: t2, callId: "call_r0_b") == nil)
        #expect(!m.isExpanded(t2, "call_r0_b"))
        #expect(m.toggle(turnId: t2, callId: "call_r0_b") == nil)
        #expect(calls.all.count == 1)
    }

    @Test func aRedactedCallIsNeverFetched() throws {
        let (m, calls, _) = try rig()
        #expect(m.toggle(turnId: t2, callId: "call_r0_c") == nil)
        #expect(m.isExpanded(t2, "call_r0_c") && m.detail(t2, "call_r0_c") == nil && calls.all.isEmpty)
    }

    @Test func aFailedOrUnsupportedFetchIsUnavailableAndRetriesOnTheNextExpand() async throws {
        let (m, calls, _) = try rig(failing: true)
        await m.toggle(turnId: t2, callId: "call_r0_a")?.value
        #expect(m.detail(t2, "call_r0_a") == .unavailable)
        m.toggle(turnId: t2, callId: "call_r0_a") // collapse
        await m.toggle(turnId: t2, callId: "call_r0_a")?.value
        #expect(calls.all.count == 2)
    }

    @Test func aStatusChangeOfAnExpandedRowRefetches() async throws {
        let (m, calls, holder) = try rig()
        await m.toggle(turnId: t2, callId: "call_r1_b")?.value // Working
        guard case .loaded(_, _, let first)? = m.detail(t2, "call_r1_b") else { Issue.record("not loaded"); return }
        #expect(first == "Working")
        var updated = holder.turns[1]
        let i = try #require(updated.toolCalls.firstIndex { $0.callId == "call_r1_b" })
        updated.toolCalls[i].status = "Completed"
        holder.turns[1] = updated
        // Same status again: nothing to do. A changed one: one more fetch, now for Completed.
        #expect(m.turnsChanged([holder.turns[0]]).isEmpty)
        let tasks = m.turnsChanged([updated])
        #expect(tasks.count == 1)
        for t in tasks { await t.value }
        guard case .loaded(_, _, let second)? = m.detail(t2, "call_r1_b") else { Issue.record("not loaded"); return }
        #expect(second == "Completed" && calls.all.count == 2)
        // Collapsed rows are not refetched.
        m.toggle(turnId: t2, callId: "call_r1_b")
        updated.toolCalls[i].status = "Failed"
        #expect(m.turnsChanged([updated]).isEmpty)
    }

    @Test func aFailedRefetchKeepsTheShownDetailAndTheNextStatusChangeTriesAgain() async throws {
        let detail = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-tool-call"))
        let holder = TurnsHolder(turns: try TestFixtures.decode(ConversationDto.self, "hub-conversation-tool-calls").turns)
        let failing = Box<Bool>()
        let (repo, calls) = makeRepo { t, _ in
            if t == "GetToolCall", !failing.all.isEmpty { throw HubError.server("boom") }
            return detail
        }
        let m = ToolLogModel(sessionId: "s", repository: { repo }, turns: { holder.turns })
        await m.toggle(turnId: t2, callId: "call_r1_b")?.value
        failing.append(true)
        var updated = holder.turns[1]
        let i = try #require(updated.toolCalls.firstIndex { $0.callId == "call_r1_b" })
        updated.toolCalls[i].status = "Completed"
        holder.turns[1] = updated
        for t in m.turnsChanged([updated]) { await t.value }
        guard case .loaded(_, _, let kept)? = m.detail(t2, "call_r1_b") else { Issue.record("detail lost"); return }
        #expect(kept == "Working")
        // Still loaded for an older status: the next change fetches again.
        updated.toolCalls[i].status = "Failed"
        holder.turns[1] = updated
        #expect(m.turnsChanged([updated]).count == 1)
        #expect(calls.all.count >= 2)
    }

    @Test func formatDuration() {
        #expect(ToolLog.formatDuration(ms: 0) == "0.0 s")
        #expect(ToolLog.formatDuration(ms: 400) == "0.4 s")
        #expect(ToolLog.formatDuration(ms: 12_000) == "12 s")
        #expect(ToolLog.formatDuration(ms: 65_000) == "1 m 05 s")
        #expect(ToolLog.formatDuration(ms: 600_000) == "10 m 00 s")
    }

    @Test func durationUsesNowForWorkingCallsAndStampsOtherwise() throws {
        let turns = try TestFixtures.decode(ConversationDto.self, "hub-conversation-tool-calls").turns
        let calls = turns[1].toolCalls
        let failed = try #require(calls.first { $0.callId == "call_r0_b" })
        #expect(ToolLog.durationMs(failed, now: Date()) == 11_600)
        let working = try #require(calls.first { $0.callId == "call_r1_b" })
        let start = try #require(DysonDate.parse(working.startedUtc))
        #expect(ToolLog.durationMs(working, now: start.addingTimeInterval(2.5)) == 2_500)
        let queued = try #require(calls.first { $0.callId == "call_r1_c" })
        #expect(ToolLog.durationMs(queued, now: Date()) == nil)
    }

    @Test func categoriesByToolName() {
        #expect(ToolLog.category("Grep") == .search)
        #expect(ToolLog.category("ReadFile") == .file)
        #expect(ToolLog.category("WriteFile") == .file)
        #expect(ToolLog.category("ShellExecute") == .shell)
        #expect(ToolLog.category("WebFetch") == .web)
        #expect(ToolLog.category("StartSubagent") == .agent)
        #expect(ToolLog.category("UpdateTodo") == .todo)
        #expect(ToolLog.category("FutureTool") == .other)
    }

    @Test func statusLabelsAndRawFallback() {
        #expect(ToolLog.statusLabel("Working") == L("tool_status_working"))
        #expect(ToolLog.statusLabel("Paused") == "Paused")
        #expect(ToolLog.statusLabel("") == "")
    }

    @Test func prettyPrintSortsKeysOrReturnsTheRawText() {
        let p = ToolLog.prettyPrintJson("{\"b\":1,\"a\":{\"z\":true}}")
        #expect(p.contains("\n") && p.range(of: "\"a\"")!.lowerBound < p.range(of: "\"b\"")!.lowerBound)
        #expect(ToolLog.prettyPrintJson("not json {") == "not json {")
        #expect(ToolLog.key("t", "c") == "t/c")
    }
}
