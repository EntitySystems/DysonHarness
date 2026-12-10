import Foundation

/// One user bubble of a turn: the instruction (with its image chip) or one injected comment.
nonisolated struct FeedBubble: Equatable, Sendable {
    var text: String
    var imageCount: Int
    var images: [TurnImageDto]
    var isComment: Bool
}

/// What one turn shows: user bubbles, the agent message, the question fallback note and (classic sessions) the tool-count chip.
nonisolated struct FeedTurn: Equatable, Sendable {
    var turn: TurnDto
    var bubbles: [FeedBubble]
    /// `assistantText` (markdown decision is the view's: `kind`); nil when blank or hidden.
    var agentText: String?
    /// C34c: set only for a question turn without `a2ui` (an old server): the S6.d4 fallback note. A question with `a2ui` is drawn
    /// by its surface (S6.k) only.
    var question: QuestionDto?
    /// `conv_tool_calls` chip count; 0 = no chip.
    var toolCalls: Int
}

/// S6.d7: a drone the Meta root started, shown after `afterTurnId` (the newest turn when it arrived; nil = no turn yet). Live-only.
nonisolated struct AgentChip: Equatable, Sendable, Identifiable {
    var id: String
    var subagentId: Int
    var title: String?
    var afterTurnId: String?
}

/// One item of the feed. `id` is stable (Android keys): `t-<turnId>`, `p-<clientMessageId>`, `i-<turn>-<round>`, `c-<turn>-<callId>`,
/// `h-<turn>`, `a-<turn>` (tail of a split turn), `k-<turn>` (A2UI surface), `agent:<id>`.
nonisolated enum FeedEntry: Equatable, Sendable, Identifiable {
    /// A whole turn, or (split turn, tool log on) only its user bubbles.
    case turn(FeedTurn)
    case pending(PendingSend)
    /// S6.d10: the message actions of a Meta turn, right under it (`x-<turnId>`).
    case actions(turnId: String, actions: [ActionDto])
    /// S6.d9i: the assistant text of one round (several texts of a round are joined).
    case interim(turnId: String, round: Int, text: String)
    /// S6.d9a / S6.d9b.
    case call(turnId: String, call: ToolCallDto)
    /// S6.d9h: `toggleable` on a completed turn that is not the newest; also carries the omitted-calls note.
    case logHeader(turnId: String, count: Int, omitted: Int, expanded: Bool, toggleable: Bool)
    /// S6.d3 + S6.d4 of a split turn (agent text, question fallback note).
    case tail(FeedTurn)
    /// S6.k (C34): the turn's A2UI surface, raw, after the turn's own items and before its actions.
    case surface(turnId: String, surface: JSONValue)
    case chip(AgentChip)

    var id: String {
        switch self {
        case .turn(let t): "t-" + t.turn.id
        case .pending(let p): "p-" + p.clientMessageId
        case .actions(let id, _): "x-" + id
        case .interim(let t, let r, _): "i-\(t)-\(r)"
        case .call(let t, let c): "c-\(t)-\(c.callId)"
        case .logHeader(let t, _, _, _, _): "h-" + t
        case .tail(let t): "a-" + t.turn.id
        case .surface(let t, _): "k-" + t
        case .chip(let c): "agent:" + c.id
        }
    }
}

nonisolated enum Feed {
    /// Hidden DisplayInfo text (the voice summary of a Meta turn).
    static let spokenPrefix = "[spoken] "

    /// Calls kept per turn by the server (`toolCalls`); the rest is the omitted note.
    static let toolCallCap = 300

    /// The feed in order: turns that make a bubble (an empty turn renders nothing), then the pending sends.
    /// `showToolLog` (classic sessions and agent logs, never the Meta root): a turn with tool calls or interim texts is split into
    /// head, per round the interim text then its calls (or only the S6.d9h header for an older completed turn not in
    /// `expandedTurnLogs`), then the tail. An old server (no `toolCalls`) keeps the single entry with its count chip.
    /// `chips` follow the turn they are anchored to; orphans come before the pending sends.
    static func entries(
        turns: [TurnDto], pending: [PendingSend], isMetaRoot: Bool,
        chips: [AgentChip] = [], showToolLog: Bool = false, expandedTurnLogs: Set<String> = []
    ) -> [FeedEntry] {
        if turns.isEmpty && pending.isEmpty { return [] }
        let ids = Set(turns.map(\.id))
        let byTurn = Dictionary(grouping: chips.filter { $0.afterTurnId.map(ids.contains) ?? false }, by: { $0.afterTurnId ?? "" })
        let orphans = chips.filter { !($0.afterTurnId.map(ids.contains) ?? false) }
        let newest = turns.last?.id
        var out: [FeedEntry] = []
        for t in turns {
            var bubbles: [FeedBubble] = []
            if !(t.instruction ?? "").isBlank || t.imageCount > 0 {
                bubbles.append(FeedBubble(text: t.instruction ?? "", imageCount: t.imageCount, images: t.images, isComment: false))
            }
            if isMetaRoot {
                for c in t.comments where !c.isBlank { bubbles.append(FeedBubble(text: c, imageCount: 0, images: [], isComment: true)) }
            }
            var agent = t.assistantText
            if let a = agent, a.isBlank || a.hasPrefix(spokenPrefix) { agent = nil }
            // C34c: the question is drawn through `a2ui`; without one (an old server) only the fallback note shows.
            let fallback = t.a2ui == nil ? t.question : nil
            let interim = Dictionary(grouping: t.interimTexts.filter { !$0.text.isBlank }, by: \.round).mapValues { $0.map(\.text).joined(separator: "\n\n") }
            if showToolLog && (!t.toolCalls.isEmpty || !interim.isEmpty) {
                out.append(.turn(FeedTurn(turn: t, bubbles: bubbles, agentText: nil, question: nil, toolCalls: 0)))
                let count = max(t.toolCallCount, t.toolCalls.count)
                let toggleable = count > 0 && t.completedUtc != nil && t.id != newest
                let expanded = !toggleable || expandedTurnLogs.contains(t.id)
                let omitted = max(t.toolCallCount - t.toolCalls.count, 0)
                if toggleable || omitted > 0 {
                    out.append(.logHeader(turnId: t.id, count: count, omitted: omitted, expanded: expanded, toggleable: toggleable))
                }
                if expanded {
                    let calls = Dictionary(grouping: t.toolCalls, by: \.round)
                    for round in Set(interim.keys).union(calls.keys).sorted() {
                        if let text = interim[round] { out.append(.interim(turnId: t.id, round: round, text: text)) }
                        for c in calls[round] ?? [] { out.append(.call(turnId: t.id, call: c)) }
                    }
                }
                if agent != nil || fallback != nil {
                    out.append(.tail(FeedTurn(turn: t, bubbles: [], agentText: agent, question: fallback, toolCalls: 0)))
                }
            } else {
                let chip = !isMetaRoot ? t.toolCallCount : 0
                if !(bubbles.isEmpty && agent == nil && fallback == nil && chip == 0) {
                    out.append(.turn(FeedTurn(turn: t, bubbles: bubbles, agentText: agent, question: fallback, toolCalls: chip)))
                }
            }
            // S6.k: the surface follows the turn's own items (a snapshot without `a2ui` drops it).
            if let s = t.a2ui { out.append(.surface(turnId: t.id, surface: s)) }
            // S6.d10: the message actions of a Meta turn sit right under it, before any agent chip.
            if isMetaRoot && !t.actions.isEmpty { out.append(.actions(turnId: t.id, actions: t.actions)) }
            for c in byTurn[t.id] ?? [] { out.append(.chip(c)) }
        }
        return out + orphans.map { .chip($0) } + pending.map { .pending($0) }
    }
}

/// A2UI: what the feed knows about the question a surface is bound to (C34 `questionId`). Bound = the surface names a question;
/// answered = that question has an answer in `turns`, in the surface's own `embeddedQuestions` (an embedded turn omits `question`),
/// or in `answeredHere` (question ids this phone's action answered, or the server said were already answered).
nonisolated func a2uiBinding(surface: JSONValue, turns: [TurnDto], answeredHere: Set<String> = []) -> (questionBound: Bool, answered: Bool) {
    guard let id = surface["questionId"]?.string else { return (false, false) }
    let embeddedAnswered = surface["embeddedQuestions"]?.array?.contains { $0["id"]?.string == id && $0["answer"]?.object != nil } ?? false
    return (true, answeredHere.contains(id) || embeddedAnswered || turns.contains { $0.question?.id == id && $0.question?.isOpen == false })
}

/// The S6.k2 text of a failed `SubmitA2uiAction`; nil = refetch the turn instead (answered elsewhere first). An old server (no method)
/// gives `a2ui_feature_unavailable`; a server message (`checks_failed: ...`, `not_question_bound`) is the text after `HubException:`.
nonisolated func a2uiActionErrorText(_ error: Error) -> String? {
    guard let e = error as? HubError else { return L("common_server_error") }
    switch e {
    case .server(let m):
        if m.localizedCaseInsensitiveContains("already answered") { return nil }
        if e.isMissingMethod { return L("a2ui_feature_unavailable") }
        var text = (m.range(of: "HubException:", options: .backwards).map { String(m[$0.upperBound...]) } ?? m)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        while text.hasSuffix(".") { text.removeLast() }
        return text.isEmpty ? L("common_server_error") : text
    case .closed:
        return L("share_error_offline")
    default:
        return L("common_server_error")
    }
}

nonisolated extension String {
    var isBlank: Bool { allSatisfy(\.isWhitespace) }
}

nonisolated extension QuestionDto {
    var isOpen: Bool { answer == nil }
}

/// The lowest open (unanswered, action not in flight) question card among the visible feed items, by question id; nil if none.
/// The card is the turn's A2UI surface (`k-<turnId>`) bound to the turn's question (C34c). `busyTurns`: turn ids whose action is
/// in flight. The primary-action rule: while one shows, the composer Send is demoted.
nonisolated func lowestVisibleOpenQuestion(visibleIds: [String], turns: [TurnDto], busyTurns: Set<String>) -> String? {
    var byKey: [String: String] = [:]
    for t in turns {
        if let q = t.question, q.isOpen, t.a2ui?["questionId"]?.string == q.id, !busyTurns.contains(t.id) { byKey["k-" + t.id] = q.id }
    }
    return visibleIds.compactMap { byKey[$0] }.last
}
