import SwiftUI
import UIKit
import UniformTypeIdentifiers

/// S6.d9a tool-call row (icon, name, summary, status, live duration) and, when expanded, its S6.d9b detail (C27).
struct ToolCallRow: View {
    let turnId: String
    let call: ToolCallDto
    let log: ToolLogModel

    var body: some View {
        let expanded = log.isExpanded(turnId, call.callId)
        VStack(alignment: .leading, spacing: 6) {
            Button { log.toggle(turnId: turnId, callId: call.callId) } label: { row(expanded) }
                .buttonStyle(.plain)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(a11yName)
                .accessibilityValue(a11yValue(Date()))
                .accessibilityHint(L(expanded ? "tool_collapse" : "tool_expand"))
                .accessibilityAddTraits(.isButton)
                .accessibilityIdentifier("S6.d9a")
            if expanded {
                ToolCallDetail(call: call, state: log.detail(turnId, call.callId)).region("S6.d9b")
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 2)
        .region("S6.d9")
    }

    private func row(_ expanded: Bool) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            Image(systemName: Self.icon(ToolLog.category(call.name)))
                .font(.footnote)
                .foregroundStyle(.secondary)
                .frame(width: 18)
            VStack(alignment: .leading, spacing: 2) {
                Text(call.name).font(.footnote.weight(.semibold).monospaced()).lineLimit(1)
                if !call.redacted, let s = call.summary, !s.isBlank {
                    Text(s).font(.caption).foregroundStyle(.secondary).lineLimit(expanded ? 4 : 1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            duration
            StatusGlyph(status: call.status)
            Image(systemName: expanded ? "chevron.up" : "chevron.down").font(.caption2).foregroundStyle(.tertiary)
        }
        .frame(minHeight: 44)
        .contentShape(Rectangle())
    }

    @ViewBuilder private var duration: some View {
        if call.status == "Working" {
            TimelineView(.periodic(from: .now, by: 1)) { ctx in durationText(ctx.date) }
        } else {
            durationText(Date())
        }
    }

    @ViewBuilder private func durationText(_ now: Date) -> some View {
        if let ms = ToolLog.durationMs(call, now: now) {
            Text(ToolLog.formatDuration(ms: ms)).font(.caption.monospacedDigit()).foregroundStyle(.secondary)
        }
    }

    private var a11yName: String {
        guard !call.redacted, let s = call.summary, !s.isBlank else { return call.name }
        return "\(call.name), \(s)"
    }

    private func a11yValue(_ now: Date) -> String {
        let status = ToolLog.statusLabel(call.status)
        guard let ms = ToolLog.durationMs(call, now: now) else { return status }
        return "\(status), \(ToolLog.formatDuration(ms: ms))"
    }

    static func icon(_ c: ToolCategory) -> String {
        switch c {
        case .file: "doc.text"
        case .search: "magnifyingglass"
        case .shell: "terminal"
        case .web: "globe"
        case .agent: "person.2"
        case .todo: "checklist"
        case .other: "wrench.and.screwdriver"
        }
    }
}

/// LAYOUT S6.d9a status: Queued clock, Working spinner, Completed green check, Failed red error; unknown renders raw.
private struct StatusGlyph: View {
    let status: String

    var body: some View {
        switch status {
        case "Queued": Image(systemName: "clock").foregroundStyle(.secondary)
        case "Working": ProgressView().controlSize(.mini)
        case "Completed": Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
        case "Failed": Image(systemName: "exclamationmark.octagon.fill").foregroundStyle(.red)
        default: Text(status).font(.caption2).foregroundStyle(.secondary)
        }
    }
}

/// S6.d9b: arguments and result as monospace, selectable, horizontally scrolling blocks with Copy; the notes for truncated,
/// redacted and unavailable details.
private struct ToolCallDetail: View {
    let call: ToolCallDto
    let state: ToolDetailState?
    @State private var copied: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            if call.redacted {
                note(L("tool_redacted"), "lock")
            } else {
                switch state {
                case .loaded(let d, let args, _)?:
                    block(L("tool_args"), args, copyLabel: L("tool_copy_args"), truncated: d.argumentsTruncated)
                    if let err = d.argumentsError, !err.isBlank { Text(err).font(.caption).foregroundStyle(.red) }
                    if let r = d.result ?? d.resultPreview {
                        block(L("tool_result"), r, copyLabel: L("tool_copy_result"), truncated: d.resultTruncated, isError: d.isError)
                    }
                case .unavailable?:
                    if let p = call.resultPreview, !p.isBlank { block(L("tool_result"), p, copyLabel: L("tool_copy_result"), isError: call.isError) }
                    note(L("tool_detail_unavailable"), "info.circle")
                case .loading?, nil:
                    ProgressView().frame(maxWidth: .infinity, minHeight: 44).accessibilityLabel(L("common_loading"))
                }
            }
        }
        .padding(.leading, 28)
        .padding(.bottom, 6)
    }

    private func note(_ text: String, _ icon: String) -> some View {
        Label(text, systemImage: icon).font(.caption).foregroundStyle(.secondary)
    }

    private func block(_ title: String, _ text: String, copyLabel: String, truncated: Bool = false, isError: Bool = false) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(title).font(.caption.weight(.semibold)).foregroundStyle(isError ? .red : .secondary)
                Spacer()
                if copied == title {
                    Text(L("tool_copied")).font(.caption).foregroundStyle(.secondary)
                }
                Button {
                    // Local-only and short-lived: tool output can hold secrets.
                    UIPasteboard.general.setItems(
                        [[UTType.plainText.identifier: text]], options: [.localOnly: true, .expirationDate: Date().addingTimeInterval(120)])
                    copied = title
                    UIAccessibility.post(notification: .announcement, argument: L("tool_copied"))
                } label: {
                    Image(systemName: "doc.on.doc").frame(width: 44, height: 44)
                }
                .buttonStyle(.borderless)
                .accessibilityLabel(copyLabel)
            }
            ScrollView([.horizontal, .vertical]) {
                Text(verbatim: text)
                    .font(.system(.caption, design: .monospaced))
                    .textSelection(.enabled)
                    .fixedSize()
                    .padding(8)
            }
            .frame(maxWidth: .infinity, maxHeight: 400, alignment: .leading)
            .fixedSize(horizontal: false, vertical: true)
            .background(Color(.tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8))
            if truncated { note(L("tool_truncated"), "scissors") }
        }
        .task(id: copied) {
            guard copied != nil else { return }
            try? await Task.sleep(for: .seconds(2))
            copied = nil
        }
    }
}

/// S6.d9h: "N tool calls" (+ omitted note); a toggleable header expands or collapses an older turn's log.
struct ToolLogHeader: View {
    let count: Int
    let omitted: Int
    let expanded: Bool
    let toggleable: Bool
    let onToggle: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            if toggleable {
                Button(action: onToggle) { label }
                    .buttonStyle(.plain)
                    .accessibilityHint(L(expanded ? "tool_collapse" : "tool_expand"))
                    .accessibilityValue(L(expanded ? "meta_panel_state_open" : "meta_panel_state_closed"))
            } else {
                label
            }
            if omitted > 0 && (expanded || !toggleable) {
                Text(L("tool_calls_omitted", String(omitted))).font(.caption).foregroundStyle(.tertiary)
            }
        }
        .padding(.horizontal, 16)
        .padding(.top, 4)
        .region("S6.d9h")
    }

    private var label: some View {
        HStack(spacing: 6) {
            Image(systemName: "wrench.and.screwdriver").accessibilityHidden(true)
            Text(L("conv_tool_calls", String(count)))
            if toggleable { Image(systemName: expanded ? "chevron.up" : "chevron.down").font(.caption2).accessibilityHidden(true) }
            Spacer(minLength: 0)
        }
        .font(.caption.weight(.medium))
        .foregroundStyle(.secondary)
        .frame(minHeight: toggleable ? 44 : 28)
        .contentShape(Rectangle())
    }
}
