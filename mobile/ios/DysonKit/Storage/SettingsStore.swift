import Foundation
import Observation

/// App settings (S12). iOS keeps only what it uses: there is no background connection (F35 / F36 are n/a, user decision
/// 2026-12-09), so no keep-connected, auto-reconnect or interval fields. `notifPromptShown` has no row: S4.d sets it.
nonisolated struct AppSettings: Codable, Equatable, Sendable {
    var version = 1
    var notifyAttention = true
    var notifPromptShown = false
}

nonisolated extension AppSettings {
    /// Missing or malformed fields take their defaults, so a value written by an older or newer app still reads.
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        self.init()
        version = c.val("version", version)
        notifyAttention = c.val("notifyAttention", notifyAttention)
        notifPromptShown = c.val("notifPromptShown", notifPromptShown)
    }
}

/// UserDefaults-backed settings, JSON under one key (injectable suite for tests and fake mode, like `KnownHostsStore`).
/// Corrupt data reads as defaults. Changes apply and persist immediately (S12 has no Save).
@Observable @MainActor
final class SettingsStore {
    nonisolated static let key = "settings.v1"

    private(set) var value: AppSettings
    @ObservationIgnored private let defaults: UserDefaults

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        value = defaults.data(forKey: Self.key).flatMap { try? JSONDecoder().decode(AppSettings.self, from: $0) } ?? AppSettings()
    }

    /// S12.c2: attention notifications (F37).
    var notifyAttention: Bool {
        get { value.notifyAttention }
        set { update { $0.notifyAttention = newValue } }
    }

    /// The in-context permission ask (S4.d) happened; the app never asks unprompted again (S12.c1 is the way back).
    var notifPromptShown: Bool {
        get { value.notifPromptShown }
        set { update { $0.notifPromptShown = newValue } }
    }

    func update(_ change: (inout AppSettings) -> Void) {
        change(&value)
        defaults.set(try? JSONEncoder().encode(value), forKey: Self.key)
    }
}
