import SwiftUI

/// Root of the app: S1 Hosts with the LAYOUT navigation graph. S2 and S9 are sheets; S3, S4, S5, S6 and S8 are routes; the S11
/// drawer is a leading overlay panel with a scrim over the stack (SwiftUI has no modal drawer).
public struct AppRootView: View {
    /// The open S11 drawer: the Meta root it was opened from.
    private struct Drawer {
        let hostId: String
        let workDir: WorkDirectoryDto
        let model: WorkDirDrawerModel
    }

    private enum Sheet: String, Identifiable {
        case manual, about, settings
        var id: String { rawValue }
    }

    @State private var env: AppEnvironment
    @State private var supervisor: ConnectionSupervisor
    @State private var hosts: HostsModel
    @State private var path: [Route]
    @State private var sheet: Sheet?
    @State private var drawer: Drawer?
    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.openURL) private var openURL

    /// Call from the App's init: builds the app environment, which installs the `UNUserNotificationCenter` delegate before
    /// `didFinishLaunching` returns (Apple's requirement for receiving the tap that launched the app).
    public static func prepare() { _ = AppEnvironment.current() }

    public init() {
        let env = AppEnvironment.current()
        let supervisor = env.makeSupervisor()
        _env = State(initialValue: env)
        _supervisor = State(initialValue: supervisor)
        _hosts = State(initialValue: HostsModel(env: env, supervisor: supervisor))
        var path: [Route] = []
        var sheet: Sheet?
        switch env.fake?.start {
        case "pairing": path = [.pairing(hostId: "studio")]
        case "waiting": path = [.pairing(hostId: "studio", autoStart: true)]
        case "workdirs": path = [.workDirs(hostId: "office")]
        case "sessions": path = [.sessions(hostId: "office", workDir: Self.fakeW1)]
        case "meta": path = NavStack.metaRootStack(hostId: "office", workDir: Self.fakeW1, sessionId: "meta-w1")
        case "manual": sheet = .manual
        case "about": sheet = .about
        case "settings": sheet = .settings
        default:
            // Cold start: the most recently paired host that still has a token opens on S4 (S1 stays below it).
            let paired = env.hosts.all().filter(\.isPaired).sorted { ($0.pairedUtc ?? "") > ($1.pairedUtc ?? "") }
            if let h = paired.first(where: { env.tokens.load(hostId: $0.id) != nil }) { path = [.workDirs(hostId: h.id)] }
        }
        _path = State(initialValue: path)
        _sheet = State(initialValue: sheet)
    }

    /// Work directory `w1` of the fake hub (AppEnvironment.fake), for `-DysonFakeStart sessions|meta`.
    private static let fakeW1 = WorkDirectoryDto(id: "w1", name: "DysonHarness", path: "E:\\AIDev\\DysonHarness", lastOpenedUtc: nil)

    public var body: some View {
        ZStack(alignment: .leading) {
            NavigationStack(path: $path) {
                HostsView(
                    model: hosts, onOpen: { path.append($0) }, onEnterAddress: { sheet = .manual }, onAbout: { sheet = .about },
                    onSettings: { sheet = .settings })
                    .navigationDestination(for: Route.self, destination: destination)
            }
            if let drawer {
                scrim.transition(.opacity).zIndex(1)
                drawerPanel(drawer)
                    .containerRelativeFrame(.horizontal) { w, _ in min(320, w * 0.85) }
                    .transition(reduceMotion ? .opacity : .move(edge: .leading))
                    .zIndex(2)
            }
        }
        .sheet(item: $sheet) { s in
            switch s {
            case .manual:
                ManualHostSheet(env: env) { route in
                    sheet = nil
                    path.append(route)
                }
            case .about:
                AboutSheet(appVersion: env.appVersion)
            case .settings:
                SettingsSheet(settings: env.settings, router: env.notifications)
            }
        }
        // A notification tap or a `dysonremote://open` link: Android AppNav's NotificationEvent.Opened.
        .task {
            for await e in env.bus.subscribe(Topics.notifications) { openTarget(e) }
        }
        .onOpenURL { url in
            // Direct: on a cold start the `.task` subscriber may not exist yet (the bus has no replay).
            if let e = DeepLink.parse(url) { openTarget(e) }
        }
        .onChange(of: supervisor.state, initial: true) { _, state in
            // Revoked, identity changed or api mismatch replaces everything above S1.
            guard let reason = BlockReason.from(state), let id = supervisor.hostId else { return }
            let route = Route.blocked(hostId: id, reason: reason)
            if path != [route] { path = [route] }
        }
        .onChange(of: path) { old, path in
            drawer = nil // every navigation (a drawer choice, S8) closes the drawer
            if path.isEmpty { hosts.merge() }
            // Leaving the connected screens (S4 / S5 / S6) for S1 by Back, swipe or "Switch desktop" ends the connection; S4 -> Meta
            // root keeps it, and S8 replacing them keeps it for its actions.
            let connected = { (p: [Route]) -> Bool in
                p.contains { switch $0 { case .workDirs, .sessions, .conversation, .agentLog: true; default: false } }
            }
            let onS8 = path.contains { if case .blocked = $0 { true } else { false } }
            if connected(old), !connected(path), !onS8, supervisor.hostId != nil { supervisor.disconnect(reason: .hosts) }
        }
        .onChange(of: scenePhase) { _, phase in
            switch phase {
            case .background:
                env.bus.publish(Topics.app, AppVisibility(visible: false))
                supervisor.enterBackground()
            case .active:
                env.bus.publish(Topics.app, AppVisibility(visible: true))
                supervisor.enterForeground()
            default: break // .inactive (alerts, Control Center) keeps the screen visible
            }
        }
        .tint(DysonTheme.accent)
        .preferredColorScheme(.dark)
    }

    @ViewBuilder private func destination(_ route: Route) -> some View {
        switch route {
        case .pairing(let id, let autoStart):
            if let host = env.hosts.host(id: id) {
                PairingView(
                    env: env, host: host, autoStart: autoStart,
                    onAccepted: { replaceTop(with: .workDirs(hostId: id)) },
                    onBlocked: { replaceTop(with: .blocked(hostId: id, reason: $0)) },
                    onBack: { _ = path.popLast() })
            }
        case .workDirs(let id):
            if let host = env.hosts.host(id: id) {
                WorkDirsView(
                    host: host, supervisor: supervisor, settings: env.settings, notifications: env.notifications,
                    // A late open result only navigates while this S4 is still on top (not after Back / Switch desktop).
                    onOpenMeta: { dir, meta in
                        guard path.last == .workDirs(hostId: id) else { return }
                        path = NavStack.metaRootStack(hostId: id, workDir: dir, sessionId: meta.id)
                    },
                    onUnsupported: { dir in
                        guard path.last == .workDirs(hostId: id) else { return }
                        path.append(.sessions(hostId: id, workDir: dir))
                    },
                    onSwitchHost: { path = [] })
            }
        case .blocked(let id, let reason):
            BlockedView(reason: reason, onPrimary: { blockedPrimary(id, reason) }, onBack: {
                if supervisor.hostId == id { supervisor.disconnect(reason: .hosts) }
                path = []
            })
            .navigationBarBackButtonHidden()
        case .sessions(let id, let workDir):
            if let host = env.hosts.host(id: id) {
                SessionsView(supervisor: supervisor, bus: env.bus, workDir: workDir, hostName: host.name) { s in
                    if s.isMetaAgent {
                        path = NavStack.metaRootStack(hostId: id, workDir: workDir, sessionId: s.id)
                    } else {
                        path.append(.conversation(hostId: id, workDir: workDir, sessionId: s.id, isMetaRoot: false, title: SessionsView.title(s)))
                    }
                }
                .onAppear { supervisor.connect(to: host.endpoint) }
            }
        case .conversation(let id, let workDir, let sessionId, let isMetaRoot, let title):
            if let host = env.hosts.host(id: id) {
                ConversationDestination(
                    supervisor: supervisor, bus: env.bus, sessionId: sessionId, isMetaRoot: isMetaRoot, workDir: workDir, title: title,
                    hostName: host.name, onMenu: isMetaRoot ? { openDrawer(hostId: id, workDir: workDir) } : nil,
                    fakePanel: isMetaRoot ? env.fake?.panel : nil,
                    onOpenAgent: { agent in
                        path.append(.agentLog(hostId: id, workDir: workDir, sessionId: agent.id, title: agentLogTitle(agent)))
                    })
                .id(sessionId)
                .onAppear {
                    supervisor.connect(to: host.endpoint)
                    env.notifier.remember(sessionId: sessionId, workDir: workDir, title: title, isMetaRoot: isMetaRoot)
                    env.notifier.setVisibleSession(sessionId)
                    // Questions and agent changes of the Meta root keep arriving after it leaves the screen (F37).
                    if isMetaRoot { supervisor.keepSubscribed(sessionId) }
                }
                .onDisappear { env.notifier.clearVisibleSession(sessionId) }
                // The Meta root is the stack root (LAYOUT): no Back, and hiding it also disables the swipe back to S1.
                .navigationBarBackButtonHidden(isMetaRoot)
            }
        case .agentLog(let id, let workDir, let sessionId, let title):
            if let host = env.hosts.host(id: id) {
                ConversationDestination(
                    supervisor: supervisor, bus: env.bus, sessionId: sessionId, isMetaRoot: false, workDir: workDir, title: title,
                    hostName: host.name, onMenu: nil, readOnly: true)
                .id("log:" + sessionId)
            }
        }
    }

    // MARK: S11 drawer

    private var drawerAnimation: Animation? { reduceMotion ? nil : .easeOut(duration: 0.25) }

    private func openDrawer(hostId: String, workDir: WorkDirectoryDto) {
        guard drawer == nil else { return } // the edge pan can fire again under the open drawer
        let model = WorkDirDrawerModel(supervisor: supervisor, currentWorkDirId: workDir.id)
        withAnimation(drawerAnimation) { drawer = Drawer(hostId: hostId, workDir: workDir, model: model) }
    }

    private func closeDrawer() {
        withAnimation(drawerAnimation) { drawer = nil }
    }

    /// Dimmed scrim over the stack: a tap closes the drawer; VoiceOver reaches it as a close button.
    private var scrim: some View {
        Color.black.opacity(0.45)
            .ignoresSafeArea()
            .contentShape(Rectangle())
            .onTapGesture(perform: closeDrawer)
            .accessibilityElement()
            .accessibilityLabel(L("drawer_close"))
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { closeDrawer() }
            .accessibilityIdentifier("S11.scrim")
    }

    /// The leading S11 panel; every choice navigates, and the path change closes the drawer.
    private func drawerPanel(_ d: Drawer) -> some View {
        WorkDirDrawerView(
            model: d.model, hostName: env.hosts.host(id: d.hostId)?.name ?? "",
            // A late open result only navigates while this drawer is still the open one.
            onOpened: { dir, meta in
                guard drawer?.model === d.model else { return }
                path = NavStack.metaRootStack(hostId: d.hostId, workDir: dir, sessionId: meta.id)
            },
            onUnsupported: { dir in
                guard drawer?.model === d.model else { return }
                path = NavStack.pushSessions(path, hostId: d.hostId, workDir: dir)
            },
            onAllSessions: { path = NavStack.pushSessions(path, hostId: d.hostId, workDir: d.workDir) },
            onSwitchHost: { path = [] },
            onSettings: {
                closeDrawer()
                sheet = .settings
            },
            onClose: closeDrawer)
    }

    /// Android AppNav: a Meta root session becomes the whole stack (as when opened from S4: drawer and edge gesture), a classic
    /// session S4 + that conversation (Back lands on the host's S4), no session the host's S4. Only ids arrive: the work
    /// directory is the one the notifier remembers, else a stand-in (a nameless Meta root reads `conv_meta_title_short`). A tap
    /// for the conversation already on top keeps it (no reload, the draft stays).
    private func openTarget(_ e: NotificationEvent) {
        guard case .opened(let hostId, let workDirId, let sessionId, let isMetaRoot) = e, env.hosts.host(id: hostId) != nil else { return }
        sheet = nil
        drawer = nil
        let dir = workDirId.flatMap { env.notifier.knownWorkDir(id: $0) }
        path = Self.targetStack(current: path, hostId: hostId, workDirId: workDirId, sessionId: sessionId, isMetaRoot: isMetaRoot, knownDir: dir)
    }

    nonisolated static func targetStack(
        current: [Route], hostId: String, workDirId: String?, sessionId: String?, isMetaRoot: Bool, knownDir: WorkDirectoryDto? = nil
    ) -> [Route] {
        guard let workDirId, let sessionId else { return [.workDirs(hostId: hostId)] }
        if case .conversation(hostId, _, sessionId, _, _)? = current.last { return current }
        let dir = knownDir ?? WorkDirectoryDto(id: workDirId, name: "", path: "", lastOpenedUtc: nil)
        if isMetaRoot { return NavStack.metaRootStack(hostId: hostId, workDir: dir, sessionId: sessionId) }
        return [.workDirs(hostId: hostId), .conversation(hostId: hostId, workDir: dir, sessionId: sessionId, isMetaRoot: false, title: nil)]
    }

    private func replaceTop(with route: Route) {
        _ = path.popLast()
        path.append(route)
    }

    private func blockedPrimary(_ id: String, _ reason: BlockReason) {
        switch reason {
        case .revoked:
            // The token is wiped, the pin kept: pair again with the same desktop.
            if supervisor.hostId == id { supervisor.disconnect(reason: .hosts) }
            env.tokens.delete(hostId: id)
            env.hosts.clearPairing(id: id)
            path = [.pairing(hostId: id)]
        case .identityChanged:
            if supervisor.hostId == id { supervisor.disconnect(reason: .forget) }
            env.tokens.delete(hostId: id)
            env.hosts.remove(id: id)
            let env = env
            Task {
                // The new pin can only come from the desktop itself: wait briefly for its advertisement.
                if let found = await BlockedView.rediscover(id, discover: env.discover), let fp = found.fp, let api = found.api,
                   let r = await env.resolve(found) {
                    env.hosts.savePendingPin(id: found.id, name: found.name, address: r.address, port: r.port, fingerprint: fp, api: api)
                    path = [.pairing(hostId: found.id)]
                } else {
                    path = [] // not seen on the network: pick it again on S1 or enter its address
                }
            }
        case .updateApp:
            openURL(BlockedView.releasesURL)
        case .updateDesktop:
            break
        }
    }
}

/// S6 route wrapper: owns the route's `ConversationModel` (and, on a Meta root, its S10 `MetaPanelModel`) in `@State`, so they
/// survive re-renders of the stack. The panel model runs with the screen, so chips and questions stay live while it is closed.
private struct ConversationDestination: View {
    let supervisor: ConnectionSupervisor
    let hostName: String
    let onMenu: (() -> Void)?
    let fakePanel: String?
    let onOpenAgent: (AgentNodeDto) -> Void
    @State private var model: ConversationModel
    @State private var size = CGSize.zero
    @Environment(\.layoutDirection) private var layoutDirection
    @State private var panel: MetaPanelModel?

    init(
        supervisor: ConnectionSupervisor, bus: AppEventBus, sessionId: String, isMetaRoot: Bool, workDir: WorkDirectoryDto, title: String?,
        hostName: String, onMenu: (() -> Void)?, readOnly: Bool = false, fakePanel: String? = nil,
        onOpenAgent: @escaping (AgentNodeDto) -> Void = { _ in }
    ) {
        self.supervisor = supervisor
        self.hostName = hostName
        self.onMenu = onMenu
        self.fakePanel = fakePanel
        self.onOpenAgent = onOpenAgent
        let model = ConversationModel(
            supervisor: supervisor, bus: bus, sessionId: sessionId, isMetaRoot: isMetaRoot, workDirName: workDir.name, title: title,
            workDirectoryId: workDir.id, readOnly: readOnly)
        let panelModel = isMetaRoot ? MetaPanelModel(
            supervisor: supervisor, bus: bus, sessionId: sessionId, workDirId: workDir.id,
            sendMessage: { [weak model] text in
                guard let model else { return false }
                return await model.composer.sendMessage(text)
            }) : nil
        // S6.d10 `open_plan:` opens the real S10.f plan sheet (with Build and comments) in the Meta panel.
        model.files?.onOpenPlan = { [weak panelModel] id in panelModel?.openPlanById(id) }
        _model = State(initialValue: model)
        _panel = State(initialValue: panelModel)
    }

    var body: some View {
        ConversationView(model: model, supervisor: supervisor, hostName: hostName, onMenu: onMenu, panel: panel) { agent in
            panel?.closePanel()
            onOpenAgent(agent)
        }
        .task(id: supervisor.epoch) { await panel?.run() }
        .onDisappear { panel?.stop() }
        .task { applyFakePanel() }
        .onGeometryChange(for: CGSize.self) { $0.size } action: { size = $0 }
        // F54: the Meta root (onMenu set) opens the drawer from a leading-edge drag; other screens keep the back swipe.
        .gesture(EdgeDrawerGesture(size: size, rtl: layoutDirection == .rightToLeft, enabled: onMenu != nil) { onMenu?() })
    }

    /// `-DysonFakePanel agents|plans|questions|plan` (screenshots and UI tests): open the panel on a tab, or plan 14's sheet.
    private func applyFakePanel() {
        guard let fakePanel, let panel, !panel.panelOpen else { return }
        switch fakePanel {
        case "plans": panel.togglePanel(); panel.selectTab(.plans)
        case "questions": panel.togglePanel(); panel.selectTab(.questions)
        case "plan": panel.openPlanById(14)
        default: panel.togglePanel()
        }
    }
}
