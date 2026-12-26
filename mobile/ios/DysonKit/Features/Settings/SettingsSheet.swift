import SwiftUI
import UIKit

/// S12 Settings (F34, F37, F60): a full-height sheet (large detent only, drag indicator), opened from the S1 overflow
/// `hosts_settings` or the S11 header cog. Rows apply immediately; there is no Save.
/// - S12.a header: `settings_title` (heading) and a close button.
/// - S12.b Connection (keep connected, auto reconnect, interval, precision, idle note) is hidden on iOS: there is no background
///   connection (no relay / APNs, user decision 2026-12-09), so F35 and F36 are n/a; the hub reconnects on foreground.
/// - S12.c Notifications: S12.c1 system permission status (a tap asks while never asked, otherwise opens the app's notification
///   settings), S12.c2 the attention switch. S12.c3 battery optimisation is Android only and hidden.
/// The permission is read again whenever the scene becomes active (the user may come back from Settings).
struct SettingsSheet: View {
    let settings: SettingsStore
    let router: NotificationRouter

    /// nil until the first read (the row shows `common_loading`).
    @State private var permission: NotificationPermission?
    @Environment(\.dismiss) private var dismiss
    @Environment(\.openURL) private var openURL
    @Environment(\.scenePhase) private var scenePhase

    init(settings: SettingsStore, router: NotificationRouter) {
        self.settings = settings
        self.router = router
    }

    var body: some View {
        VStack(spacing: 0) {
            header
            ScrollView {
                VStack(alignment: .leading, spacing: 0) {
                    Text(L("settings_section_notifications"))
                        .font(.subheadline.weight(.semibold))
                        .foregroundStyle(DysonTheme.accent)
                        .accessibilityAddTraits(.isHeader)
                        .padding(.horizontal, 16)
                        .padding(.top, 16)
                        .padding(.bottom, 8)
                        .accessibilityIdentifier("S12.c")
                    notificationsRow
                    attentionRow
                }
                .frame(maxWidth: 600, alignment: .leading)
                .frame(maxWidth: .infinity)
                .padding(.bottom, 16)
            }
            .scrollBounceBehavior(.basedOnSize)
        }
        .task { await refresh() }
        .onChange(of: scenePhase) { _, phase in
            if phase == .active { Task { await refresh() } }
        }
        .presentationDetents([.large])
        .presentationDragIndicator(.visible)
        .region("S12")
    }

    private var header: some View {
        HStack(spacing: 8) {
            Text(L("settings_title"))
                .font(.title2.weight(.semibold))
                .accessibilityAddTraits(.isHeader)
                .frame(maxWidth: .infinity, alignment: .leading)
            Button {
                dismiss()
            } label: {
                Image(systemName: "xmark")
                    .font(.body.weight(.semibold))
                    .frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
            .tint(.primary)
            .accessibilityLabel(L("common_close"))
            .accessibilityIdentifier("S12.a.close")
        }
        .padding(.leading, 16)
        .padding(.trailing, 4)
        .padding(.top, 20)
        .frame(maxWidth: 600)
        .frame(maxWidth: .infinity)
        .region("S12.a")
    }

    private var statusText: String {
        switch permission {
        case nil: L("common_loading")
        case .on?: L("settings_notifications_on")
        case .off?, .notDetermined?: L("settings_notifications_off")
        }
    }

    /// S12.c1
    private var notificationsRow: some View {
        Button {
            Task { await tapNotifications() }
        } label: {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L("settings_notifications")).foregroundStyle(.primary)
                    Text(statusText).font(.subheadline).foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                Image(systemName: "chevron.forward")
                    .font(.footnote.weight(.semibold))
                    .foregroundStyle(.tertiary)
                    .accessibilityHidden(true)
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 10)
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .tint(.primary)
        .disabled(permission == nil)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(L("settings_notifications"))
        .accessibilityValue(statusText)
        .accessibilityAddTraits(.isButton)
        .accessibilityIdentifier("S12.c1")
    }

    /// S12.c2: applies and persists at once.
    private var attentionRow: some View {
        Toggle(isOn: Binding(get: { settings.notifyAttention }, set: { settings.notifyAttention = $0 })) {
            VStack(alignment: .leading, spacing: 2) {
                Text(L("settings_notify_attention"))
                Text(L("settings_notify_attention_body"))
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 10)
        .frame(minHeight: 44)
        .accessibilityValue(L(settings.notifyAttention ? "settings_switch_on" : "settings_switch_off"))
        .accessibilityIdentifier("S12.c2")
    }

    private func refresh() async {
        permission = await router.permission()
    }

    /// Never asked: the system prompt (and the in-context S4.d ask is then moot). Asked before: the app's notification settings.
    private func tapNotifications() async {
        if permission == .notDetermined {
            settings.notifPromptShown = true
            permission = await router.requestAuthorization()
        } else if let url = URL(string: UIApplication.openNotificationSettingsURLString) {
            openURL(url)
        }
    }
}
