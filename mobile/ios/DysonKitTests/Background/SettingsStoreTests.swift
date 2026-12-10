import Foundation
import Testing
@testable import DysonKit

@MainActor
struct SettingsStoreTests {
    private func make() throws -> (UserDefaults, String) {
        let suite = "test.settings.\(UUID().uuidString)"
        return (try #require(UserDefaults(suiteName: suite)), suite)
    }

    @Test func defaults() throws {
        let (d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        let s = SettingsStore(defaults: d)
        #expect(s.value == AppSettings())
        #expect(s.notifyAttention && !s.notifPromptShown)
    }

    @Test func roundTripSurvivesANewStoreOnTheSameSuite() throws {
        let (d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        let first = SettingsStore(defaults: d)
        first.notifyAttention = false
        first.notifPromptShown = true
        let again = SettingsStore(defaults: d)
        #expect(again.value == AppSettings(notifyAttention: false, notifPromptShown: true))
    }

    @Test func corruptDataReadsAsDefaults() throws {
        let (d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        d.set(Data("{ not json".utf8), forKey: SettingsStore.key)
        #expect(SettingsStore(defaults: d).value == AppSettings())
        d.set(Data("garbage".utf8), forKey: SettingsStore.key)
        #expect(SettingsStore(defaults: d).value == AppSettings())
    }

    @Test func missingOrUnknownFieldsKeepDefaults() throws {
        let (d, suite) = try make()
        defer { d.removePersistentDomain(forName: suite) }
        d.set(Data(#"{"notifPromptShown":true,"keepConnected":false}"#.utf8), forKey: SettingsStore.key)
        #expect(SettingsStore(defaults: d).value == AppSettings(notifPromptShown: true))
    }
}
