import SwiftUI

/// S6.d3: the agent's reply, leading and unboxed. A bubble-less message gets 12 pt of vertical margin (user bubbles keep 4) and a
/// small low-contrast AI mark trailing it (S6.d3a, F58) so its start and end read clearly.
struct AgentMessage: View {
    /// Kinds whose assistantText is markdown (Android `MARKDOWN_KINDS`); any other kind (newer than this app) is plain text.
    static let markdownKinds: Set<String> = [
        "Normal", "ExpandThoughtProcess", "TaskCompletionConfirm", "Continuation", "ReportSummary", "InitializeSession", "PlanResult",
        "BeginBuildPlan", "SubagentReportProcessing", "ShellExited", "RethinkToolUsage", "DisplayInfo", "ModeSwitch", "DropContext",
        "TaskEndReflect", "BugReview", "FullSummarize", "WorktreeCreating", "MetaMaintenance", "ChildReportReminder", "ParentEvent",
        "PostMessageReminder",
    ]

    let turn: TurnDto
    let text: String?
    /// `conv_tool_calls` chip count; 0 = no chip.
    let toolCalls: Int
    /// S6.d8: set on the Meta root's commentable replies (selectable text with the Comment menu and action).
    var onComment: ((String) -> Void)?

    var body: some View {
        HStack(alignment: .top, spacing: 8) {
            VStack(alignment: .leading, spacing: 6) {
                if let text {
                    let markdown = Self.markdownKinds.contains(turn.kind)
                    if let onComment {
                        SelectableTextView(
                            text: markdown ? SelectableTextView.markdown(text) : SelectableTextView.plain(text), onComment: onComment)
                            .frame(maxWidth: .infinity, alignment: .leading)
                    } else {
                        Group {
                            if markdown { MarkdownText(text: text) } else { Text(text) }
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .textSelection(.enabled)
                    }
                }
                if toolCalls > 0 || turn.completedUtc == nil {
                    HStack(spacing: 8) {
                        if toolCalls > 0 {
                            Label(L("conv_tool_calls", String(toolCalls)), systemImage: "wrench.and.screwdriver")
                                .font(.caption.weight(.medium))
                                .foregroundStyle(.secondary)
                                .padding(.horizontal, 10)
                                .padding(.vertical, 5)
                                .background(Color(.tertiarySystemFill), in: Capsule())
                        }
                        if turn.completedUtc == nil { ProgressView().controlSize(.small) }
                    }
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            Image(systemName: "cpu")
                .font(.system(size: 13))
                .foregroundStyle(Color.secondary.opacity(0.55))
                .frame(width: 15, height: 15)
                .padding(.top, 4)
                .accessibilityLabel(L("conv_sent_by_ai"))
                .accessibilityIdentifier("S6.d3a")
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 12)
        .region("S6.d3")
    }
}
