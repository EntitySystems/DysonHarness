import SwiftUI

/// S8.a / S8.b / S8.c: icon, title, body, primary, secondary. The caller runs the actions; S8.b confirms first.
struct BlockedView: View {
    let reason: BlockReason
    let onPrimary: () -> Void
    let onBack: () -> Void

    @State private var confirming = false

    /// S8.c "Update app" (no App Store listing yet).
    static let releasesURL = URL(string: "https://github.com/EntitySystems/DysonHarness/releases")!

    private var tag: String {
        switch reason {
        case .revoked: "S8.a"
        case .identityChanged: "S8.b"
        case .updateApp, .updateDesktop: "S8.c"
        }
    }

    private var info: (icon: String, title: String, message: String, primary: String?) {
        switch reason {
        case .revoked: ("lock", L("blocked_revoked_title"), L("blocked_revoked_body"), L("blocked_pair_again"))
        case .identityChanged: ("exclamationmark.shield", L("blocked_identity_title"), L("blocked_identity_body"), L("blocked_forget_and_pair"))
        case .updateApp: ("arrow.down.app", L("blocked_update_app_title"), L("blocked_update_app_body"), L("blocked_update_app"))
        case .updateDesktop: ("desktopcomputer.trianglebadge.exclamationmark", L("blocked_update_desktop_title"), L("blocked_update_desktop_body"), nil)
        }
    }

    var body: some View {
        EmptyStateView(id: tag, systemImage: info.icon, title: info.title, message: info.message) {
            VStack(spacing: 8) {
                if let primary = info.primary {
                    Button {
                        if reason == .identityChanged { confirming = true } else { onPrimary() }
                    } label: {
                        Text(primary)
                    }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.large)
                    .accessibilityIdentifier("\(tag).primary")
                }
                Button(L("blocked_back_hosts"), action: onBack)
                    .controlSize(.large)
                    .accessibilityIdentifier("\(tag).secondary")
            }
        }
        .navigationBarTitleDisplayMode(.inline)
        .confirmationDialog(L("hosts_forget_confirm_title"), isPresented: $confirming, titleVisibility: .visible) {
            Button(L("blocked_forget_and_pair"), role: .destructive, action: onPrimary)
                .accessibilityIdentifier("S8.b.confirm")
            Button(L("common_cancel"), role: .cancel) {}
        } message: {
            Text(L("hosts_forget_confirm_body"))
        }
    }

    /// After S8.b wipes the old pin, the new one can only come from the desktop itself: wait up to `seconds` for it to
    /// advertise again (compatible), else nil (the user picks it on S1 or enters its address).
    nonisolated static func rediscover(
        _ hostId: String, discover: @escaping @Sendable () -> AsyncStream<Discovery>, seconds: Double = 5
    ) async -> DiscoveredHost? {
        await withTaskGroup(of: DiscoveredHost?.self) { group in
            group.addTask {
                for await d in discover() {
                    if let h = d.hosts.first(where: { $0.id == hostId && $0.compatible }) { return h }
                }
                return nil
            }
            group.addTask {
                try? await Task.sleep(for: .seconds(seconds))
                return nil
            }
            let first = await group.next() ?? nil
            group.cancelAll()
            return first
        }
    }
}
