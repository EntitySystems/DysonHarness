import Foundation
import Testing
@testable import DysonKit

/// C46 / F63: while the host says `DesktopActive(true)`, attention notifications post without sound.
@MainActor
struct AttentionNotifierTests {
    private let spec = NotificationSpec(kind: .question, key: "s1", sessionId: "s1", workDirId: nil)

    private func make() -> (AppEventBus, AttentionNotifier) {
        let bus = AppEventBus()
        let settings = SettingsStore(defaults: UserDefaults(suiteName: "test.notifier.\(UUID().uuidString)")!)
        let notifier = AttentionNotifier(bus: bus, settings: settings, post: { _ in })
        notifier.start()
        return (bus, notifier)
    }

    /// Connects to `h1` and waits until the notifier follows its hub topic.
    private func connect(_ bus: AppEventBus) async {
        bus.publish(Topics.connection, .hubConnection(hostId: "h1", state: .connected, epoch: 1))
        #expect(await eventually { bus.hasSubscribers(Topics.hub("h1")) })
    }

    @Test func soundUnlessDesktopActive() async {
        let (bus, n) = make()
        #expect(n.request(spec, hostId: "h1").content.sound != nil)
        await connect(bus)
        bus.publish(Topics.hub("h1"), .desktopActive(true))
        #expect(await eventually { n.desktopActive })
        #expect(n.request(spec, hostId: "h1").content.sound == nil)
        bus.publish(Topics.hub("h1"), .desktopActive(false))
        #expect(await eventually { !n.desktopActive })
        #expect(n.request(spec, hostId: "h1").content.sound != nil)
    }

    @Test func resetOnDisconnectAndConnectionLoss() async {
        let (bus, n) = make()
        await connect(bus)
        bus.publish(Topics.hub("h1"), .desktopActive(true))
        #expect(await eventually { n.desktopActive })
        bus.publish(Topics.connection, .userDisconnect(hostId: "h1", reason: .hosts))
        #expect(await eventually { !n.desktopActive })

        await connect(bus)
        bus.publish(Topics.hub("h1"), .desktopActive(true))
        #expect(await eventually { n.desktopActive })
        bus.publish(Topics.connection, .hubConnection(hostId: "h1", state: .reconnecting(attempt: 1, nextInS: 1), epoch: 1))
        #expect(await eventually { !n.desktopActive })
    }
}
