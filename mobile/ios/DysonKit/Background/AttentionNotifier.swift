import Foundation
import UserNotifications

/// Posts attention notifications (F37, F41; port of Android `AttentionNotifier`). A pure bus subscriber: it follows
/// `Topics.app` (scene active or not), the active host from `Topics.connection` and that host's `Topics.hub(id)` topic, feeds
/// each push through `AttentionRules.decide` and posts the specs. It never references the hub client. Connection events are
/// published on every state change, so only the host id is used, plus `connected` as the "rebaseline" signal. Call `start()`
/// before any connection.
///
/// iOS policy (user decision 2026-12-09): no background connection, so the hub closes on background and notifications fire only
/// while the app runs. "Visible" for the rules is therefore per event, not per app: an event is visible when the app is active
/// AND the user is on that conversation (`setVisibleSession`; a plan event when the shown conversation belongs to that work
/// directory). A question on another screen of the app notifies (shown as a banner by `NotificationRouter.willPresent`).
///
/// The hub pushes carry only a session id: the conversation route calls `remember(sessionId:workDirId:title:)` so the text can
/// name the session and a tap can open its work directory (Android `SessionRefs`).
@MainActor
final class AttentionNotifier {
    private struct SessionRef {
        var workDir: WorkDirectoryDto
        var title: String
        var isMetaRoot: Bool
    }

    private let bus: AppEventBus
    private let settings: SettingsStore
    private let post: (UNNotificationRequest) -> Void
    private var appActive: Bool
    private var visibleSession: String?
    private var refs: [String: SessionRef] = [:]
    private var memory = AttentionMemory()
    private var started = false
    /// C46 / F63: the active host says Dyson is in use on the PC; notifications post without sound. False after a disconnect or
    /// host change (the server sends the current value on every connect).
    private(set) var desktopActive = false

    /// `post` is replaced by a no-op in fake mode and tests.
    init(
        bus: AppEventBus, settings: SettingsStore, appActive: Bool = true,
        post: @escaping (UNNotificationRequest) -> Void = { UNUserNotificationCenter.current().add($0, withCompletionHandler: nil) }
    ) {
        self.bus = bus
        self.settings = settings
        self.appActive = appActive
        self.post = post
    }

    /// The conversation on screen (S6), nil on any other screen. Events of that session are not notified while the app is active.
    func setVisibleSession(_ id: String?) { visibleSession = id }

    /// A conversation left the screen: clears it only while it is still the visible one (the next one may have appeared first).
    func clearVisibleSession(_ id: String) {
        if visibleSession == id { visibleSession = nil }
    }

    /// What the app knows about a session it opened: its work directory and kind (tap target) and title (notification text).
    func remember(sessionId: String, workDir: WorkDirectoryDto, title: String?, isMetaRoot: Bool = false) {
        refs[sessionId] = SessionRef(workDir: workDir, title: title ?? "", isMetaRoot: isMetaRoot)
    }

    /// A work directory a remembered session was opened from (a tap only carries its id; the name titles the Meta root and S5).
    func knownWorkDir(id: String) -> WorkDirectoryDto? {
        refs.values.first { $0.workDir.id == id && !$0.workDir.name.isEmpty }?.workDir
    }

    /// Subscribes before returning (the bus has no replay). Idempotent. The loops hold the notifier weakly and end at the next
    /// event after it is gone.
    func start() {
        guard !started else { return }
        started = true
        let app = bus.subscribe(Topics.app)
        let connection = bus.subscribe(Topics.connection)
        Task { [weak self] in
            for await v in app {
                guard let self else { return }
                self.appActive = v.visible
            }
        }
        Task { [weak self] in
            var hostId: String?
            var hub: Task<Void, Never>?
            defer { hub?.cancel() }
            for await e in connection {
                guard let self else { return }
                switch e {
                case .hubConnection(let id, let state, _):
                    // Not on `.connected`: the server's DesktopActive push may already have arrived on the hub topic.
                    if id != hostId || state != .connected { self.desktopActive = false }
                    if id != hostId {
                        hub?.cancel()
                        hub = id.map { self.follow($0) }
                        hostId = id
                        self.memory = self.memory.rebaseline()
                    } else if state == .connected {
                        self.memory = self.memory.rebaseline()
                    }
                case .userDisconnect:
                    hub?.cancel()
                    hub = nil
                    hostId = nil
                    self.desktopActive = false
                }
            }
        }
    }

    private func follow(_ hostId: String) -> Task<Void, Never> {
        let events = bus.subscribe(Topics.hub(hostId))
        return Task { [weak self] in
            for await e in events {
                guard let self else { return }
                self.handle(e, hostId: hostId)
            }
        }
    }

    private func handle(_ event: HubEvent, hostId: String) {
        if case .desktopActive(let active) = event { desktopActive = active; return }
        let r = AttentionRules.decide(event, memory: memory, visible: isVisible(event), settings: settings.value)
        memory = r.memory
        for spec in r.specs { post(request(spec, hostId: hostId)) }
    }

    private func isVisible(_ event: HubEvent) -> Bool {
        guard appActive, let current = visibleSession else { return false }
        switch event {
        case .turnUpserted(let id, _), .sessionStatus(let id, _), .metaAgentsChanged(let id, _), .metaHudChanged(let id, _): return id == current
        case .plansChanged(let workDirId, _): return refs[current]?.workDir.id == workDirId
        case .revoked, .desktopActive: return true
        }
    }

    func request(_ spec: NotificationSpec, hostId: String) -> UNNotificationRequest {
        let ref = spec.sessionId.flatMap { refs[$0] }
        let title = ref.map(\.title).flatMap { $0.trimmingCharacters(in: .whitespaces).isEmpty ? nil : $0 } ?? L("app_name")
        let arg = spec.arg ?? ""
        let content = UNMutableNotificationContent()
        content.title = L("app_name")
        content.body = switch spec.kind {
        case .question: L("notif_question", title)
        case .runDone: L("notif_run_done", title)
        case .agentBlocked: L("notif_agent_blocked", arg)
        case .agentFailed: L("notif_agent_failed", arg)
        case .agentDone: L("notif_agent_done", arg)
        case .planBuilt: L("notif_plan_built", arg)
        }
        // nil = silent (no sound, no vibration) while the PC is in use (F63).
        content.sound = desktopActive ? nil : UNNotificationSound(named: UNNotificationSoundName("meta_notify.caf"))
        content.threadIdentifier = "host:\(hostId)"
        // The tap target: the work directory the session was opened from (nil: the app lands on S4).
        var info = [NotificationRouter.hostIdKey: hostId]
        info[NotificationRouter.workDirIdKey] = spec.workDirId ?? ref?.workDir.id
        info[NotificationRouter.sessionIdKey] = spec.sessionId
        if ref?.isMetaRoot == true { info[NotificationRouter.metaRootKey] = "1" }
        content.userInfo = info
        // The same key replaces the earlier notification (Android `attentionId(key)`).
        return UNNotificationRequest(identifier: "attention:\(hostId):\(spec.key)", content: content, trigger: nil)
    }
}
