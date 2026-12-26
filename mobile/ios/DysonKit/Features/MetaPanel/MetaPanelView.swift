import SwiftUI

/// S10 Meta panel: header (S10.a), tabs (S10.b), the tab's list or its S10.e state, and the S10.f plan sheet. A trailing overlay
/// over S6 (ConversationView places it with a scrim); the model runs with the Meta root screen, not with the panel.
struct MetaPanelView: View {
    let panel: MetaPanelModel
    /// Agent card / nested row tap: open that agent's read-only log.
    let onOpenAgent: (AgentNodeDto) -> Void

    var body: some View {
        VStack(spacing: 0) {
            header
            tabs
            Divider()
            content
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
        .background(Color(.systemBackground))
        .sheet(isPresented: Binding(get: { panel.planSheet != nil }, set: { if !$0 { panel.dismissPlan() } })) {
            PlanSheet(panel: panel)
        }
        .region("S10")
    }

    private var header: some View {
        HStack {
            Text(L("meta_panel_title")).font(.title3.weight(.semibold)).accessibilityAddTraits(.isHeader)
            Spacer()
            Button { panel.closePanel() } label: {
                Image(systemName: "xmark").font(.body.weight(.semibold)).frame(width: 44, height: 44)
            }
            .accessibilityLabel(L("meta_panel_close"))
            .accessibilityIdentifier("S10.a.close")
        }
        .padding(.leading, 16)
        .padding(.trailing, 4)
        .padding(.top, 8)
        .region("S10.a")
    }

    private var tabs: some View {
        Picker(L("meta_panel_title"), selection: Binding(get: { panel.selectedTab }, set: { panel.selectTab($0) })) {
            tab(.agents, "meta_panel_tab_agents", panel.agentCount, "S10.b.agents")
            tab(.plans, "meta_panel_tab_plans", panel.planCount, "S10.b.plans")
            tab(.questions, "meta_panel_tab_questions", panel.questionCount, "S10.b.questions")
        }
        .pickerStyle(.segmented)
        .padding(.horizontal, 16)
        .padding(.vertical, 8)
        .region("S10.b")
    }

    private func tab(_ t: MetaTab, _ key: String, _ count: Int?, _ id: String) -> some View {
        Text(count.map { L("meta_panel_tab_count", L(key), String($0)) } ?? L(key)).tag(t).accessibilityIdentifier(id)
    }

    @ViewBuilder private var content: some View {
        switch panel.selectedTab {
        case .agents:
            state(panel.agents, "person.2", "meta_agents_empty") { AgentsTab(panel: panel, agents: $0, onOpenAgent: onOpenAgent) }
        case .plans:
            state(panel.plans, "doc.text", "meta_plans_empty") { PlansTab(panel: panel, plans: $0) }
        case .questions:
            state(panel.questions, "questionmark.bubble", "meta_questions_empty") { QuestionsTab(panel: panel, rows: $0) }
        }
    }

    /// S10.e: loading, failed (S0.b Retry) or empty; otherwise the tab's list.
    @ViewBuilder private func state<T, V: View>(
        _ value: Loadable<[T]>, _ icon: String, _ empty: String, @ViewBuilder list: ([T]) -> V
    ) -> some View {
        switch value {
        case .loading:
            ProgressView().accessibilityLabel(L("common_loading")).padding(32).region("S10.e")
        case .failed:
            InlineErrorRow(message: L("common_server_error")) { Task { await panel.retry() } }
                .padding(16)
                .region("S10.e")
        case .ready(let items) where items.isEmpty:
            EmptyStateView(id: "S10.e", systemImage: icon, title: L(empty + "_title"), message: L(empty + "_body")) { EmptyView() }
        case .ready(let items):
            list(items)
        }
    }
}

/// The trailing S10 overlay with its scrim, for S6 on a Meta root: about 85% wide, at most 420 pt; slides in (fades under Reduce Motion).
struct MetaPanelOverlay: View {
    let panel: MetaPanelModel
    let onOpenAgent: (AgentNodeDto) -> Void
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        ZStack(alignment: .trailing) {
            if panel.panelOpen {
                Color.black.opacity(0.45)
                    .ignoresSafeArea()
                    .contentShape(Rectangle())
                    .onTapGesture { close() }
                    .accessibilityElement()
                    .accessibilityLabel(L("meta_panel_close"))
                    .accessibilityAddTraits(.isButton)
                    .accessibilityAction { close() }
                    .accessibilityIdentifier("S10.scrim")
                    .transition(.opacity)
                MetaPanelView(panel: panel, onOpenAgent: onOpenAgent)
                    .containerRelativeFrame(.horizontal) { w, _ in min(420, w * 0.85) }
                    .transition(reduceMotion ? .opacity : .move(edge: .trailing))
                    .accessibilityAddTraits(.isModal)
            }
        }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.25), value: panel.panelOpen)
    }

    private func close() { panel.closePanel() }
}
