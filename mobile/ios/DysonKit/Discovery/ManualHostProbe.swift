import Foundation

nonisolated enum ManualProbeResult: Equatable, Sendable {
    /// `/info` answered and the certificate hash the server presented equals `info.fingerprint`: show it for the user to confirm.
    case ok(info: InfoDto, fingerprint: String)
    /// The presented certificate does not hash to the fingerprint `/info` claims (`manual_error_fingerprint_mismatch`).
    case fingerprintMismatch
    /// Something answered, but it is not a Dyson `/info` (`manual_error_not_dyson`).
    case notDyson
    case unreachable
}

/// Manual entry (F3): a capture-mode `GET /api/remote/info` (3 s) trusting any certificate once, to read its hash (TOFU).
/// Nothing but `/info` is ever sent through this client.
nonisolated struct ManualHostProbe: Sendable {
    typealias Factory = @Sendable (_ address: String, _ port: Int) -> (client: HttpClient, capture: PinnedSessionDelegate)

    static let timeout: TimeInterval = 3

    var makeClient: Factory = { HttpClient.capturing(address: $0, port: $1) }

    func probe(address: String, port: Int) async -> ManualProbeResult {
        guard HostEndpoint.isValidHost(address), (1...65535).contains(port) else { return .unreachable }
        let (client, capture) = makeClient(address, port)
        switch await client.info(timeout: Self.timeout) {
        case .ok(let info):
            guard Fingerprint.isValid(info.fingerprint) else { return .notDyson }
            guard let seen = capture.capturedLeafHash else { return .unreachable }
            return Fingerprint.matches(seen, info.fingerprint) ? .ok(info: info, fingerprint: seen) : .fingerprintMismatch
        case .unreachable, .pinMismatch, .rateLimited: return .unreachable
        case .serverError, .httpError, .notFound, .unauthorized: return .notDyson
        }
    }
}
