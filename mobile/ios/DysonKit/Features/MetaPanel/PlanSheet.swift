import SwiftUI

/// S10.f: the plan body (selectable, with the Comment menu and action), the Comment header button, the pending toggle with the
/// S10.f3 list, the S10.f2 editor and the F55 Build button floating at the bottom.
struct PlanSheet: View {
    let panel: MetaPanelModel
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        if let sheet = panel.planSheet {
            let target = CommentTarget.plan(sheet.planId)
            let ui = sheet.comments
            let pending = panel.drafts(target).count
            NavigationStack {
                ScrollView {
                    VStack(alignment: .leading, spacing: 16) {
                        HStack(spacing: 8) {
                            PlanIdPill(id: sheet.planId)
                            if let s = panel.planSheetStatus, !s.isBlank {
                                PlanStatusGlyph(status: s)
                                Text(planStatusLabel(s)).font(.caption).foregroundStyle(.secondary)
                            }
                        }
                        if panel.commentsEnabled && ui.showPending && pending > 0 {
                            PendingCommentsCard(model: panel, target: target)
                                .padding(12)
                                .background(Color(.secondarySystemBackground), in: RoundedRectangle(cornerRadius: 14))
                        }
                        bodyView(sheet, target)
                    }
                    .padding(16)
                    .padding(.bottom, 72)
                }
                .navigationTitle(sheet.title.isBlank ? L("meta_plans_untitled") : sheet.title)
                .navigationBarTitleDisplayMode(.inline)
                .toolbar { toolbar(sheet, ui, pending) }
                .safeAreaInset(edge: .bottom) { build(sheet) }
            }
            .commentEditor(panel, target)
            .transientNotice(L("plan_comment_sent"), trigger: ui.sentNotice)
            .transientNotice(L("plan_build_sent"), trigger: sheet.buildNotice)
            .region("S10.f")
        }
    }

    @ViewBuilder private func bodyView(_ sheet: PlanSheetState, _ target: CommentTarget) -> some View {
        switch sheet.body {
        case .loading:
            ProgressView().accessibilityLabel(L("common_loading")).frame(maxWidth: .infinity, minHeight: 120)
        case .failed:
            InlineErrorRow(message: L("meta_plan_load_error")) { panel.retryPlan() }
        case .ready(let md):
            SelectableTextView(
                text: SelectableTextView.markdown(md),
                onComment: panel.commentsEnabled ? { panel.commentStart(target, selected: $0) } : nil)
                .frame(maxWidth: .infinity, alignment: .leading)
                .accessibilityIdentifier("S10.f.body")
        }
    }

    @ToolbarContentBuilder private func toolbar(_ sheet: PlanSheetState, _ ui: CommentUi, _ pending: Int) -> some ToolbarContent {
        ToolbarItem(placement: .cancellationAction) {
            Button(L("common_close")) { panel.dismissPlan(); dismiss() }
        }
        if panel.commentsEnabled {
            ToolbarItemGroup(placement: .primaryAction) {
                if pending > 0 {
                    Button { panel.pendingToggle(.plan(sheet.planId)) } label: {
                        Label(L("plan_comment_pending", String(pending)), systemImage: "tray.full")
                            .labelStyle(.titleAndIcon)
                    }
                    .accessibilityValue(L(ui.showPending ? "meta_panel_state_open" : "meta_panel_state_closed"))
                    .accessibilityIdentifier("S10.f.pending")
                }
                Button { panel.commentHeader() } label: { Label(L("plan_comment_action"), systemImage: "text.bubble") }
                    .disabled(ui.sending || !isReady(sheet))
                    .accessibilityIdentifier("S10.f.comment")
            }
        }
    }

    private func isReady(_ s: PlanSheetState) -> Bool { if case .ready = s.body { true } else { false } }

    /// F55: idle "Build plan", sending (spinner), requested (disabled), failed (error above, Build again).
    @ViewBuilder private func build(_ sheet: PlanSheetState) -> some View {
        if panel.planBuildShown {
            VStack(spacing: 6) {
                if sheet.build == .failed {
                    Text(L("plan_build_error")).font(.footnote).foregroundStyle(.red).accessibilityIdentifier("S10.f4.error")
                }
                Button { panel.buildPlan() } label: {
                    HStack(spacing: 8) {
                        if sheet.build == .sending { ProgressView().tint(.white).accessibilityHidden(true) }
                        else { Image(systemName: sheet.build == .requested ? "checkmark" : "hammer.fill") }
                        Text(L(sheet.build == .requested ? "plan_build_requested" : "plan_build"))
                    }
                    .font(.body.weight(.semibold))
                    .padding(.horizontal, 12)
                    .frame(minHeight: 44)
                }
                .buttonStyle(.borderedProminent)
                .buttonBorderShape(.capsule)
                .disabled(sheet.build == .sending || sheet.build == .requested)
                .accessibilityIdentifier("S10.f4.build")
            }
            .padding(.bottom, 8)
            .frame(maxWidth: .infinity)
        }
    }
}
