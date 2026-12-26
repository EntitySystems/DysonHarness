import Foundation
import Observation

/// S14 Share to Dyson (F47, C33): host and work directory pickers, the message, the attachments and the send pipeline
/// (`OpenMetaSession`, one upload per file, then `SendPromptWithUploads`, or `SendPrompt` for text only). One hub connection
/// through a `ConnectionSupervisor`, as in the app. The copies in `workDir` are deleted on Close and after a send.
@Observable @MainActor
final class ShareModel {
    enum Phase: Equatable {
        /// The shared items are still being copied.
        case loading
        case notPaired
        case picking
        /// `index` of the file going up (0-based) out of `count`; `count` 0 = text only.
        case uploading(index: Int, count: Int)
        case error(String)
        case sent(hostId: String, workDirId: String, sessionId: String)
    }

    static let lastHostKey = "share.lastHostId"

    private(set) var phase: Phase = .loading
    /// Paired hosts that have a token.
    let hosts: [KnownHost]
    private(set) var hostId: String?
    private(set) var dirs: [WorkDirectoryDto] = []
    private(set) var dirsLoading = true
    private(set) var dirsFailed = false
    var dirId: String?
    /// Capped at `ComposerModel.maxMessageChars` UTF-16 units.
    private(set) var text = ""
    private(set) var items: [ShareItem] = []

    let supervisor: ConnectionSupervisor
    let workDir: URL
    @ObservationIgnored private let defaults: UserDefaults
    @ObservationIgnored private let makeUploader: (KnownHost) -> ShareUpload
    @ObservationIgnored private var pendingInput: [NSExtensionItem]
    @ObservationIgnored private var sendTask: Task<Void, Never>?
    /// One id for the share, kept across retries so the desktop can tell a retry from a second prompt.
    @ObservationIgnored private let messageId: String

    init(
        hosts: [KnownHost], supervisor: ConnectionSupervisor, defaults: UserDefaults, workDir: URL,
        extensionItems: [NSExtensionItem] = [], newId: () -> String = { UUID().uuidString },
        makeUploader: @escaping (KnownHost) -> ShareUpload
    ) {
        self.hosts = hosts
        self.supervisor = supervisor
        self.defaults = defaults
        self.workDir = workDir
        self.pendingInput = extensionItems
        self.messageId = newId()
        self.makeUploader = makeUploader
        guard !hosts.isEmpty else { phase = .notPaired; return }
        let last = defaults.string(forKey: Self.lastHostKey)
        let first = hosts.first { $0.id == last } ?? hosts[0]
        hostId = first.id
        supervisor.connect(to: first.endpoint)
    }

    /// The extension's model: known hosts from the App Group, tokens from the shared Keychain group.
    static func live(extensionItems: [NSExtensionItem], workDir: URL) -> ShareModel {
        let tokens = TokenStore(), hostStore = KnownHostsStore()
        let paired = hostStore.all().filter { $0.isPaired && tokens.load(hostId: $0.id) != nil }
        let supervisor = ConnectionSupervisor(bus: AppEventBus(), credentials: LiveCredentials(tokens: tokens, hosts: hostStore))
        return ShareModel(
            hosts: paired, supervisor: supervisor, defaults: KnownHostsStore.appGroupDefaults(), workDir: workDir,
            extensionItems: extensionItems, makeUploader: { ShareUploader.live(host: $0, tokens: tokens) })
    }

    // MARK: Input

    /// Copies the shared items once (the view's `.task`).
    func readInput() async {
        guard phase == .loading else { return }
        let input = pendingInput
        pendingInput = []
        load(await ShareItemReader.read(input, into: workDir))
    }

    /// The read input; also the test seam.
    func load(_ input: ShareInput) {
        setText(input.text)
        items = input.items
        if phase == .loading { phase = .picking }
    }

    // MARK: Derived state (LAYOUT S14)

    var host: KnownHost? { hosts.first { $0.id == hostId } }
    var isUploading: Bool { if case .uploading = phase { true } else { false } }
    var showHostPicker: Bool { hosts.count > 1 }
    var charCountText: String { L("conv_char_count", String(text.utf16.count), String(ComposerModel.maxMessageChars)) }
    var hasBlockingItem: Bool { items.contains { $0.issue != nil } }
    /// Changes on every (re)connect; the view reloads the work directories on it. -1 while there is no repository.
    var reloadKey: Int { supervisor.repository == nil ? -1 : supervisor.epoch }

    var canSend: Bool {
        switch phase {
        case .picking, .error: break
        default: return false
        }
        return supervisor.repository != nil && host != nil && dirId != nil
            && (!text.isBlank || !items.isEmpty) && !hasBlockingItem
    }

    /// S14.h: the last failure, else a blocking connection state (shown instead of a banner).
    var errorMessage: String? {
        if case .error(let m) = phase { return m }
        return Self.blockedMessage(supervisor.state)
    }

    // MARK: Actions

    func setText(_ value: String) {
        guard !isUploading else { return }
        text = value.prefixUTF16(ComposerModel.maxMessageChars)
    }

    func selectHost(_ id: String) {
        guard !isUploading, id != hostId, let h = hosts.first(where: { $0.id == id }) else { return }
        hostId = id
        dirs = []
        dirId = nil
        dirsLoading = true
        dirsFailed = false
        if case .error = phase { phase = .picking }
        // Upload ids are bound to the host that staged them: after a switch every file goes up again.
        for i in items.indices { items[i].uploadId = nil }
        supervisor.connect(to: h.endpoint)
    }

    func selectDir(_ id: String) { if !isUploading { dirId = id } }

    func remove(_ id: String) {
        guard !isUploading, let i = items.firstIndex(where: { $0.id == id }) else { return }
        if let f = items[i].file { try? FileManager.default.removeItem(at: f) }
        items.remove(at: i)
    }

    /// Call from `.task(id: reloadKey)`: most recently opened first, the first preselected (a still-listed choice is kept).
    func loadDirs() async {
        guard let repo = supervisor.repository else { return }
        dirsFailed = false
        do {
            let list = sortWorkDirs(try await repo.listWorkDirectories())
            dirs = list
            if !list.contains(where: { $0.id == dirId }) { dirId = list.first?.id }
        } catch {
            if Task.isCancelled { return }
            dirsFailed = true
        }
        dirsLoading = false
    }

    func retryConnection() { supervisor.retryNow() }

    /// S14.h Retry: the failed send again, or (for a blocking connection state) another connection attempt.
    @discardableResult
    func retry() -> Task<Void, Never>? {
        if case .error = phase { return send() }
        retryConnection()
        return nil
    }

    /// Send, and Retry after an error: files that already uploaded are not sent again; the text and files are kept on failure.
    @discardableResult
    func send() -> Task<Void, Never>? {
        guard canSend, let host, let dirId, let repo = supervisor.repository else { return nil }
        phase = .uploading(index: 0, count: items.count)
        let task = Task { await deliver(host: host, dirId: dirId, repo: repo) }
        sendTask = task
        return task
    }

    private func deliver(host: KnownHost, dirId: String, repo: RemoteRepository) async {
        let session: SessionDto
        do {
            session = try await repo.openMetaSession(dirId) // C25 find-or-create: a retry is harmless
        } catch {
            return fail(Self.hubMessage(error))
        }
        if Task.isCancelled { return }
        let failure = await ShareUploader.uploadAll(
            items, upload: makeUploader(host),
            progress: { i, n in phase = .uploading(index: i, count: n) },
            uploaded: { id, uploadId in
                if let k = items.firstIndex(where: { $0.id == id }) { items[k].uploadId = uploadId }
            })
        if let failure { return fail(Self.uploadMessage(failure)) }
        if Task.isCancelled { return }
        let ids = items.compactMap(\.uploadId)
        let body = text.trimmingCharacters(in: .whitespacesAndNewlines)
        do {
            _ = ids.isEmpty
                ? try await repo.sendPrompt(session.id, text: body, clientMessageId: messageId)
                : try await repo.sendPromptWithUploads(session.id, text: body.isEmpty ? nil : body, clientMessageId: messageId, uploadIds: ids)
        } catch {
            // Staged uploads expire or were evicted: they go up again on Retry.
            if (error as? HubError)?.isUploadNotFound == true { for i in items.indices { items[i].uploadId = nil } }
            return fail(Self.hubMessage(error))
        }
        defaults.set(host.id, forKey: Self.lastHostKey)
        phase = .sent(hostId: host.id, workDirId: dirId, sessionId: session.id)
        deleteCopies()
        supervisor.disconnect(reason: .hosts)
    }

    private func fail(_ message: String) {
        if Task.isCancelled { return }
        phase = .error(message)
    }

    /// Close: stops a send in flight, ends the connection and deletes the local copies.
    func cancel() {
        sendTask?.cancel()
        sendTask = nil
        supervisor.disconnect(reason: .hosts)
        deleteCopies()
    }

    private func deleteCopies() { try? FileManager.default.removeItem(at: workDir) }

    // MARK: Error copy (LAYOUT S14.h)

    nonisolated static func uploadMessage(_ r: ApiResult<UploadDto>) -> String {
        switch r {
        case .unreachable: L("share_error_offline")
        case .unauthorized: L("share_error_unpaired")
        case .notFound: L("share_error_update_desktop") // an old desktop has no uploads route
        case .httpError(400, _): L("share_error_bad_file")
        case .httpError(413, _): L("share_error_too_large")
        case .rateLimited: L("share_error_too_many")
        case .pinMismatch: L("share_error_identity")
        case .httpError(_, let p): p?.detail ?? L("common_server_error")
        case .ok, .serverError: L("common_server_error")
        }
    }

    nonisolated static func hubMessage(_ error: Error) -> String {
        guard let e = error as? HubError else { return L("common_server_error") }
        if e.isMissingMethod { return L("share_error_update_desktop") }
        switch e {
        case .closed: return L("share_error_offline")
        case .tooLarge: return L("share_error_too_large")
        case .server(let m) where !e.isUploadNotFound:
            let text = m.components(separatedBy: "HubException: ").last?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            return text.isEmpty ? L("common_server_error") : text
        default: return L("common_server_error")
        }
    }

    nonisolated static func blockedMessage(_ state: ConnState) -> String? {
        switch state {
        case .unauthorized: L("share_error_unpaired")
        case .identityChanged: L("share_error_identity")
        case .incompatible(let api):
            ApiCompatibility.check(serverApi: api) == .updateApp ? L("share_error_update_app") : L("share_error_update_desktop")
        default: nil
        }
    }
}
