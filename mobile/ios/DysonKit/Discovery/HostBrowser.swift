import Foundation
import Network

/// One desktop found on the network, merged by TXT `id` (a renamed "Dyson (2)" or two interfaces are one row).
nonisolated struct DiscoveredHost: Equatable, Sendable, Identifiable {
    var id: String
    var name: String
    var ver: String?
    var api: Int?
    var fp: String?
    var incompatible: TxtIncompatibility?
    var endpoints: [NWEndpoint]
    var compatible: Bool { incompatible == nil }
}

nonisolated struct Discovery: Equatable, Sendable {
    var hosts: [DiscoveredHost] = []
    var status: LocalNetworkStatus = .unknown
    /// The browser could not start (S1 `hosts_discovery_failed`).
    var failed = false
}

nonisolated enum DiscoveryMerge {
    struct Service: Sendable {
        var serviceName: String
        var txt: [String: String]
        var endpoint: NWEndpoint
    }

    /// Dedupes by TXT `id` (services without one are dropped), sorted by name.
    static func hosts(from services: [Service], appMajor: Int = Contract.apiMajor) -> [DiscoveredHost] {
        var byId: [String: DiscoveredHost] = [:]
        for s in services {
            guard let t = TxtRecord.parse(serviceName: s.serviceName, txt: s.txt, appMajor: appMajor) else { continue }
            if var h = byId[t.id] {
                h.endpoints.append(s.endpoint)
                byId[t.id] = h
            } else {
                byId[t.id] = DiscoveredHost(id: t.id, name: t.name, ver: t.ver, api: t.api, fp: t.fp, incompatible: t.incompatible, endpoints: [s.endpoint])
            }
        }
        return byId.values.sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
    }
}

/// Bonjour discovery of `_dysonharness._tcp` (F1, F2). `discover()` is cold: browsing runs while the stream is consumed.
nonisolated struct HostBrowser: Sendable {
    /// How long a policy-denied browser shows "waiting for permission" before it counts as denied.
    static let permissionGrace: TimeInterval = 5

    var permissionGrace = HostBrowser.permissionGrace

    func discover() -> AsyncStream<Discovery> {
        AsyncStream(bufferingPolicy: .bufferingNewest(1)) { continuation in
            let session = BrowseSession(grace: permissionGrace, continuation: continuation)
            session.start()
            continuation.onTermination = { _ in session.stop() }
        }
    }

    /// Resolves a host to a connectable address (IPv4 preferred) by opening a TCP connection to its service endpoint.
    func resolve(_ host: DiscoveredHost, timeout: TimeInterval = 5) async -> (address: String, port: Int)? {
        for version in [NWProtocolIP.Options.Version.v4, .any] {
            for endpoint in host.endpoints {
                if let r = await Self.connect(endpoint, version: version, timeout: timeout) { return r }
            }
        }
        return nil
    }

    private static func connect(_ endpoint: NWEndpoint, version: NWProtocolIP.Options.Version, timeout: TimeInterval) async -> (address: String, port: Int)? {
        let params = NWParameters.tcp
        if let ip = params.defaultProtocolStack.internetProtocol as? NWProtocolIP.Options { ip.version = version }
        let connection = NWConnection(to: endpoint, using: params)
        let queue = DispatchQueue(label: "dyson.resolve")
        return await withCheckedContinuation { (cont: CheckedContinuation<(address: String, port: Int)?, Never>) in
            let once = OnceBox(cont)
            connection.stateUpdateHandler = { state in
                switch state {
                case .ready:
                    var result: (String, Int)?
                    if case .hostPort(let host, let port)? = connection.currentPath?.remoteEndpoint {
                        result = (Self.addressString(host), Int(port.rawValue))
                    }
                    connection.cancel()
                    once.resume(result)
                case .failed, .cancelled: once.resume(nil)
                default: break
                }
            }
            connection.start(queue: queue)
            queue.asyncAfter(deadline: .now() + timeout) { connection.cancel(); once.resume(nil) }
        }
    }

    static func addressString(_ host: NWEndpoint.Host) -> String {
        let s: String
        switch host {
        case .ipv4(let a): s = "\(a)"
        case .ipv6(let a): s = "\(a)"
        case .name(let n, _): s = n
        @unknown default: s = "\(host)"
        }
        return String(s.split(separator: "%", maxSplits: 1)[0]) // drop the interface scope ("fe80::1%en0")
    }
}

private nonisolated final class OnceBox: @unchecked Sendable {
    private let lock = NSLock()
    private var cont: CheckedContinuation<(address: String, port: Int)?, Never>?
    init(_ c: CheckedContinuation<(address: String, port: Int)?, Never>) { cont = c }
    func resume(_ value: (String, Int)?) {
        lock.lock(); let c = cont; cont = nil; lock.unlock()
        c?.resume(returning: value.map { (address: $0.0, port: $0.1) })
    }
}

/// Everything here runs on `queue`, so the mutable state needs no lock.
private nonisolated final class BrowseSession: @unchecked Sendable {
    private let queue = DispatchQueue(label: "dyson.browse")
    private let grace: TimeInterval
    private let continuation: AsyncStream<Discovery>.Continuation
    private var browser: NWBrowser?
    private var discovery = Discovery()
    private var permissionTimer: DispatchWorkItem?

    init(grace: TimeInterval, continuation: AsyncStream<Discovery>.Continuation) {
        self.grace = grace
        self.continuation = continuation
    }

    func start() {
        let browser = NWBrowser(for: .bonjourWithTXTRecord(type: Contract.serviceType, domain: nil), using: .tcp)
        self.browser = browser
        browser.stateUpdateHandler = { [weak self] in self?.stateChanged($0) }
        browser.browseResultsChangedHandler = { [weak self] results, _ in self?.resultsChanged(results) }
        browser.start(queue: queue)
    }

    func stop() {
        queue.async { [self] in
            permissionTimer?.cancel()
            browser?.cancel()
            browser = nil
        }
    }

    private func publish() { continuation.yield(discovery) }

    private func stateChanged(_ state: NWBrowser.State) {
        switch state {
        case .ready:
            permissionTimer?.cancel()
            discovery.status = .ready
            discovery.failed = false
        case .waiting where LocalNetworkStatus.isDenial(state):
            guard discovery.status != .denied, discovery.status != .waitingForPermission else { return }
            discovery.status = .waitingForPermission
            let item = DispatchWorkItem { [weak self] in
                guard let self, discovery.status == .waitingForPermission else { return }
                discovery.status = .denied
                publish()
            }
            permissionTimer = item
            queue.asyncAfter(deadline: .now() + grace, execute: item)
        case .failed:
            discovery.failed = true
        default: return
        }
        publish()
    }

    private func resultsChanged(_ results: Set<NWBrowser.Result>) {
        let services: [DiscoveryMerge.Service] = results.compactMap { r in
            guard case .service(let name, _, _, _) = r.endpoint else { return nil }
            var txt: [String: String] = [:]
            if case .bonjour(let record) = r.metadata { txt = record.dictionary }
            return DiscoveryMerge.Service(serviceName: name, txt: txt, endpoint: r.endpoint)
        }
        discovery.hosts = DiscoveryMerge.hosts(from: services)
        publish()
    }
}
