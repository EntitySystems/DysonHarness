import Foundation
import Observation

/// Most recently opened first; never opened last, then by lowercased name.
nonisolated func sortWorkDirs(_ items: [WorkDirectoryDto]) -> [WorkDirectoryDto] {
    items.sorted {
        let a = DysonDate.parse($0.lastOpenedUtc) ?? .distantPast, b = DysonDate.parse($1.lastOpenedUtc) ?? .distantPast
        return a != b ? a > b : $0.name.lowercased() < $1.name.lowercased()
    }
}

/// Picking a work directory (S4 row, drawer item): `OpenMetaSession` (C25, find-or-create). One open at a time; `opening` drives
/// the row's progress and `openFailed` the S0.b row (Retry opens the same directory again). `unsupported` = the desktop predates
/// the method (the caller falls back to S5, like Android).
@Observable @MainActor
final class MetaOpener {
    private(set) var opening: String?
    private(set) var openFailed: WorkDirectoryDto?
    private(set) var unsupported: WorkDirectoryDto?
    @ObservationIgnored private let supervisor: ConnectionSupervisor

    init(supervisor: ConnectionSupervisor) { self.supervisor = supervisor }

    /// The Meta root of `dir`, or nil when another open is running or this one failed. An older desktop without the method
    /// lands in `unsupported` instead of `openFailed`.
    func open(_ dir: WorkDirectoryDto) async -> SessionDto? {
        guard opening == nil else { return nil }
        opening = dir.id
        openFailed = nil
        unsupported = nil
        defer { opening = nil }
        guard let repo = supervisor.repository else { openFailed = dir; return nil }
        do {
            return try await repo.openMetaSession(dir.id)
        } catch {
            // A cancelled open (the user left S4 or closed the drawer) is not a failure: no S0.b row.
            if Task.isCancelled || error is CancellationError { return nil }
            if (error as? HubError)?.isMissingMethod == true { unsupported = dir } else { openFailed = dir }
            return nil
        }
    }
}

/// S4 (F5): the host's work directories, most recent first. Loads once connected and again after every reconnect (the view
/// restarts `run()` on `supervisor.epoch`).
@Observable @MainActor
final class WorkDirsModel {
    /// True until the first load finishes (success or failure).
    private(set) var loading = true
    private(set) var refreshing = false
    private(set) var items: [WorkDirectoryDto] = []
    private(set) var error = false
    let opener: MetaOpener

    @ObservationIgnored private let supervisor: ConnectionSupervisor

    init(supervisor: ConnectionSupervisor) {
        self.supervisor = supervisor
        opener = MetaOpener(supervisor: supervisor)
    }

    var opening: String? { opener.opening }
    var openFailed: WorkDirectoryDto? { opener.openFailed }
    var isEmpty: Bool { !loading && !error && items.isEmpty }

    /// Loads (when connected) and returns; call it from `.task(id: supervisor.epoch)`.
    func run() async { await refresh() }

    func refresh() async {
        guard let repo = supervisor.repository else { return }
        refreshing = true
        error = false
        defer { refreshing = false }
        do {
            items = sortWorkDirs(try await repo.listWorkDirectories())
            loading = false
        } catch {
            if Task.isCancelled { return }
            loading = false
            self.error = true
        }
    }

    /// Row tap and the S0.b Retry: the Meta root session to navigate to (nil: ignored, or failed -> `openFailed`).
    func open(_ dir: WorkDirectoryDto) async -> SessionDto? { await opener.open(dir) }
}
