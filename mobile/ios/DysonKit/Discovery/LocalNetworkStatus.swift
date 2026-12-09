import Foundation
import Network

/// Local-network permission as seen from the Bonjour browser (physical device only: the simulator never enforces it).
nonisolated enum LocalNetworkStatus: Equatable, Sendable {
    case unknown
    case ready
    /// The system prompt is probably showing; becomes `denied` after `HostBrowser.permissionGrace`.
    case waitingForPermission
    case denied

    /// `kDNSServiceErr_PolicyDenied` (-65570): what `NWBrowser` reports while the permission is not granted.
    static let policyDenied: Int32 = -65570

    static func isDenial(_ state: NWBrowser.State) -> Bool {
        if case .waiting(.dns(let code)) = state { return code == policyDenied }
        return false
    }
}
