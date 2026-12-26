import Foundation
import Observation

/// Navigation stack helpers, generic so they are tested without SwiftUI.
nonisolated enum NavStack {
    /// Opening a Meta root (S4 row, drawer item) resets the whole stack to that conversation: back leaves the app's host stack.
    static func metaRootStack(hostId: String, workDir: WorkDirectoryDto, sessionId: String, title: String? = nil) -> [Route] {
        [.conversation(hostId: hostId, workDir: workDir, sessionId: sessionId, isMetaRoot: true, title: title)]
    }

    /// Opening `route`: when it is already on the stack, pop back to it instead of stacking a duplicate.
    static func stackAfterOpen<T: Equatable>(_ stack: [T], _ route: T) -> [T] {
        if let i = stack.firstIndex(of: route) { return Array(stack.prefix(i + 1)) }
        return stack + [route]
    }

    /// "All sessions" (S5) from the drawer: an S5 already on the stack is popped to, not duplicated.
    static func pushSessions(_ stack: [Route], hostId: String, workDir: WorkDirectoryDto) -> [Route] {
        stackAfterOpen(stack, .sessions(hostId: hostId, workDir: workDir))
    }
}

/// S11 drawer: the work directories in S4 order, the current one marked, and a switch that opens the other directory's Meta root.
@Observable @MainActor
final class WorkDirDrawerModel {
    private(set) var dirs: [WorkDirectoryDto] = []
    /// The last `ListWorkDirectories` failed: the drawer shows an S0.b row with Retry.
    private(set) var loadFailed = false
    let currentId: String
    let opener: MetaOpener

    @ObservationIgnored private let supervisor: ConnectionSupervisor

    init(supervisor: ConnectionSupervisor, currentWorkDirId: String) {
        self.supervisor = supervisor
        currentId = currentWorkDirId
        opener = MetaOpener(supervisor: supervisor)
    }

    var opening: String? { opener.opening }
    var failure: WorkDirectoryDto? { opener.openFailed }

    /// Changes on every (re)connect; the drawer reloads on it (`.task(id:)`). -1 while there is no repository.
    var reloadKey: Int { supervisor.repository == nil ? -1 : supervisor.epoch }

    func load() async {
        guard let repo = supervisor.repository else { return }
        do {
            dirs = sortWorkDirs(try await repo.listWorkDirectories())
            loadFailed = false
        } catch {
            if Task.isCancelled { return }
            loadFailed = true
        }
    }

    func isCurrent(_ dir: WorkDirectoryDto) -> Bool { dir.id == currentId }

    /// A tap on another directory: its Meta root session (nil for the current one, while opening, or on failure).
    func open(_ dir: WorkDirectoryDto) async -> SessionDto? {
        guard !isCurrent(dir) else { return nil }
        return await opener.open(dir)
    }
}
