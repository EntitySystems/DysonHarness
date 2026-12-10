import SwiftUI
import UIKit

/// S11 Work directory drawer panel (F31). The scrim, width and slide live in `AppRootView`; this is the panel content:
/// S11.a header (with the S11.a.settings cog, F60), S11.b directories (current one selected and checked), S11.c All sessions,
/// S11.d Switch desktop. Every choice closes the drawer (the caller's callbacks do it; `onSettings` closes it, then opens S12).
struct WorkDirDrawerView: View {
    let model: WorkDirDrawerModel
    let hostName: String
    let onOpened: (WorkDirectoryDto, SessionDto) -> Void
    let onUnsupported: (WorkDirectoryDto) -> Void
    let onAllSessions: () -> Void
    let onSwitchHost: () -> Void
    let onSettings: () -> Void
    let onClose: () -> Void

    /// The running open; cancelled when the panel goes away (scrim, close, any navigation) so a late result cannot navigate.
    @State private var openTask: Task<Void, Never>?

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            ScrollView {
                VStack(alignment: .leading, spacing: 0) {
                    if model.loadFailed {
                        InlineErrorRow(message: L("common_server_error")) { Task { await model.load() } }
                            .padding(.horizontal, 16)
                            .padding(.bottom, 8)
                    }
                    if let failed = model.failure {
                        InlineErrorRow(message: L("common_server_error")) { pick(failed) }
                            .padding(.horizontal, 16)
                            .padding(.bottom, 8)
                    }
                    VStack(spacing: 2) {
                        ForEach(model.dirs) { row($0) }
                    }
                    .region("S11.b")
                    Divider().padding(.vertical, 8).padding(.horizontal, 16)
                    item(L("drawer_all_sessions"), systemImage: "list.bullet", id: "S11.c", action: onAllSessions)
                    item(L("workdirs_switch_host"), systemImage: "rectangle.portrait.and.arrow.right", id: "S11.d", action: onSwitchHost)
                }
                .padding(.horizontal, 12)
                .padding(.bottom, 12)
            }
            .scrollBounceBehavior(.basedOnSize)
        }
        .frame(maxHeight: .infinity, alignment: .top)
        .background(Color(.secondarySystemBackground).ignoresSafeArea())
        .task(id: model.reloadKey) { await model.load() }
        .onDisappear {
            openTask?.cancel()
            openTask = nil
        }
        .region("S11")
        .accessibilityAddTraits(.isModal)
        .accessibilityAction(.escape, onClose)
    }

    private var header: some View {
        VStack(alignment: .leading, spacing: 2) {
            HStack(spacing: 8) {
                Text(hostName)
                    .font(.title2.weight(.semibold))
                    .lineLimit(2)
                    .accessibilityAddTraits(.isHeader)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Button(action: onSettings) {
                    Image(systemName: "gearshape")
                        .font(.title3)
                        .frame(width: 44, height: 44)
                        .contentShape(Rectangle())
                }
                .tint(.primary)
                .accessibilityLabel(L("settings_title"))
                .accessibilityIdentifier("S11.a.settings")
            }
            Text(L("workdirs_title")).font(.subheadline).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.leading, 28)
        .padding(.trailing, 12)
        .padding(.top, 20)
        .padding(.bottom, 16)
        .region("S11.a")
    }

    private func row(_ dir: WorkDirectoryDto) -> some View {
        let current = model.isCurrent(dir), opening = model.opening == dir.id
        return Button {
            pick(dir)
        } label: {
            HStack(spacing: 12) {
                Image(systemName: current ? "folder.fill" : "folder")
                    .foregroundStyle(current ? DysonTheme.accent : Color.secondary)
                    .accessibilityHidden(true)
                Text(dir.name)
                    .fontWeight(current ? .semibold : .regular)
                    .lineLimit(1)
                    .frame(maxWidth: .infinity, alignment: .leading)
                if opening {
                    ProgressView().accessibilityIdentifier("S11.b.opening")
                } else if current {
                    // Selection is never colour alone: the current directory also carries a check.
                    Image(systemName: "checkmark")
                        .fontWeight(.semibold)
                        .accessibilityLabel(L("drawer_current"))
                        .accessibilityIdentifier("S11.b.current")
                }
            }
            .padding(.horizontal, 16)
            .frame(minHeight: 48)
            .background(current ? DysonTheme.accent.opacity(0.18) : Color.clear, in: Capsule())
            .contentShape(Capsule())
        }
        .buttonStyle(DrawerItemStyle())
        .accessibilityAddTraits(current ? .isSelected : [])
        .accessibilityValue(opening ? L("common_loading") : "")
        .accessibilityIdentifier("S11.b.row")
    }

    private func item(_ title: String, systemImage: String, id: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Label(title, systemImage: systemImage)
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(.horizontal, 16)
                .frame(minHeight: 48)
                .contentShape(Capsule())
        }
        .buttonStyle(DrawerItemStyle())
        .accessibilityIdentifier(id)
    }

    /// The current directory just closes the drawer; another one opens its Meta root (taps while one opens are ignored).
    private func pick(_ dir: WorkDirectoryDto) {
        guard !model.isCurrent(dir) else { return onClose() }
        guard model.opening == nil else { return } // keep the running open's handle
        openTask = Task {
            let meta = await model.open(dir)
            guard !Task.isCancelled else { return } // the drawer closed while it ran
            if let meta {
                onOpened(dir, meta)
            } else if model.opener.unsupported == dir {
                onUnsupported(dir)
            }
        }
    }
}

/// Drawer rows: label colours, a pressed highlight.
private struct DrawerItemStyle: ButtonStyle {
    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .foregroundStyle(.primary)
            .background(configuration.isPressed ? Color.primary.opacity(0.08) : Color.clear, in: Capsule())
    }
}
