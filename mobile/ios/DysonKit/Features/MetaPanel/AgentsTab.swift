import SwiftUI

/// S10.c: one S10.c1 card per root agent, each with its S10.c2 nested rows (at most 3 until "Show all").
struct AgentsTab: View {
    static let nestedVisible = 3

    let panel: MetaPanelModel
    let agents: [AgentNodeDto]
    let onOpenAgent: (AgentNodeDto) -> Void

    var body: some View {
        ScrollView {
            LazyVStack(spacing: 12) {
                ForEach(agents) { a in
                    VStack(spacing: 0) {
                        AgentCard(agent: a, expanded: panel.expandedCards.contains(a.id), onToggle: { panel.toggleActivity(a.id) }) {
                            onOpenAgent(a)
                        }
                        nested(a)
                    }
                    .background(Color(.secondarySystemBackground), in: RoundedRectangle(cornerRadius: 14))
                }
            }
            .padding(12)
        }
        .region("S10.c")
    }

    @ViewBuilder private func nested(_ parent: AgentNodeDto) -> some View {
        if !parent.children.isEmpty {
            let all = panel.expandedNested.contains(parent.id)
            let shown = all ? parent.children : Array(parent.children.prefix(Self.nestedVisible))
            VStack(spacing: 0) {
                ForEach(shown) { c in
                    Divider().padding(.leading, 16)
                    AgentNestedRow(agent: c, parentModelLabel: parent.modelLabel) { onOpenAgent(c) }
                }
                if parent.children.count > Self.nestedVisible {
                    Divider().padding(.leading, 16)
                    Button { panel.toggleNested(parent.id) } label: {
                        Text(all ? L("meta_agents_show_less") : L("meta_agents_show_all", String(parent.children.count)))
                            .font(.footnote.weight(.medium))
                            .frame(maxWidth: .infinity, minHeight: 44)
                    }
                    .buttonStyle(.plain)
                    .foregroundStyle(DysonTheme.accent)
                    .accessibilityIdentifier("S10.c2.more")
                }
            }
            .padding(.bottom, 4)
            .region("S10.c2")
        }
    }
}
