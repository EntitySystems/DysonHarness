import SwiftUI

// SubagentTasks and TreeDiagram (Dyson group), plus the SubagentTasks card logic (port of Android `SubagentCard.kt`).

/// What a SubagentTasks row shows (port of `DysonA2uiSubagentTasks.Build`), derived from the C21 agent tree: "Agent #N not found.",
/// "Agent #N was stopped.", title "Agent" when blank, X/N pill.
nonisolated enum SubagentCard: Equatable, Sendable {
    /// Card text instead of a row: the agent is not in the tree, or it was stopped.
    case note(agentId: Int, stopped: Bool)
    case row(SubagentRow)

    /// First node with `subagentId == agentId` anywhere in the tree (depth first), or nil.
    static func find(_ agents: [AgentNodeDto], _ agentId: Int) -> AgentNodeDto? {
        for a in agents {
            if a.subagentId == agentId { return a }
            if let hit = find(a.children, agentId) { return hit }
        }
        return nil
    }

    /// Card for `agentId` in `agents`; a missing agent is a "not found" note. Never throws.
    static func build(_ agents: [AgentNodeDto], _ agentId: Int) -> SubagentCard { of(find(agents, agentId), agentId) }

    static func of(_ node: AgentNodeDto?, _ agentId: Int? = nil) -> SubagentCard {
        let id = agentId ?? node?.subagentId ?? 0
        guard let node else { return .note(agentId: id, stopped: false) }
        if node.status == "Stopped" { return .note(agentId: id, stopped: true) }
        return .row(SubagentRow(
            agentId: id, title: (node.title?.isBlank ?? true) ? "Agent" : node.title!, status: node.status,
            // Same one-field rule as the desktop (the latest turn is not read).
            isRunning: node.status == "Active", complete: node.todoDone ?? 0, total: node.todoTotal ?? 0, openId: node.id,
            children: node.children))
    }
}

nonisolated struct SubagentRow: Equatable, Sendable {
    let agentId: Int
    let title: String
    let status: String
    let isRunning: Bool
    let complete: Int
    let total: Int
    /// The session the row opens (C21 `id`, for `onOpenAgent`).
    let openId: String
    let children: [AgentNodeDto]
    var pill: String { "\(complete)/\(total)" }
}

// MARK: SubagentTasks

struct A2uiSubagentTasks: View {
    let node: A2uiNode

    var body: some View {
        let id = node.literalInt("agentId") ?? node.number("agentId").flatMap { $0.isFinite && abs($0) < 1e9 ? Int($0.rounded()) : nil } ?? 0
        A2uiAgentCard(node: node, card: SubagentCard.build(node.ctx.agents, id)).a2uiOutlined()
    }
}

struct A2uiAgentCard: View {
    let node: A2uiNode
    let card: SubagentCard
    @State private var open = false

    var body: some View {
        switch card {
        case .note(let agentId, let stopped):
            Text(L(stopped ? "a2ui_agent_stopped" : "a2ui_agent_not_found", String(agentId)))
                .font(.footnote).foregroundStyle(.secondary)
        case .row(let r):
            VStack(alignment: .leading, spacing: 2) {
                Button { node.ctx.onOpenAgent(r.openId) } label: {
                    HStack(spacing: 8) {
                        if r.isRunning { ProgressView().controlSize(.small).accessibilityHidden(true) }
                        Text(verbatim: r.title).font(.subheadline).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                        Text(verbatim: "#\(r.agentId)").font(.caption2).foregroundStyle(.secondary)
                        Text(verbatim: r.pill).font(.caption2)
                            .padding(.horizontal, 8).padding(.vertical, 2)
                            .background(Color(uiColor: .tertiarySystemFill), in: Capsule())
                    }
                    .frame(minHeight: 44)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityElement(children: .combine)
                .accessibilityIdentifier("a2ui:SubagentTasks.row")
                if !r.children.isEmpty {
                    Button(open ? L("a2ui_hide_agents") : r.children.count == 1 ? L("a2ui_show_one_agent")
                           : L("a2ui_show_agents", String(r.children.count))) { open.toggle() }
                        .buttonStyle(.borderless)
                        .font(.footnote)
                        .frame(minHeight: 44)
                    if open {
                        VStack(alignment: .leading, spacing: 0) {
                            ForEach(r.children) { c in A2uiAgentCard(node: node, card: SubagentCard.of(c)) }
                        }
                        .padding(.leading, 16)
                    }
                }
            }
        }
    }
}

// MARK: TreeDiagram

/// TreeLayout port: fixed cards at layout positions over a Canvas of elbow links; scrolls in 2D (max 480 pt tall).
struct A2uiTreeDiagram: View {
    let node: A2uiNode

    var body: some View {
        let layout = TreeLayoutBuilder.build(node.value("nodes"), horizontal: node.string("flow") == "horizontal")
        let title = node.string("title")
        VStack(alignment: .leading, spacing: 6) {
            if !title.isBlank { Text(verbatim: title).font(.headline).accessibilityAddTraits(.isHeader) }
            if layout.message != nil {
                Text(L("a2ui_empty_tree")).font(.footnote).foregroundStyle(.secondary)
            } else {
                ScrollView([.horizontal, .vertical]) { diagram(layout) }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .frame(height: min(CGFloat(layout.height), 480))
            }
        }
    }

    private func diagram(_ layout: TreeLayout) -> some View {
        ZStack(alignment: .topLeading) {
            Canvas { gc, _ in
                for pts in layout.links {
                    var p = Path()
                    p.addLines(pts)
                    gc.stroke(p, with: .color(.secondary), lineWidth: 1.5)
                }
            }
            .accessibilityHidden(true)
            ForEach(Array(layout.cards.enumerated()), id: \.offset) { _, c in
                card(c).offset(x: c.x, y: c.y)
            }
        }
        .frame(width: CGFloat(layout.width), height: CGFloat(layout.height), alignment: .topLeading)
    }

    private func card(_ c: TreeCard) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(verbatim: c.title).font(.subheadline.weight(.semibold)).lineLimit(2)
            if let t = c.text { Text(verbatim: t).font(.caption).lineLimit(3) }
            if !c.tags.isEmpty {
                A2uiWrapLayout(gap: 4) {
                    ForEach(Array(c.tags.enumerated()), id: \.offset) { _, t in
                        let color: Color = t.color == "red" ? .red : t.color == "green" ? .green : DysonTheme.accent
                        Text(verbatim: t.label).font(.caption2).foregroundStyle(color)
                            .padding(.horizontal, 6).padding(.vertical, 1)
                            .overlay(Capsule().stroke(color))
                    }
                }
            }
        }
        .padding(8)
        .frame(width: CGFloat(TreeLayoutBuilder.cardW), height: CGFloat(TreeLayoutBuilder.cardH), alignment: .topLeading)
        .background(Color(uiColor: .secondarySystemBackground), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Color.secondary.opacity(0.35)))
        .clipped()
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("a2ui:TreeDiagram.card")
    }
}
