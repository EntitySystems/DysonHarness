import Foundation
import Security

/// What pairing delivers once (C5): the bearer token, the pin it belongs to and this device's id.
nonisolated struct StoredCredentials: Codable, Equatable, Sendable {
    var token: String
    var fingerprint: String
    var deviceId: String
}

/// Keychain generic passwords: service `co.entitysystems.dysonremote.token`, account = host id, value = JSON `StoredCredentials`,
/// `AfterFirstUnlockThisDeviceOnly`. `accessGroup` is nil unless a shared group is wanted (unsigned test runs have none; on a
/// device nil falls into the app's first declared group, which is the shared one).
nonisolated final class TokenStore: Sendable {
    static let defaultService = "co.entitysystems.dysonremote.token"
    static let launchedKey = "didLaunchBefore"

    private let service: String
    private let accessGroup: String?

    init(service: String = TokenStore.defaultService, accessGroup: String? = nil) {
        self.service = service
        self.accessGroup = accessGroup
    }

    private func query(_ hostId: String?) -> [String: Any] {
        var q: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service]
        if let hostId { q[kSecAttrAccount as String] = hostId }
        if let accessGroup { q[kSecAttrAccessGroup as String] = accessGroup }
        return q
    }

    /// The OSStatus of the last failed call is returned so callers (and tests) can tell "Keychain unavailable" from a bug.
    @discardableResult
    func save(_ credentials: StoredCredentials, hostId: String) -> OSStatus {
        guard let data = try? JSONEncoder().encode(credentials) else { return errSecParam }
        let update = SecItemUpdate(query(hostId) as CFDictionary, [kSecValueData as String: data] as CFDictionary)
        if update != errSecItemNotFound { return update }
        var add = query(hostId)
        add[kSecValueData as String] = data
        add[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly
        return SecItemAdd(add as CFDictionary, nil)
    }

    func load(hostId: String) -> StoredCredentials? {
        var q = query(hostId)
        q[kSecReturnData as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitOne
        var out: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess, let data = out as? Data else { return nil }
        return try? JSONDecoder().decode(StoredCredentials.self, from: data)
    }

    /// Forget, revoke and 401 all end here, so the phone cache of that host's pictures goes with the token.
    /// ponytail: wipes every host's pictures, not just `hostId`'s (the cache is a 64 MiB convenience that refills on demand).
    func delete(hostId: String) {
        SecItemDelete(query(hostId) as CFDictionary)
        WorkImageCache.wipe()
    }

    /// Every item of this service.
    func deleteAll() {
        SecItemDelete(query(nil) as CFDictionary)
        WorkImageCache.wipe()
    }

    func hostIds() -> [String] {
        var q = query(nil)
        q[kSecReturnAttributes as String] = true
        q[kSecMatchLimit as String] = kSecMatchLimitAll
        var out: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess, let rows = out as? [[String: Any]] else { return [] }
        return rows.compactMap { $0[kSecAttrAccount as String] as? String }
    }

    /// Keychain items survive an uninstall; the first launch of a fresh install (no `didLaunchBefore`) wipes stale tokens.
    func purgeOnFirstLaunch(defaults: UserDefaults = .standard) {
        guard !defaults.bool(forKey: Self.launchedKey) else { return }
        deleteAll()
        defaults.set(true, forKey: Self.launchedKey)
    }
}
