import Foundation
import Security
import Testing
@testable import DysonKit

/// The tests are hosted in the ad-hoc signed app (scripts/mac-build.sh SIM_SIGNING), so the Keychain works on the simulator.
/// A build with CODE_SIGNING_ALLOWED=NO has no keychain entitlement (errSecMissingEntitlement, -34018); real Keychain behaviour is
/// then covered on a signed build. Any other failing status is a real bug and is reported by `keychainProbe`.
private nonisolated let keychainProbeStatus: OSStatus = {
    let s = TokenStore(service: "test.dyson.probe.\(UUID().uuidString)")
    defer { s.deleteAll() }
    return s.save(StoredCredentials(token: "dyson1.p", fingerprint: "", deviceId: ""), hostId: "p")
}()

struct TokenStoreTests {
    @Test func keychainProbe() {
        #expect(keychainProbeStatus == errSecSuccess || keychainProbeStatus == errSecMissingEntitlement, "unexpected keychain status \(keychainProbeStatus)")
    }

    private func store() -> TokenStore { TokenStore(service: "test.dyson.\(UUID().uuidString)") }
    private let creds = StoredCredentials(token: "dyson1.abc", fingerprint: String(repeating: "a", count: 64), deviceId: "dev")

    @Test(.enabled(if: keychainProbeStatus == errSecSuccess, "no keychain entitlement on the unsigned test host"))
    func roundTripUpdateAndDelete() {
        let s = store()
        defer { s.deleteAll() }
        let status = s.save(creds, hostId: "h1")
        #expect(status == errSecSuccess, "keychain status \(status)")
        #expect(s.load(hostId: "h1") == creds)
        var changed = creds
        changed.token = "dyson1.new"
        #expect(s.save(changed, hostId: "h1") == errSecSuccess)
        #expect(s.load(hostId: "h1")?.token == "dyson1.new")
        #expect(s.save(creds, hostId: "h2") == errSecSuccess)
        #expect(Set(s.hostIds()) == ["h1", "h2"])
        s.delete(hostId: "h1")
        #expect(s.load(hostId: "h1") == nil && s.hostIds() == ["h2"])
        #expect(s.load(hostId: "missing") == nil)
    }

    @Test(.enabled(if: keychainProbeStatus == errSecSuccess, "no keychain entitlement on the unsigned test host"))
    func purgeOnFirstLaunchWipesOnce() throws {
        let s = store()
        defer { s.deleteAll() }
        let suite = "test.defaults.\(UUID().uuidString)"
        let defaults = try #require(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        #expect(s.save(creds, hostId: "h1") == errSecSuccess)
        s.purgeOnFirstLaunch(defaults: defaults)
        #expect(s.hostIds().isEmpty && defaults.bool(forKey: TokenStore.launchedKey))
        #expect(s.save(creds, hostId: "h1") == errSecSuccess)
        s.purgeOnFirstLaunch(defaults: defaults)
        #expect(s.load(hostId: "h1") == creds)
    }
}

struct KnownHostsStoreTests {
    private func make() throws -> (KnownHostsStore, UserDefaults, String) {
        let suite = "test.hosts.\(UUID().uuidString)"
        let d = try #require(UserDefaults(suiteName: suite))
        return (KnownHostsStore(defaults: d), d, suite)
    }

    @Test func pendingPinThenPairedThenCleared() throws {
        let (s, d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        let fp = String(repeating: "A", count: 64)
        s.savePendingPin(id: "h", name: "PC", address: "10.0.0.2", port: 47100, fingerprint: fp, api: 1)
        var h = try #require(s.host(id: "h"))
        #expect(h.fingerprint == fp.lowercased() && !h.isPaired)

        s.markPaired(id: "h", deviceId: "dev", deviceName: "iPhone")
        h = try #require(s.host(id: "h"))
        #expect(h.isPaired && h.deviceId == "dev" && h.deviceName == "iPhone")
        #expect(DysonDate.parse(h.pairedUtc) != nil)

        // A paired host keeps its pin, whatever a later discovery claims.
        s.savePendingPin(id: "h", name: "PC2", address: "10.0.0.9", port: 47101, fingerprint: String(repeating: "b", count: 64), api: 1)
        h = try #require(s.host(id: "h"))
        #expect(h.fingerprint == fp.lowercased() && h.name == "PC2" && h.address == "10.0.0.9" && h.isPaired)

        // A token wipe keeps the host known (paired section) with its pin.
        s.clearPairing(id: "h")
        h = try #require(s.host(id: "h"))
        #expect(h.isPaired && h.deviceId == nil && h.deviceName == nil && h.fingerprint == fp.lowercased())
        #expect(h.endpoint == HostEndpoint(id: "h", address: "10.0.0.9", port: 47101, fingerprint: fp.lowercased()))

        // ...and a later unauthenticated TXT fingerprint never replaces it.
        s.savePendingPin(id: "h", name: "PC3", address: "10.0.0.3", port: 1, fingerprint: String(repeating: "c", count: 64), api: 1)
        h = try #require(s.host(id: "h"))
        #expect(h.fingerprint == fp.lowercased() && h.name == "PC3" && h.isPaired)
    }

    @Test func unpairedPinIsReplacedPairedPinOnlyByRemove() throws {
        let (s, d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        let a = String(repeating: "a", count: 64), b = String(repeating: "b", count: 64), c = String(repeating: "c", count: 64)
        s.savePendingPin(id: "h", name: "PC", address: "10.0.0.2", port: 1, fingerprint: a, api: 1)
        s.savePendingPin(id: "h", name: "PC", address: "10.0.0.2", port: 1, fingerprint: b, api: 1) // abandoned pin
        #expect(s.host(id: "h")?.fingerprint == b)
        s.markPaired(id: "h", deviceId: "d", deviceName: "n")
        s.savePendingPin(id: "h", name: "PC", address: "10.0.0.2", port: 1, fingerprint: c, api: 1)
        #expect(s.host(id: "h")?.fingerprint == b)
        s.remove(id: "h") // Forget / S8.b forget and pair
        s.savePendingPin(id: "h", name: "PC", address: "10.0.0.2", port: 1, fingerprint: c, api: 1)
        #expect(s.host(id: "h")?.fingerprint == c)
    }

    @Test func storedHostsWithoutNewFieldsStillDecode() throws {
        let (s, d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        let json = #"[{"id":"h","name":"PC","address":"10.0.0.2","port":47100,"fingerprint":"ab","api":1,"pairedUtc":"2026-01-01T00:00:00Z"}]"#
        d.set(Data(json.utf8), forKey: KnownHostsStore.key)
        #expect(s.host(id: "h")?.isPaired == true)
    }

    @Test func updateRemoveAndCorruptData() throws {
        let (s, d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        s.savePendingPin(id: "a", name: "A", address: "1.1.1.1", port: 1, fingerprint: String(repeating: "a", count: 64), api: 1)
        s.savePendingPin(id: "b", name: "B", address: "2.2.2.2", port: 2, fingerprint: String(repeating: "b", count: 64), api: 1)
        s.updateAddress(id: "a", address: "3.3.3.3", port: 9)
        #expect(s.host(id: "a")?.address == "3.3.3.3" && s.host(id: "a")?.port == 9)
        s.remove(id: "a")
        #expect(s.all().map(\.id) == ["b"])
        d.set(Data("garbage".utf8), forKey: KnownHostsStore.key)
        #expect(s.all().isEmpty)
    }
}

struct AppEventBusTests {
    private let topic = Topic<Int>("t", buffer: 2)

    @Test func noSubscriberDropsAndThereIsNoReplay() async {
        let bus = AppEventBus()
        bus.publish(topic, 1)
        let stream = bus.subscribe(topic)
        bus.publish(topic, 2)
        var it = stream.makeAsyncIterator()
        #expect(await it.next() == 2)
    }

    @Test func everySubscriberGetsTheEvent() async {
        let bus = AppEventBus()
        let a = bus.subscribe(topic), b = bus.subscribe(topic)
        #expect(bus.subscriberCount(topic) == 2)
        bus.publish(topic, 7)
        var ia = a.makeAsyncIterator(), ib = b.makeAsyncIterator()
        let x = await ia.next(), y = await ib.next()
        #expect(x == 7 && y == 7)
    }

    @Test func bufferKeepsTheNewestAndDropsOldest() async {
        let bus = AppEventBus()
        let s = bus.subscribe(topic)
        for i in 1...5 { bus.publish(topic, i) }
        var it = s.makeAsyncIterator()
        let x = await it.next(), y = await it.next()
        #expect(x == 4 && y == 5)
    }

    @Test func topicsAreIsolatedByName() async {
        let bus = AppEventBus()
        let other = Topic<Int>("other", buffer: 2)
        let s = bus.subscribe(topic)
        bus.publish(other, 1)
        bus.publish(topic, 2)
        var it = s.makeAsyncIterator()
        #expect(await it.next() == 2)
    }

    @Test func subscriptionIsRemovedWhenConsumerEnds() async {
        let bus = AppEventBus()
        let task = Task { for await _ in bus.subscribe(topic) {} }
        #expect(await eventually { bus.hasSubscribers(topic) })
        task.cancel()
        #expect(await eventually { !bus.hasSubscribers(topic) })
    }

    @Test func topicNamesMatchAndroid() {
        #expect(Topics.hub("h").name == "hub/h" && Topics.hub("h").buffer == 256)
        #expect(Topics.session("s").name == "session/s")
        #expect(Topics.metaAgents("s").name == "meta/s/agents" && Topics.metaAgents("s").buffer == 16)
        #expect(Topics.plans("w").name == "plans/w")
        #expect(Topics.metaHud("s").name == "meta/s/hud" && Topics.metaHud("s").buffer == 16)
        #expect(Topics.connection.name == "connection" && Topics.app.name == "app" && Topics.notifications.name == "notifications")
    }
}
