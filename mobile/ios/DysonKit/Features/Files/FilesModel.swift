import Foundation
import Observation
import UIKit

/// Why a files load failed: an old desktop without the method, not connected, or the server's text (`file_not_found`...).
nonisolated enum FilesError: Equatable, Sendable {
    case unavailable, offline
    case server(String)

    /// S0.b text: `feature_unavailable`, `banner_offline`, else the server's error text (`media_error` when it has none).
    var text: String {
        switch self {
        case .unavailable: L("feature_unavailable")
        case .offline: L("banner_offline")
        case .server(let d): d.isBlank ? L("media_error") : d
        }
    }

    static func from(_ error: Error) -> FilesError {
        guard let e = error as? HubError else { return .server("") }
        if e.isMissingMethod { return .unavailable }
        switch e {
        case .closed: return .offline
        case .server(let m): return .server(detail(m))
        default: return .server("")
        }
    }

    /// "Failed to invoke 'GetWorkFile' ... HubException: file_not_found" becomes "file_not_found".
    static func detail(_ m: String) -> String {
        let tail = m.range(of: "HubException:", options: .backwards).map { String(m[$0.upperBound...]) } ?? m
        var t = tail.trimmingCharacters(in: .whitespacesAndNewlines)
        while t.hasSuffix(".") { t.removeLast() }
        return t
    }
}

nonisolated enum FilesLoad<T: Equatable & Sendable>: Equatable, Sendable {
    case loading
    case failed(FilesError)
    case ready(T)

    var value: T? { if case .ready(let v) = self { v } else { nil } }
    var isLoading: Bool { if case .loading = self { true } else { false } }
}

/// S13: the open file viewer; `path` is work-relative.
nonisolated struct FileViewerState: Equatable, Sendable {
    var path: String
    var file: FilesLoad<WorkFileDto> = .loading
}

/// S13.dir: the directory shown or loading ("" = work root).
nonisolated struct DirectoryState: Equatable, Sendable {
    var path: String
    var listing: FilesLoad<WorkDirectoryListingDto> = .loading
}

/// S13.scratch.
nonisolated struct ScratchState: Equatable, Sendable {
    var id: Int
    var scratch: FilesLoad<ScratchFileDto> = .loading
}

/// The `open_plan:` sheet.
nonisolated struct PlanState: Equatable, Sendable {
    var id: Int
    var plan: FilesLoad<PlanDetailDto> = .loading
}

nonisolated extension WorkFileDto {
    /// Copy is offered for text kinds with inline text.
    var isTextKind: Bool { text != nil && (kind == "text" || kind == "markdown") }
}

/// S13 file viewer, S13.dir, S13.scratch and the plan sheet for one work directory (Meta root S6.d10 actions). Plain hub
/// invocations, no bus topic. A file opened from a directory row opens over the directory sheet, which stays underneath.
@Observable @MainActor
final class FilesModel {
    let workDirectoryId: String
    private(set) var file: FileViewerState?
    private(set) var directory: DirectoryState?
    private(set) var scratch: ScratchState?
    private(set) var plan: PlanState?

    /// The pinned media client of the connected host (slice A); nil while offline.
    @ObservationIgnored let mediaClient: @MainActor () -> MediaClient?
    @ObservationIgnored private let hostId: @MainActor () -> String?
    @ObservationIgnored private let repository: @MainActor () -> RemoteRepository?
    @ObservationIgnored private var tasks: [String: Task<Void, Never>] = [:]
    @ObservationIgnored private var images: (host: String, cache: WorkImageCache)?

    init(
        workDirectoryId: String, hostId: @escaping @MainActor () -> String?, repository: @escaping @MainActor () -> RemoteRepository?,
        mediaClient: @escaping @MainActor () -> MediaClient?
    ) {
        self.workDirectoryId = workDirectoryId
        self.hostId = hostId
        self.repository = repository
        self.mediaClient = mediaClient
    }

    /// Opens a file, folder, scratch file or plan; `openUrl` is the caller's (`openURL`).
    func open(_ route: FuncRoute) {
        switch route {
        case .openFile(let p): openFile(p)
        case .openFolder(let p): openDirectory(p)
        case .openScratch(let id): openScratch(id)
        case .openPlan(let id): openPlan(id)
        case .openUrl: break
        }
    }

    /// True while that route's sheet is loading (its S6.d10 button is disabled meanwhile).
    func isLoading(_ route: FuncRoute) -> Bool {
        switch route {
        case .openFile(let p): file?.path == p && file?.file.isLoading == true
        case .openFolder(let p): directory?.path == p && directory?.listing.isLoading == true
        case .openScratch(let id): scratch?.id == id && scratch?.scratch.isLoading == true
        case .openPlan(let id): plan?.id == id && plan?.plan.isLoading == true
        case .openUrl: false
        }
    }

    // MARK: File (C30)

    func openFile(_ path: String) {
        file = FileViewerState(path: path)
        let wd = workDirectoryId
        run("file", { try await $0.getWorkFile(wd, relativePath: path) }) { [weak self] r in
            guard let self, self.file?.path == path else { return }
            self.file?.file = r
        }
    }

    func retryFile() { if let p = file?.path { openFile(p) } }

    func closeFile() {
        tasks["file"]?.cancel()
        file = nil
    }

    /// One more `GetWorkFile` for a fresh media token (the media endpoint answered 404: expired or the desktop restarted).
    /// The open viewer gets the new metadata; nil when the call failed.
    func refreshToken(_ path: String) async -> WorkFileDto? {
        guard let repo = repository(), let fresh = try? await repo.getWorkFile(workDirectoryId, relativePath: path) else { return nil }
        if file?.path == path { file?.file = .ready(fresh) }
        return fresh
    }

    /// The picture of an `image` file: phone cache first, then the PC; one token refresh and retry on `.expired`. nil = failed.
    func loadImage(_ f: WorkFileDto) async -> UIImage? {
        guard let token = f.mediaToken, let etag = f.etag, let cache = imageCache() else { return nil }
        let wd = workDirectoryId
        var r = await cache.load(workDirectoryId: wd, relativePath: f.relativePath, etag: etag, mediaToken: token)
        if case .expired = r {
            guard let fresh = await refreshToken(f.relativePath), let t = fresh.mediaToken else { return nil }
            r = await cache.load(workDirectoryId: wd, relativePath: f.relativePath, etag: fresh.etag ?? etag, mediaToken: t)
        }
        if case .loaded(let img) = r { return img }
        return nil
    }

    private func imageCache() -> WorkImageCache? {
        guard let host = hostId() else { return nil }
        if let images, images.host == host { return images.cache }
        let c = WorkImageCache(hostId: host, client: { [weak self] in self?.mediaClient() })
        images = (host, c)
        return c
    }

    // MARK: Directory (C31)

    func openDirectory(_ path: String) {
        directory = DirectoryState(path: path)
        let wd = workDirectoryId
        run("dir", { try await $0.listWorkDirectoryEntries(wd, relativePath: path) }) { [weak self] r in
            guard let self, self.directory?.path == path else { return }
            self.directory?.listing = r
        }
    }

    /// A folder row, the parent row or a breadcrumb segment inside the open sheet.
    func navigate(_ dir: String) { openDirectory(dir) }

    func retryDirectory() { if let p = directory?.path { openDirectory(p) } }

    func closeDirectory() {
        tasks["dir"]?.cancel()
        directory = nil
    }

    // MARK: Scratch (C29)

    func openScratch(_ id: Int) {
        scratch = ScratchState(id: id)
        let wd = workDirectoryId
        run("scratch", { try await $0.getScratchFile(wd, scratchId: id) }) { [weak self] r in
            guard let self, self.scratch?.id == id else { return }
            self.scratch?.scratch = r
        }
    }

    func retryScratch() { if let id = scratch?.id { openScratch(id) } }

    func closeScratch() {
        tasks["scratch"]?.cancel()
        scratch = nil
    }

    // MARK: Plan

    func openPlan(_ id: Int) {
        plan = PlanState(id: id)
        let wd = workDirectoryId
        run("plan", { try await $0.getPlan(wd, planId: id) }) { [weak self] r in
            guard let self, self.plan?.id == id else { return }
            self.plan?.plan = r
        }
    }

    func retryPlan() { if let id = plan?.id { openPlan(id) } }

    func closePlan() {
        tasks["plan"]?.cancel()
        plan = nil
    }

    // MARK: Helpers

    /// One load per slot: a newer open cancels the older one; a late result for a closed or replaced sheet is dropped by `apply`.
    private func run<T: Equatable & Sendable>(
        _ slot: String, _ op: @escaping @MainActor (RemoteRepository) async throws -> T, _ apply: @escaping @MainActor (FilesLoad<T>) -> Void
    ) {
        tasks[slot]?.cancel()
        let repo = repository()
        tasks[slot] = Task {
            guard let repo else { return apply(.failed(.offline)) }
            do {
                let v = try await op(repo)
                if !Task.isCancelled { apply(.ready(v)) }
            } catch {
                if !Task.isCancelled { apply(.failed(FilesError.from(error))) }
            }
        }
    }

    nonisolated static func leaf(_ path: String) -> String {
        path.split(whereSeparator: { $0 == "/" || $0 == "\\" }).last.map(String.init) ?? path
    }

    nonisolated static func size(_ bytes: Int) -> String {
        ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file)
    }
}
