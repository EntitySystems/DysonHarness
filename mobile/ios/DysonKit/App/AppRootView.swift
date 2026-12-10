import SwiftUI

/// Root of the app: S1 Hosts with the LAYOUT navigation graph. S2 and S9 are sheets; S3, S4 and S8 are routes.
public struct AppRootView: View {
    private enum Sheet: String, Identifiable {
        case manual, about
        var id: String { rawValue }
    }

    @State private var env: AppEnvironment
    @State private var supervisor: ConnectionSupervisor
    @State private var hosts: HostsModel
    @State private var path: [Route]
    @State private var sheet: Sheet?
    @Environment(\.scenePhase) private var scenePhase
    @Environment(\.openURL) private var openURL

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
        case "manual": sheet = .manual
        case "about": sheet = .about
        default:
            // Cold start: the most recently paired host that still has a token opens on S4 (S1 stays below it).
            let paired = env.hosts.all().filter(\.isPaired).sorted { ($0.pairedUtc ?? "") > ($1.pairedUtc ?? "") }
            if let h = paired.first(where: { env.tokens.load(hostId: $0.id) != nil }) { path = [.workDirs(hostId: h.id)] }
        }
        _path = State(initialValue: path)
        _sheet = State(initialValue: sheet)
    }

    public var body: some View {
        NavigationStack(path: $path) {
            HostsView(model: hosts, onOpen: { path.append($0) }, onEnterAddress: { sheet = .manual }, onAbout: { sheet = .about })
                .navigationDestination(for: Route.self, destination: destination)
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
            }
        }
        .onChange(of: supervisor.state, initial: true) { _, state in
            // Revoked, identity changed or api mismatch replaces everything above S1.
            guard let reason = BlockReason.from(state), let id = supervisor.hostId else { return }
            let route = Route.blocked(hostId: id, reason: reason)
            if path != [route] { path = [route] }
        }
        .onChange(of: path) { old, path in
            if path.isEmpty { hosts.merge() }
            // Leaving S4 by Back or swipe ends the connection like "Switch desktop"; S8 replacing S4 keeps it for its actions.
            let onS4 = { (p: [Route]) -> Bool in p.contains { if case .workDirs = $0 { true } else { false } } }
            let onS8 = { (p: [Route]) -> Bool in p.contains { if case .blocked = $0 { true } else { false } } }
            if onS4(old), !onS4(path), !onS8(path), supervisor.hostId != nil { supervisor.disconnect(reason: .hosts) }
        }
        .onChange(of: scenePhase) { _, phase in
            switch phase {
            case .background: supervisor.enterBackground()
            case .active: supervisor.enterForeground()
            default: break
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
                WorkDirsPlaceholderView(host: host, supervisor: supervisor) {
                    supervisor.disconnect(reason: .hosts)
                    path = []
                }
            }
        case .blocked(let id, let reason):
            BlockedView(reason: reason, onPrimary: { blockedPrimary(id, reason) }, onBack: {
                if supervisor.hostId == id { supervisor.disconnect(reason: .hosts) }
                path = []
            })
            .navigationBarBackButtonHidden()
        }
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
