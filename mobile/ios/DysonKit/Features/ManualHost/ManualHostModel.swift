import Foundation
import Observation

/// S2 Manual entry (F3, F5): probe `GET /info` with a capturing pin, then the user confirms the fingerprint.
@Observable @MainActor
final class ManualHostModel {
    struct Found: Equatable {
        var info: InfoDto
        var fingerprint: String
        var address: String
        var port: Int
    }

    var host = ""
    var port = String(Contract.defaultPort)
    private(set) var loading = false
    private(set) var error: String?
    /// Non-nil on the fingerprint step (S2.b).
    private(set) var found: Found?

    @ObservationIgnored private let env: AppEnvironment

    init(env: AppEnvironment) { self.env = env }

    var canConnect: Bool { !loading && !host.trimmingCharacters(in: .whitespaces).isEmpty && !port.isEmpty }

    func connect() async {
        let address = host.trimmingCharacters(in: .whitespacesAndNewlines)
        guard let p = Int(port.trimmingCharacters(in: .whitespaces)), (1...65535).contains(p), HostEndpoint.isValidHost(address) else {
            error = L("manual_error_unreachable")
            return
        }
        loading = true
        error = nil
        let result = await env.probe(address, p)
        loading = false
        switch result {
        case .ok(let info, let fp): found = Found(info: info, fingerprint: fp, address: address, port: p)
        case .fingerprintMismatch: error = L("manual_error_fingerprint_mismatch")
        case .notDyson: error = L("manual_error_not_dyson")
        case .unreachable: error = L("manual_error_unreachable")
        }
    }

    /// "Fingerprint matches": saves the pin and goes to S3 (or S8.c when the versions differ, F4). A paired host whose pin
    /// differs goes to S8.b and the store is left alone.
    func confirm() -> Route? {
        guard let f = found else { return nil }
        if let known = env.hosts.host(id: f.info.id), known.isPaired, !Fingerprint.matches(f.fingerprint, known.fingerprint) {
            return .blocked(hostId: f.info.id, reason: .identityChanged)
        }
        if let gate = BlockReason.gate(serverApi: f.info.api) { return .blocked(hostId: f.info.id, reason: gate) }
        env.hosts.savePendingPin(id: f.info.id, name: f.info.name, address: f.address, port: f.port, fingerprint: f.fingerprint, api: f.info.api)
        return .pairing(hostId: f.info.id)
    }
}
