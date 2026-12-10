import Foundation
import os

/// A desktop the user pinned or paired. `fingerprint` is the pin (lowercase hex) and is never replaced silently: a host paired
/// once keeps its pin until Forget (or S8.b forget and pair). The token itself lives in `TokenStore`; `isPaired` means
/// "paired once" and survives a token wipe.
nonisolated struct KnownHost: Codable, Equatable, Sendable, Identifiable {
    var id: String
    var name: String
    var address: String
    var port: Int
    var fingerprint: String
    var api: Int
    var deviceId: String?
    var deviceName: String?
    var pairedUtc: String?

    var isPaired: Bool { pairedUtc != nil }
    var endpoint: HostEndpoint { HostEndpoint(id: id, address: address, port: port, fingerprint: fingerprint) }
}

/// UserDefaults-backed host list (injectable suite for tests). Read-modify-write is serialized by a lock.
nonisolated final class KnownHostsStore: @unchecked Sendable { // UserDefaults is thread-safe
    static let key = "knownHosts.v1"

    private let defaults: UserDefaults
    private let lock = OSAllocatedUnfairLock()

    init(defaults: UserDefaults = .standard) { self.defaults = defaults }

    func all() -> [KnownHost] {
        guard let data = defaults.data(forKey: Self.key) else { return [] }
        return (try? JSONDecoder().decode([KnownHost].self, from: data)) ?? [] // a corrupt list reads as empty: the user pairs again
    }

    func host(id: String) -> KnownHost? { all().first { $0.id == id } }

    private func update(_ change: (inout [KnownHost]) -> Void) {
        lock.withLockUnchecked {
            var hosts = all()
            change(&hosts)
            defaults.set(try? JSONEncoder().encode(hosts), forKey: Self.key)
        }
    }

    /// Remembers a host and its pin before pairing. A host paired once keeps its pin (only its name, address and api change);
    /// an unpaired entry is overwritten.
    func savePendingPin(id: String, name: String, address: String, port: Int, fingerprint: String, api: Int) {
        update { hosts in
            if let i = hosts.firstIndex(where: { $0.id == id && $0.isPaired }) {
                hosts[i].name = name; hosts[i].address = address; hosts[i].port = port; hosts[i].api = api
            } else {
                hosts.removeAll { $0.id == id }
                hosts.append(KnownHost(id: id, name: name, address: address, port: port, fingerprint: fingerprint.lowercased(), api: api))
            }
        }
    }

    /// Remembers the address that worked.
    func updateAddress(id: String, address: String, port: Int) {
        update { hosts in
            if let i = hosts.firstIndex(where: { $0.id == id }) { hosts[i].address = address; hosts[i].port = port }
        }
    }

    func markPaired(id: String, deviceId: String, deviceName: String, at date: Date = Date()) {
        update { hosts in
            if let i = hosts.firstIndex(where: { $0.id == id }) {
                hosts[i].deviceId = deviceId; hosts[i].deviceName = deviceName
                hosts[i].pairedUtc = date.formatted(.iso8601.year().month().day().time(includingFractionalSeconds: false).timeZone(separator: .omitted))
            }
        }
    }

    /// Token wiped (revoked / invalid): the device is gone, the host stays known (paired section) with its pin.
    func clearPairing(id: String) {
        update { hosts in
            if let i = hosts.firstIndex(where: { $0.id == id }) { hosts[i].deviceId = nil; hosts[i].deviceName = nil }
        }
    }

    func remove(id: String) { update { $0.removeAll { $0.id == id } } }
}
