import Foundation
import UserNotifications

/// The app's notification permission as S12.c1 and S4.d need it.
nonisolated enum NotificationPermission: Equatable, Sendable {
    case on, off, notDetermined
}

/// The `UNUserNotificationCenter` delegate and the permission calls (F37).
/// - `willPresent`: attention notifications are posted only while the app runs (no background connection, user decision
///   2026-12-09), so they must show as banners in the foreground too.
/// - `didReceive`: a tap publishes `NotificationEvent.opened` on `Topics.notifications`. A cold start waits (max 5 s) until the
///   root view subscribes, because the bus has no replay (same as Android MainActivity).
/// `fakePermission` (fake mode, tests) never touches the system: no alert, a request just turns it `.on`.
@MainActor
final class NotificationRouter: NSObject, UNUserNotificationCenterDelegate {
    /// userInfo keys of an attention notification (Android `Notifications.EXTRA_*`).
    nonisolated static let hostIdKey = "hostId"
    nonisolated static let workDirIdKey = "workDirId"
    nonisolated static let sessionIdKey = "sessionId"
    /// "1" when the session is a Meta root (iOS only: the tap opens it as the stack root).
    nonisolated static let metaRootKey = "metaRoot"

    private nonisolated let bus: AppEventBus
    private var fakePermission: NotificationPermission?

    init(bus: AppEventBus, fakePermission: NotificationPermission? = nil) {
        self.bus = bus
        self.fakePermission = fakePermission
        super.init()
    }

    /// Makes this router the notification center delegate (the center holds it weakly: keep the router alive). Runs from
    /// `AppEnvironment.live()`, which `DysonRemoteApp.init` triggers before launch finishes, so a cold-start tap is delivered.
    /// No-op for a fake router, so UI tests never depend on system notification state.
    func install() {
        guard fakePermission == nil else { return }
        UNUserNotificationCenter.current().delegate = self
    }

    // MARK: Permission

    func permission() async -> NotificationPermission {
        if let fakePermission { return fakePermission }
        return await Self.systemPermission()
    }

    /// Shows the system prompt (only effective while `.notDetermined`) and returns the resulting permission.
    func requestAuthorization() async -> NotificationPermission {
        if fakePermission != nil {
            fakePermission = .on
            return .on
        }
        await Self.systemRequest()
        return await Self.systemPermission()
    }

    /// The one in-context ask (S4.d Allow): marks `notifPromptShown` first, so the app never asks unprompted again, then
    /// requests when the system has never asked.
    func requestAuthorizationOnce(settings: SettingsStore) async {
        guard !settings.notifPromptShown else { return }
        settings.notifPromptShown = true
        if await permission() == .notDetermined { _ = await requestAuthorization() }
    }

    private nonisolated static func systemPermission() async -> NotificationPermission {
        switch await UNUserNotificationCenter.current().notificationSettings().authorizationStatus {
        case .notDetermined: .notDetermined
        case .denied: .off
        default: .on // authorized, provisional, ephemeral
        }
    }

    private nonisolated static func systemRequest() async {
        _ = try? await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound, .badge])
    }

    // MARK: UNUserNotificationCenterDelegate

    // The async forms avoid the completion-handler signatures, whose Sendable annotations differ between SDKs.
    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter, willPresent notification: UNNotification
    ) async -> UNNotificationPresentationOptions {
        [.banner, .sound, .list]
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter, didReceive response: UNNotificationResponse) async {
        guard let event = Self.openedEvent(response.notification.request.content.userInfo) else { return }
        let bus = bus
        Task {
            // ponytail: polls until the root view subscribes (cap 5 s); a replay-1 topic would need bus support for one consumer.
            let deadline = ContinuousClock.now + .seconds(5)
            while !bus.hasSubscribers(Topics.notifications), ContinuousClock.now < deadline {
                try? await Task.sleep(for: .milliseconds(50))
            }
            bus.publish(Topics.notifications, event)
        }
    }

    /// The tap target from an attention notification's userInfo; nil without a host id (not ours).
    nonisolated static func openedEvent(_ info: [AnyHashable: Any]) -> NotificationEvent? {
        guard let hostId = info[hostIdKey] as? String else { return nil }
        return .opened(
            hostId: hostId, workDirId: info[workDirIdKey] as? String, sessionId: info[sessionIdKey] as? String,
            isMetaRoot: info[metaRootKey] as? String == "1")
    }
}
