import SwiftUI

extension MetaPanelModel {
    /// The UI half of a target's batch (a plan target whose sheet is closed reads as idle).
    func commentUi(_ target: CommentTarget) -> CommentUi {
        target == .session ? chatComments : planSheet?.comments ?? CommentUi()
    }
}

/// S10.f3 (plan) and S6.j (chat): the pending rows with Edit / Remove, Discard all (confirmed), the inline error and Send (N).
struct PendingCommentsCard: View {
    let model: MetaPanelModel
    let target: CommentTarget

    var body: some View {
        let items = model.drafts(target)
        let ui = model.commentUi(target)
        VStack(spacing: 8) {
            ViewThatFits(in: .vertical) {
                rows(items, ui)
                ScrollView { rows(items, ui) }
            }
            HStack {
                Button(L("plan_comment_discard"), role: .destructive) { model.discardRequest(target) }
                    .frame(minHeight: 44)
                    .disabled(ui.sending)
                    .accessibilityIdentifier("S10.f3.discard")
                Spacer()
            }
            if ui.sendError {
                Text(L("plan_comment_error"))
                    .font(.footnote)
                    .foregroundStyle(.red)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .accessibilityIdentifier(target == .session ? "S6.j.error" : "S10.f.error")
            }
            Button { model.commentsSend(target) } label: {
                HStack(spacing: 8) {
                    if ui.sending { ProgressView().tint(.white).accessibilityHidden(true) }
                    Text(L("plan_comment_send", String(items.count)))
                }
                .frame(maxWidth: .infinity, minHeight: 44)
            }
            .buttonStyle(.borderedProminent)
            .disabled(ui.sending || items.isEmpty)
            .accessibilityIdentifier(target == .session ? "S6.j.send" : "S10.f.send")
        }
        .confirmationDialog(
            L("plan_comment_discard_title", String(items.count)),
            isPresented: Binding(get: { ui.confirmDiscard }, set: { if !$0 { model.discardCancel(target) } }), titleVisibility: .visible
        ) {
            Button(L("plan_comment_discard_confirm"), role: .destructive) { model.discardConfirm(target) }
                .accessibilityIdentifier("S10.f3.discard.confirm")
            Button(L("common_cancel"), role: .cancel) { model.discardCancel(target) }
        }
    }

    private func rows(_ items: [CommentItem], _ ui: CommentUi) -> some View {
        VStack(spacing: 0) {
            ForEach(items) { item in
                HStack(alignment: .top, spacing: 4) {
                    VStack(alignment: .leading, spacing: 4) {
                        if target == .session {
                            Text(L(item.fromAgent ? "chat_comment_from_agent" : "chat_comment_from_user"))
                                .font(.caption.weight(.semibold))
                                .foregroundStyle(DysonTheme.accent)
                                .accessibilityIdentifier("S10.f3.from")
                        }
                        Text(item.excerpt).font(.footnote).italic().foregroundStyle(.secondary).lineLimit(2)
                        Text(item.text).font(.subheadline).lineLimit(3)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    Button { model.commentEdit(target, id: item.id) } label: { Image(systemName: "pencil").frame(width: 44, height: 44) }
                        .accessibilityLabel(L("plan_comment_edit"))
                        .accessibilityIdentifier("S10.f3.edit")
                    Button { model.commentRemove(target, id: item.id) } label: { Image(systemName: "trash").frame(width: 44, height: 44) }
                        .accessibilityLabel(L("plan_comment_remove"))
                        .accessibilityIdentifier("S10.f3.remove")
                }
                .buttonStyle(.borderless)
                .disabled(ui.sending)
                .padding(.vertical, 6)
                .accessibilityIdentifier("S10.f3.row")
                Divider()
            }
        }
        .region("S10.f3")
    }
}

/// S10.f2 (also the S6.d8 chat editor): quote, a 3-8 line field focused on open, Cancel and Add / Save; refused while blank or
/// when the batched message would pass the send limit.
struct CommentEditorSheet: View {
    let model: MetaPanelModel
    let target: CommentTarget
    @FocusState private var focused: Bool

    var body: some View {
        if let editor = model.commentUi(target).editor {
            let tooLong = model.tooLong(target, editor: editor)
            let editing = editor.editingId != nil
            NavigationStack {
                Form {
                    Section(L("plan_comment_quote_label")) {
                        Text(editor.quote).font(.callout).italic().lineLimit(6).accessibilityIdentifier("S10.f2.quote")
                    }
                    Section {
                        TextField(
                            L("plan_comment_field_label"), text: Binding(get: { editor.text }, set: { model.editorChange(target, text: $0) }),
                            axis: .vertical
                        )
                        .lineLimit(3...8)
                        .focused($focused)
                        .accessibilityIdentifier("S10.f2.field")
                        if tooLong {
                            Text(L("plan_comment_too_long")).font(.footnote).foregroundStyle(.red).accessibilityIdentifier("S10.f2.error")
                        }
                    }
                }
                .navigationTitle(L(editing ? "plan_comment_edit_title" : target == .session ? "chat_comment_title" : "plan_comment_title"))
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .cancellationAction) {
                        Button(L("common_cancel")) { model.editorCancel(target) }.accessibilityIdentifier("S10.f2.cancel")
                    }
                    ToolbarItem(placement: .confirmationAction) {
                        Button(L(editing ? "plan_comment_save" : "plan_comment_add")) { model.editorAdd(target) }
                            .disabled(editor.text.isBlank || tooLong)
                            .accessibilityIdentifier("S10.f2.add")
                    }
                }
                .onAppear { focused = true }
            }
            .presentationDetents([.medium, .large])
            .region("S10.f2")
        }
    }
}

extension View {
    /// Presents the S10.f2 editor of `target` while one is open; swiping it away cancels.
    func commentEditor(_ model: MetaPanelModel?, _ target: CommentTarget) -> some View {
        sheet(isPresented: Binding(
            get: { model?.commentUi(target).editor != nil },
            set: { if !$0 { model?.editorCancel(target) } })
        ) {
            if let model { CommentEditorSheet(model: model, target: target) }
        }
    }

    /// A transient confirmation (`plan_comment_sent`, `plan_build_sent`) at the top, shown once per change of `trigger`.
    func transientNotice<T: Equatable>(_ text: String, trigger: T) -> some View {
        modifier(TransientNotice(text: text, trigger: trigger))
    }
}

private struct TransientNotice<T: Equatable>: ViewModifier {
    let text: String
    let trigger: T
    @State private var shown = false

    func body(content: Content) -> some View {
        content
            .overlay(alignment: .top) {
                if shown {
                    Text(text)
                        .font(.subheadline.weight(.medium))
                        .padding(.horizontal, 14)
                        .padding(.vertical, 8)
                        .background(.regularMaterial, in: Capsule())
                        .padding(.top, 8)
                        .transition(.opacity)
                        .accessibilityIdentifier("S0.notice")
                }
            }
            .onChange(of: trigger) {
                UIAccessibility.post(notification: .announcement, argument: text)
                withAnimation { shown = true }
            }
            .task(id: shown) {
                guard shown else { return }
                try? await Task.sleep(for: .seconds(3))
                withAnimation { shown = false }
            }
    }
}
