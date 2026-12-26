import Foundation
import Testing
@testable import DysonKit

struct KnownHostsMigrationTests {
    private func suite() throws -> (UserDefaults, String) {
        let name = "test.migrate.\(UUID().uuidString)"
        return (try #require(UserDefaults(suiteName: name)), name)
    }

    @Test func copiesTheOldListOnceAndKeepsIt() throws {
        let (old, oldName) = try suite(), (group, groupName) = try suite()
        defer { old.removePersistentDomain(forName: oldName); group.removePersistentDomain(forName: groupName) }
        let legacy = KnownHostsStore(defaults: old)
        legacy.savePendingPin(id: "h", name: "PC", address: "10.0.0.2", port: 47100, fingerprint: String(repeating: "a", count: 64), api: 1)
        legacy.markPaired(id: "h", deviceId: "dev", deviceName: "iPhone")

        #expect(KnownHostsStore.migrate(from: old, to: group))
        let migrated = KnownHostsStore(defaults: group)
        #expect(migrated.all() == legacy.all() && migrated.host(id: "h")?.isPaired == true)
        // The old value stays (a downgrade still finds its hosts).
        #expect(old.data(forKey: KnownHostsStore.key) != nil)

        // Never again: a later change in the group (even Forget of every host) is not overwritten.
        migrated.remove(id: "h")
        #expect(!KnownHostsStore.migrate(from: old, to: group))
        #expect(migrated.all().isEmpty)
    }

    @Test func nothingToMigrate() throws {
        let (old, oldName) = try suite(), (group, groupName) = try suite()
        defer { old.removePersistentDomain(forName: oldName); group.removePersistentDomain(forName: groupName) }
        #expect(!KnownHostsStore.migrate(from: old, to: group))
        #expect(group.object(forKey: KnownHostsStore.key) == nil)
    }

    @Test func groupAlreadyHasAListWins() throws {
        let (old, oldName) = try suite(), (group, groupName) = try suite()
        defer { old.removePersistentDomain(forName: oldName); group.removePersistentDomain(forName: groupName) }
        KnownHostsStore(defaults: old).savePendingPin(id: "old", name: "Old", address: "a", port: 1, fingerprint: "aa", api: 1)
        KnownHostsStore(defaults: group).savePendingPin(id: "new", name: "New", address: "b", port: 1, fingerprint: "bb", api: 1)
        #expect(!KnownHostsStore.migrate(from: old, to: group))
        #expect(KnownHostsStore(defaults: group).all().map(\.id) == ["new"])
    }
}
