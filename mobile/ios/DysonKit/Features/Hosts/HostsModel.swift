import Foundation
import Observation

/// S1.b row: `online` = found on the network now; `identityChanged` = found with a certificate other than the pin (F6).
struct PairedRow: Identifiable, Equatable {
    var host: KnownHost
    var online: Bool
    var identityChanged: Bool
    /// Paired, but the token is gone (wiped after a revoke): the status line says `hosts_needs_pairing`; a tap goes to S3.
    var needsPairing = false
    var id: String { host.id }
}

/// S1 Hosts (F1, F2, F4, F12): paired hosts first (newest pairing first), then the ones found on this network.
@Observable @MainActor
final class HostsModel {
    private(set) var paired: [PairedRow] = []
    private(set) var onNetwork: [DiscoveredHost] = []
    private(set) var status: LocalNetworkStatus = .unknown
    private(set) var failed = false
    /// The row whose tap is still resolving; other taps wait.
    private(set) var busyId: String?
    /// Name of a discovered host that could not be resolved (inline S0.b).
    private(set) var unreachable: String?
    /// Bumped by `retryDiscovery`; the view restarts `run()` when it changes.
    private(set) var scan = 0

    @ObservationIgnored private let env: AppEnvironment
    @ObservationIgnored private let supervisor: ConnectionSupervisor
    @ObservationIgnored private var discovery = Discovery()

    init(env: AppEnvironment, supervisor: ConnectionSupervisor) {
        self.env = env
        self.supervisor = supervisor
        merge()
    }

    var isEmpty: Bool { paired.isEmpty && onNetwork.isEmpty }

    /// Browses while the caller's task runs (S1 on screen).
    func run() async {
        merge()
        for await d in env.discover() { apply(d) }
    }

    func apply(_ d: Discovery) {
        discovery = d
        merge()
    }

    func retryDiscovery() {
        discovery = Discovery()
        merge()
        scan += 1
    }

    /// Re-reads the stored hosts against the latest discovery.
    func merge() {
        let found = Dictionary(discovery.hosts.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })
        let hosts = env.hosts.all().filter(\.isPaired).sorted { ($0.pairedUtc ?? "") > ($1.pairedUtc ?? "") }
        paired = hosts.map { h in
            let d = found[h.id]
            return PairedRow(
                host: h, online: d != nil, identityChanged: d?.fp.map { !Fingerprint.matches($0, h.fingerprint) } ?? false,
                needsPairing: env.tokens.load(hostId: h.id) == nil)
        }
        let ids = Set(hosts.map(\.id))
        onNetwork = discovery.hosts.filter { !ids.contains($0.id) }
        status = discovery.status
        failed = discovery.failed
    }

    /// Tap on a paired row: identity changed -> S8.b; version gate -> S8.c; token -> S4; else pair again (S3).
    func open(_ row: PairedRow) async -> Route {
        let h = row.host
        if row.identityChanged { return .blocked(hostId: h.id, reason: .identityChanged) }
        let found = discovery.hosts.first { $0.id == h.id }
        if let gate = BlockReason.gate(serverApi: found?.api ?? h.api) { return .blocked(hostId: h.id, reason: gate) }
        if let found {
            // Remember the address discovery reports now (the desktop's address or port may have changed).
            busyId = h.id
            if let r = await env.resolve(found), r.address != h.address || r.port != h.port {
                env.hosts.updateAddress(id: h.id, address: r.address, port: r.port)
            }
            busyId = nil
        }
        return env.tokens.load(hostId: h.id) != nil ? .workDirs(hostId: h.id) : .pairing(hostId: h.id)
    }

    /// Tap on a discovered row: incompatible -> S8.c; a paired host's pin it does not match -> S8.b; otherwise remember its
    /// pin and go to S3. Nil when it cannot be reached.
    func open(_ host: DiscoveredHost) async -> Route? {
        unreachable = nil
        guard host.compatible, let fp = host.fp, let api = host.api else {
            // An api mismatch says which side to update; a missing tls/fp means this desktop cannot be paired yet.
            return .blocked(hostId: host.id, reason: BlockReason.gate(serverApi: host.api) ?? .updateDesktop)
        }
        if let known = env.hosts.host(id: host.id), known.isPaired, !Fingerprint.matches(fp, known.fingerprint) {
            return .blocked(hostId: host.id, reason: .identityChanged)
        }
        busyId = host.id
        defer { busyId = nil }
        guard let r = await env.resolve(host) else {
            unreachable = host.name
            return nil
        }
        env.hosts.savePendingPin(id: host.id, name: host.name, address: r.address, port: r.port, fingerprint: fp, api: api)
        return .pairing(hostId: host.id)
    }

    /// Forget (F12): wipes the token and the known host, then a best-effort `DELETE /me` (3 s) with the old token.
    func forget(_ id: String) async {
        let creds = env.tokens.load(hostId: id), host = env.hosts.host(id: id)
        if supervisor.hostId == id { supervisor.disconnect(reason: .forget) }
        env.tokens.delete(hostId: id)
        env.hosts.remove(id: id)
        merge()
        if let creds, let host { _ = await env.http(host.endpoint).deleteMe(token: creds.token, timeout: 3) }
    }
}
