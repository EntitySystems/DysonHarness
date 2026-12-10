import Foundation
import Observation

/// Latest activity first; sessions without activity last.
nonisolated func sortSessions(_ items: [SessionDto]) -> [SessionDto] {
    items.sorted { (DysonDate.parse($0.lastActivityUtc) ?? .distantPast) > (DysonDate.parse($1.lastActivityUtc) ?? .distantPast) }
}

/// S5 (F5): the sessions of one work directory, the Meta section first. Refreshes on open, on pull and on reconnect; live
/// `SessionStatus` pushes update the busy and queued indicators in place.
@Observable @MainActor
final class SessionsModel {
    let workDir: WorkDirectoryDto
    private(set) var loading = true
    private(set) var refreshing = false
    /// S5.c
    private(set) var meta: [SessionDto] = []
    /// S5.d
    private(set) var other: [SessionDto] = []
    private(set) var error = false

    @ObservationIgnored private let supervisor: ConnectionSupervisor
    @ObservationIgnored private let bus: AppEventBus

    init(supervisor: ConnectionSupervisor, bus: AppEventBus, workDir: WorkDirectoryDto) {
        self.supervisor = supervisor
        self.bus = bus
        self.workDir = workDir
    }

    var isEmpty: Bool { meta.isEmpty && other.isEmpty }

    /// Drive from `.task(id: supervisor.epoch)`: loads, then follows the host topic's status pushes until cancelled.
    func run() async {
        guard let hostId = supervisor.hostId else { return }
        let events = bus.subscribe(Topics.hub(hostId))
        await refresh()
        for await e in events {
            if Task.isCancelled { return }
            if case .sessionStatus(let id, let s) = e { apply(id, s) }
        }
    }

    func refresh() async {
        guard let repo = supervisor.repository else { return }
        refreshing = true
        error = false
        defer { refreshing = false }
        do {
            let sorted = sortSessions(try await repo.listSessions(workDir.id))
            meta = sorted.filter(\.isMetaAgent)
            other = sorted.filter { !$0.isMetaAgent }
            loading = false
        } catch {
            if Task.isCancelled { return }
            loading = false
            self.error = true
        }
    }

    private func apply(_ id: String, _ s: SessionStatusDto) {
        func patch(_ list: inout [SessionDto]) {
            guard let i = list.firstIndex(where: { $0.id == id }) else { return }
            list[i].status = s.status
            list[i].isBusy = s.isBusy
            list[i].queuedCount = s.queuedCount
        }
        patch(&meta)
        patch(&other)
    }
}
