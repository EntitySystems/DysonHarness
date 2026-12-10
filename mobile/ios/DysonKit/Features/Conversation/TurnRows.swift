import SwiftUI

/// One feed item: a turn's user bubbles, agent message and question card (S6.d4), a pending send (S6.d5 / S6.d6), the S6.d9 tool
/// log rows (classic sessions and agent logs) or an S6.d7 agent chip (Meta root).
struct FeedEntryRow: View {
    let entry: FeedEntry
    let model: ConversationModel
    /// The card that owns the primary action (`lowestVisibleOpenQuestion`), nil if none.
    let primaryQuestionId: String?
    /// The Meta root's panel (chips, S6.d8 comments); nil elsewhere.
    var panel: MetaPanelModel?
    /// Opens an agent's log (A2UI SubagentTasks).
    var onOpenAgent: (AgentNodeDto) -> Void = { _ in }

    /// S6.d8: Meta-root bubbles are commentable when a send path is wired (never on agent logs).
    private func commenter(_ turnId: String, fromAgent: Bool) -> ((String) -> Void)? {
        guard let panel, panel.commentsEnabled, model.isMetaRoot, !model.readOnly else { return nil }
        return { panel.commentStart(.session, selected: $0, turnId: turnId, fromAgent: fromAgent) }
    }

    var body: some View {
        switch entry {
        case .interim(_, _, let text):
            MarkdownText(text: text)
                .font(.callout)
                .foregroundStyle(.secondary)
                .textSelection(.enabled)
                .padding(.horizontal, 16)
                .padding(.vertical, 6)
                .region("S6.d9i")
        case .call(let turnId, let c):
            ToolCallRow(turnId: turnId, call: c, log: model.toolLog)
        case .logHeader(let turnId, let count, let omitted, let expanded, let toggleable):
            ToolLogHeader(count: count, omitted: omitted, expanded: expanded, toggleable: toggleable) { model.toggleTurnLog(turnId) }
        case .chip(let c):
            AgentStartedChip(chip: c) { panel?.openAgent(c.id) }
        case .turn(let t), .tail(let t):
            VStack(spacing: 0) {
                ForEach(Array(t.bubbles.enumerated()), id: \.offset) { _, b in
                    UserBubble(text: b.text, imageCount: b.imageCount, images: b.images, onComment: commenter(t.turn.id, fromAgent: false))
                        .region("S6.d2")
                }
                if t.agentText != nil || t.toolCalls > 0 {
                    AgentMessage(turn: t.turn, text: t.agentText, toolCalls: t.toolCalls, onComment: commenter(t.turn.id, fromAgent: true))
                }
                if let q = t.question {
                    // Own container (hidden spacer + card) so S6.d4 does not replace the card's S7 identifier.
                    ZStack {
                        Color.clear.frame(width: 0, height: 0).accessibilityHidden(true)
                        QuestionCardView(
                            card: model.card(for: q), isPrimary: primaryQuestionId == q.id, submitting: model.submitting.contains(q.id),
                            hasError: model.questionErrors.contains(q.id), interactive: !model.readOnly
                        ) { selected, custom in
                            guard !model.readOnly else { return }
                            Task { await model.submit(questionId: q.id, selected: selected, customText: custom) }
                        }
                    }
                    .padding(.horizontal, 12)
                    .padding(.vertical, 4)
                    .region("S6.d4")
                }
            }
        case .pending(let p):
            PendingBubble(send: p) { _ = model.composer.retry(p.clientMessageId) }
        case .actions(_, let a):
            ActionGrid(actions: a, files: model.files)
        case .surface(let turnId, let s):
            SurfaceRow(turnId: turnId, surface: s, model: model, panel: panel, onOpenAgent: onOpenAgent)
        }
    }
}

/// S6.k: one A2UI surface of a turn, with the context the conversation model builds for it.
private struct SurfaceRow: View {
    let turnId: String
    let surface: JSONValue
    let model: ConversationModel
    let panel: MetaPanelModel?
    let onOpenAgent: (AgentNodeDto) -> Void
    @Environment(\.openURL) private var openURL

    var body: some View {
        let open = openURL
        var ctx = model.a2uiContext(turnId: turnId, surface: surface) { open($0) }
        let agents = panel?.agents.value ?? []
        ctx.agents = agents
        ctx.onOpenAgent = { id in if let a = AgentNodeDto.find(agents, id: id) { onOpenAgent(a) } }
        return A2uiSurface(dto: surface, turnId: turnId, ctx: ctx)
            .padding(.horizontal, 16)
            .padding(.vertical, 6)
    }
}

/// S6.d7: one-line "Drone #N started · title" chip; a tap opens S10 on Agents with that card expanded.
private struct AgentStartedChip: View {
    let chip: AgentChip
    let onOpen: () -> Void

    var body: some View {
        let id = String(chip.subagentId)
        let text = chip.title.flatMap { $0.isBlank ? nil : $0 }.map { L("conv_agent_started", id, $0) } ?? L("conv_agent_started_untitled", id)
        Button(action: onOpen) {
            Label(text, systemImage: "paperplane.circle")
                .font(.footnote.weight(.medium))
                .lineLimit(1)
                .frame(minHeight: 32)
        }
        .buttonStyle(.bordered)
        .buttonBorderShape(.capsule)
        .controlSize(.small)
        .frame(minHeight: 44)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 12)
        .accessibilityHint(L("conv_agent_started_open"))
        .accessibilityIdentifier("S6.d7")
    }
}
