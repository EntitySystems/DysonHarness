import SwiftUI

/// S6.i: the floating pill (count + Send) at the bottom-leading corner of the Meta feed while the chat batch has items; tapping it
/// expands it upward into the S6.j card (the S10.f3 parts with the from labels). Absent at 0.
struct CommentsBubble: View {
    let panel: MetaPanelModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let items = panel.drafts(.session)
        let ui = panel.chatComments
        VStack(alignment: .leading, spacing: 8) {
            if !items.isEmpty {
                if ui.showPending {
                    PendingCommentsCard(model: panel, target: .session)
                        .padding(12)
                        .frame(maxWidth: 360, maxHeight: 360)
                        .background(Color(.secondarySystemBackground), in: RoundedRectangle(cornerRadius: 16))
                        .overlay(RoundedRectangle(cornerRadius: 16).strokeBorder(Color.secondary.opacity(0.3)))
                        .region("S6.j")
                        .transition(reduceMotion ? .identity : .scale(scale: 0.9, anchor: .bottomLeading).combined(with: .opacity))
                }
                HStack(spacing: 0) {
                    Button { withAnimation(anim) { panel.pendingToggle(.session) } } label: {
                        Label(String(items.count), systemImage: "text.bubble")
                            .font(.subheadline.weight(.semibold))
                            .padding(.leading, 14)
                            .padding(.trailing, 6)
                            .frame(minHeight: 44)
                    }
                    .accessibilityLabel(L(ui.showPending ? "chat_comment_bubble_collapse" : "chat_comment_bubble_expand", String(items.count)))
                    .accessibilityValue(L(ui.showPending ? "meta_panel_state_open" : "meta_panel_state_closed"))
                    .accessibilityIdentifier("S6.i")
                    Button { panel.commentsSend(.session) } label: {
                        Group {
                            if ui.sending { ProgressView() } else { Image(systemName: "paperplane.fill") }
                        }
                        .frame(width: 44, height: 44)
                    }
                    .disabled(ui.sending)
                    .accessibilityLabel(L("plan_comment_send", String(items.count)))
                    .accessibilityIdentifier("S6.i.send")
                }
                .buttonStyle(.plain)
                .foregroundStyle(DysonTheme.accent)
                .background(.regularMaterial, in: Capsule())
                .overlay(Capsule().strokeBorder(Color.secondary.opacity(0.3)))
                .transition(reduceMotion ? .identity : .scale.combined(with: .opacity))
            }
        }
        .padding(12)
        .animation(anim, value: items.isEmpty)
    }

    private var anim: Animation? { reduceMotion ? nil : .easeOut(duration: 0.2) }
}
