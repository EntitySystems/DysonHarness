import Foundation
import Observation
import SwiftUI

/// S6 / S7 state of one conversation: Subscribe, load the newest page, follow `TurnUpserted` by id-replace; after every reconnect
/// Subscribe first, then `GetConversation(sinceTurnId:)` so nothing is lost (docs/remote/README.md catch-up).
/// The view drives it: `.task(id: supervisor.epoch) { await model.run() }` and `model.stop()` when it goes away.
@Observable @MainActor
final class ConversationModel {
    static let pageSize = 50
    /// ponytail: at most 20 agent chips are kept, the oldest drop; upgrade path: a "Show earlier" row if users ask.
    static let maxAgentChips = 20

    let sessionId: String
    let isMetaRoot: Bool
    let workDirName: String?
    /// The session title when the route knew it (a classic session); nil falls back to the agent mode.
    let sessionTitle: String?
    /// An agent log (a child session opened from the Meta panel): the composer is not offered.
    let readOnly: Bool

    /// The turns and optimistic sends. Mutated through the model's methods; settable only so tests can seed it.
    var store = ConversationStore()
    /// True until the first load finishes (success or failure).
    private(set) var loading = true
    /// The first load or the (re)subscribe failed: the view shows the retry state when there is nothing to show.
    private(set) var error = false
    private(set) var loadingOlder = false
    /// The last `loadOlder` failed (the error text); cleared when the next attempt starts. The loader row can show a retry.
    private(set) var olderError: String?
    /// A catch-up or reload failed (other than `unknown_turn`) while turns are held: what is shown may be stale. `retry()` /
    /// the next `resync()` clears it.
    private(set) var needsResync = false
    /// From `SessionStatus`; nil = unknown, derive from the last turn.
    private(set) var busy: Bool?
    private(set) var queuedCount = 0
    /// Question ids whose `AnswerQuestion` is in flight / whose last answer failed.
    private(set) var submitting: Set<String> = []
    private(set) var questionErrors: Set<String> = []
    /// A2UI: turn ids whose `SubmitA2uiAction` is in flight, and the last action error per turn id (S6.k2 text).
    private(set) var a2uiBusy: Set<String> = []
    private(set) var a2uiErrors: [String: String] = [:]
    /// Bound question ids a surface action answered (accepted or "already answered"): the surface turns read-only even when no turn
    /// in the feed carries that question (an embedded question's turn omits it).
    private(set) var a2uiAnswered: Set<String> = []
    /// Turn ids whose surface just arrived by push (a new surface id): its nodes fade in once (L6). Cleared after the longest
    /// entrance schedule (40 slots x 350 ms), so scrolling back later shows it static.
    private(set) var a2uiLive: Set<String> = []

    /// S6.d7: drones the Meta root started while this screen was alive (live-only, newest last).
    private(set) var chips: [AgentChip] = []
    /// S6.d9h: older completed turns whose tool log the user expanded.
    private(set) var expandedTurnLogs: Set<String> = []

    let composer: ComposerModel
    let modelPicker: ModelPickerModel
    /// S6.d10 file, folder and scratch sheets (Meta root with a known work directory only).
    let files: FilesModel?
    /// S6.d9 expanded rows and their `GetToolCall` details.
    @ObservationIgnored private(set) lazy var toolLog = ToolLogModel(
        sessionId: sessionId, repository: { [weak supervisor] in supervisor?.repository }, turns: { [weak self] in self?.store.turns ?? [] })

    @ObservationIgnored private let supervisor: ConnectionSupervisor
    @ObservationIgnored private let bus: AppEventBus
    @ObservationIgnored private var cards: [String: QuestionCardModel] = [:]

    init(
        supervisor: ConnectionSupervisor, bus: AppEventBus, sessionId: String, isMetaRoot: Bool, workDirName: String?, title: String?,
        workDirectoryId: String? = nil, readOnly: Bool = false, newId: @escaping () -> String = { UUID().uuidString }
    ) {
        self.readOnly = readOnly
        self.supervisor = supervisor
        self.bus = bus
        self.sessionId = sessionId
        self.isMetaRoot = isMetaRoot
        self.workDirName = workDirName
        self.sessionTitle = title
        let repo: @MainActor () -> RemoteRepository? = { [weak supervisor] in supervisor?.repository }
        composer = ComposerModel(sessionId: sessionId, repository: repo, newId: newId)
        modelPicker = ModelPickerModel(sessionId: sessionId, repository: repo)
        files = isMetaRoot ? workDirectoryId.map {
            FilesModel(workDirectoryId: $0, hostId: { [weak supervisor] in supervisor?.hostId }, repository: repo,
                       mediaClient: { [weak supervisor] in supervisor?.mediaClient })
        } : nil
        composer.host = self
    }

    // MARK: Derived

    var turns: [TurnDto] { store.turns }
    var pending: [PendingSend] { store.pending }
    var hasMore: Bool { store.hasMore }
    /// Before the first `SessionStatus`, a trailing unfinished turn is the only busy signal.
    var isBusy: Bool { busy ?? (store.turns.last.map { $0.completedUtc == nil } ?? false) }
    var feed: [FeedEntry] {
        Feed.entries(
            turns: store.turns, pending: store.pending, isMetaRoot: isMetaRoot, chips: chips, showToolLog: !isMetaRoot,
            expandedTurnLogs: expandedTurnLogs)
    }
    var title: String { conversationTitle(isMetaRoot: isMetaRoot, title: sessionTitle, agentMode: "", workDirName: workDirName) }
    var isEmpty: Bool { store.turns.isEmpty && store.pending.isEmpty }
    /// The empty state needs a finished load; the error state only when nothing is held.
    var showsError: Bool { error && store.turns.isEmpty }

    // MARK: Lifecycle

    /// Runs until cancelled (the view's task, restarted on every epoch change = reconnect). The subscription to the session
    /// topic is made before `GetConversation` so no push between the page and the stream is lost.
    func run() async {
        let events = bus.subscribe(Topics.session(sessionId))
        // Registered before the first await so a drone started during the load still gets its chip.
        var startsTask: Task<Void, Never>?
        if isMetaRoot {
            let starts = bus.subscribe(Topics.metaAgents(sessionId))
            startsTask = Task { [weak self] in
                for await e in starts {
                    if Task.isCancelled { return }
                    self?.handle(e)
                }
            }
        }
        defer { startsTask?.cancel() }
        await resync()
        for await e in events {
            if Task.isCancelled { return }
            handle(e)
        }
    }

    private func handle(_ e: MetaAgentsEvent) {
        guard case .started(let sid, let node) = e, sid == sessionId, !chips.contains(where: { $0.id == node.id }) else { return }
        chips.append(AgentChip(id: node.id, subagentId: node.subagentId, title: node.title, afterTurnId: store.turns.last?.id))
        if chips.count > Self.maxAgentChips { chips.removeFirst(chips.count - Self.maxAgentChips) }
    }

    /// S6.d9h header tap: show or hide the calls of an older completed turn.
    func toggleTurnLog(_ turnId: String) {
        if !expandedTurnLogs.insert(turnId).inserted { expandedTurnLogs.remove(turnId) }
    }

    /// Retry from the error state.
    func retry() async { await resync() }

    /// The screen is gone: the server stops pushing this session to us (the last owner's Unsubscribe only).
    func stop() {
        guard let repo = supervisor.repository else { return }
        let id = sessionId
        Task { try? await repo.unsubscribe(id, owner: self) }
    }

    private func handle(_ e: HubEvent) {
        switch e {
        case .turnUpserted(let sid, let turn) where sid == sessionId:
            markLiveSurface(turn)
            apply([turn])
        case .sessionStatus(let sid, let s) where sid == sessionId:
            busy = s.isBusy
            queuedCount = s.queuedCount
            if !s.isBusy { composer.sessionBecameIdle() }
        default:
            break
        }
    }

    /// A pushed turn whose surface id is new (not a streamed update of the one on screen) gets the entrance fade.
    private func markLiveSurface(_ turn: TurnDto) {
        guard let sid = turn.a2ui?["surfaceId"], store.turns.last(where: { $0.id == turn.id })?.a2ui?["surfaceId"] != sid else { return }
        let id = turn.id
        a2uiLive.insert(id)
        Task { [weak self] in
            try? await Task.sleep(for: .seconds(15))
            self?.a2uiLive.remove(id)
        }
    }

    private func apply(_ turns: [TurnDto]) {
        // A new surface or revision resets the form, so the old action error strip goes too.
        for t in turns where a2uiErrors[t.id] != nil {
            let old = store.turns.last { $0.id == t.id }?.a2ui
            if old?["surfaceId"] != t.a2ui?["surfaceId"] || old?["revision"] != t.a2ui?["revision"] { a2uiErrors[t.id] = nil }
        }
        store.apply(turns)
        for t in turns { if let q = t.question { cards[q.id]?.update(q) } }
        toolLog.turnsChanged(turns)
    }

    func resync() async {
        // A status from before the drop is stale: fall back to the derived busy flag until the next SessionStatus.
        busy = nil
        queuedCount = 0
        needsResync = false
        olderError = nil
        guard let repo = supervisor.repository else {
            loading = false
            error = true
            return
        }
        do { try await repo.subscribe(sessionId, owner: self) } catch {
            if Task.isCancelled { return }
            loading = false
            // Turns on screen stay readable with the stale banner; the full error state only when there is nothing to show.
            if store.turns.isEmpty { self.error = true } else { needsResync = true }
            return
        }
        error = false
        if !readOnly { Task { await modelPicker.load() } } // an agent log has no composer, so no picker
        guard var since = store.catchUpCursor else { return await loadNewest(repo, replace: false) }
        while !Task.isCancelled {
            do {
                let r = try await repo.getConversation(sessionId, sinceTurnId: since)
                apply(r.turns)
                loading = false
                needsResync = false
                guard r.hasMore, let last = r.turns.last else { return }
                since = last.id
            } catch let e as HubError where e.isUnknownTurn {
                return await loadNewest(repo, replace: true)
            } catch {
                if Task.isCancelled { return }
                loading = false
                needsResync = true
                return
            }
        }
    }

    private func loadNewest(_ repo: RemoteRepository, replace: Bool) async {
        do {
            let r = try await repo.getConversation(sessionId, limit: Self.pageSize)
            if replace { store.replace(with: r.turns, hasMore: r.hasMore) } else { store.apply(r.turns); store.hasMore = r.hasMore }
            for t in r.turns { if let q = t.question { cards[q.id]?.update(q) } }
            toolLog.turnsChanged(r.turns)
            loading = false
            error = false
            needsResync = false
        } catch {
            if Task.isCancelled { return }
            loading = false
            if store.turns.isEmpty { self.error = true } else { needsResync = true }
        }
    }

    /// The older-history loader row.
    func loadOlder() async {
        guard let oldest = store.turns.first, store.hasMore, !loadingOlder, let repo = supervisor.repository else { return }
        loadingOlder = true
        olderError = nil
        defer { loadingOlder = false }
        do {
            let r = try await repo.getConversation(sessionId, beforeTurnId: oldest.id, limit: Self.pageSize)
            store.prepend(older: r.turns, hasMore: r.hasMore)
        } catch {
            olderError = String(describing: error)
        }
    }

    // MARK: Questions (S7)

    /// The card state of `q` (created on first use, kept while the conversation lives).
    func card(for q: QuestionDto) -> QuestionCardModel {
        if let c = cards[q.id] { return c }
        let c = QuestionCardModel(question: q)
        cards[q.id] = c
        return c
    }

    /// Submit: shown as answered at once; "already answered" refetches that turn; any other failure unlocks with an error.
    func submit(questionId: String, selected: [String], customText: String?) async {
        guard !submitting.contains(questionId) else { return }
        let custom = customText.flatMap { $0.isBlank ? nil : $0 }
        submitting.insert(questionId)
        questionErrors.remove(questionId)
        cards[questionId]?.lock()
        func failed() {
            submitting.remove(questionId)
            questionErrors.insert(questionId)
            cards[questionId]?.fail()
        }
        guard let repo = supervisor.repository else { return failed() }
        do {
            try await repo.answerQuestion(sessionId, questionId: questionId, selected: selected, customText: custom)
            let answer = QuestionAnswerDto(selected: selected, customText: custom, answeredUtc: ISO8601DateFormatter().string(from: Date()))
            store.setAnswer(answer, questionId: questionId)
            if let q = store.turnHolding(questionId: questionId)?.question { cards[questionId]?.update(q) }
            submitting.remove(questionId)
        } catch let e as HubError where e.isAlreadyAnswered {
            // Answered elsewhere first (desktop or another phone): show the stored answer instead of an error.
            guard let turnId = store.turnHolding(questionId: questionId)?.id,
                  let r = try? await repo.getConversation(sessionId, sinceTurnId: turnId) else { return failed() }
            apply(r.turns)
            // The refetch must carry the stored answer; without it the card goes back to editable with the error line.
            guard store.turnHolding(questionId: questionId)?.question?.answer != nil else { return failed() }
            submitting.remove(questionId)
            questionErrors.remove(questionId)
        } catch {
            failed()
        }
    }

    // MARK: A2UI (S6.k, C35)

    /// A2UI button action. One in flight per turn. Accepted or "already answered": refetch that turn so the answered state shows, then
    /// clear; any other failure keeps the error for the S6.k2 strip.
    func submitA2uiAction(turnId: String, surfaceId: String, sourceComponentId: String, localModel: JSONValue) async {
        guard !a2uiBusy.contains(turnId) else { return }
        a2uiBusy.insert(turnId)
        a2uiErrors[turnId] = nil
        func failed(_ text: String) {
            a2uiBusy.remove(turnId)
            a2uiErrors[turnId] = text
        }
        guard let repo = supervisor.repository else { return failed(L("share_error_offline")) }
        do {
            _ = try await repo.submitA2uiAction(
                sessionId, turnId: turnId, surfaceId: surfaceId, sourceComponentId: sourceComponentId, localModel: localModel)
        } catch {
            if let text = a2uiActionErrorText(error) { return failed(text) }
        }
        if let q = store.turns.last(where: { $0.id == turnId })?.a2ui?["questionId"]?.string { a2uiAnswered.insert(q) }
        if let r = try? await repo.getConversation(sessionId, sinceTurnId: turnId) { apply(r.turns) }
        a2uiBusy.remove(turnId)
        a2uiErrors[turnId] = nil
    }

    /// The render context of the surface of `turnId`. Funcs open only on the Meta root (FuncRouter, then the files sheets or
    /// `openURL`); an agent log is read-only (no actions, no answers).
    func a2uiContext(turnId: String, surface: JSONValue, openURL: @escaping @MainActor (URL) -> Void) -> A2uiContext {
        let binding = a2uiBinding(surface: surface, turns: store.turns, answeredHere: a2uiAnswered)
        var ctx = A2uiContext(
            questionBound: binding.questionBound, answered: binding.answered, busy: a2uiBusy.contains(turnId), error: a2uiErrors[turnId])
        ctx.submittingQuestions = submitting
        ctx.errorQuestions = questionErrors
        ctx.live = a2uiLive.contains(turnId)
        ctx.questionCard = { [weak self] q in self?.card(for: q) ?? QuestionCardModel(question: q) }
        let sid = sessionId
        let supervisor = self.supervisor
        ctx.pipelineCard = { [weak supervisor] componentId in
            guard let repo = supervisor?.repository else { throw HubError.closed }
            return try await repo.getPipelineCard(sid, turnId: turnId, componentId: componentId)
        }
        if let files {
            ctx.workDirectoryId = files.workDirectoryId
            ctx.listDirectory = { [weak supervisor, weak files] path in
                guard let repo = supervisor?.repository, let wd = files?.workDirectoryId else { throw HubError.closed }
                return try await repo.listWorkDirectoryEntries(wd, relativePath: path)
            }
            ctx.loadImage = { [weak files] path, media in await files?.loadImage(Self.mediaFile(path, media)) }
            ctx.mediaPlayer = { [weak files] path, media in
                guard let files else { return AnyView(EmptyView()) }
                return AnyView(MediaPlayerView(file: Self.mediaFile(path, media), model: files))
            }
        }
        if isMetaRoot {
            ctx.onFunc = { [weak self] fn in
                guard let route = FuncRouter.route(fn) else { return }
                if case .openUrl(let u) = route { openURL(u) } else { self?.files?.open(route) }
            }
        }
        guard !readOnly else { return ctx }
        let surfaceId = A2uiBinding.asString(surface["surfaceId"]) ?? ""
        ctx.onAction = { [weak self] source, model in
            Task { await self?.submitA2uiAction(turnId: turnId, surfaceId: surfaceId, sourceComponentId: source, localModel: model) }
        }
        ctx.onAnswer = { [weak self] questionId, selected, custom in
            Task { await self?.submit(questionId: questionId, selected: selected, customText: custom) }
        }
        return ctx
    }

    /// The C30-shaped file of a C37 `@media` decoration (what the S13 image loader and player take).
    nonisolated static func mediaFile(_ path: String, _ media: A2uiMediaDto) -> WorkFileDto {
        WorkFileDto(
            relativePath: path, fileName: FilesModel.leaf(path), kind: media.kind, contentType: media.contentType, size: media.size,
            modifiedUtc: nil, text: nil, textTruncated: false, lineCount: nil, mediaToken: media.token, etag: media.etag ?? "",
            width: media.width, height: media.height)
    }

    /// Demotes the composer's Send while an unanswered card is the primary action of the visible feed.
    func updatePrimary(visibleIds: [String]) {
        let id = lowestVisibleOpenQuestion(visibleIds: visibleIds, turns: store.turns, submitting: submitting)
        composer.sendDemoted = id != nil
    }
}

extension ConversationModel: ComposerHost {
    func addPending(_ p: PendingSend) { store.addPending(p) }
    func sendAccepted(_ clientMessageId: String, _ result: SendPromptResult) { store.markAccepted(clientMessageId, result) }
    func sendFailed(_ clientMessageId: String) { store.markFailed(clientMessageId) }
    func removePending(_ clientMessageId: String) { store.removePending(clientMessageId) }
    func pendingSend(_ clientMessageId: String) -> PendingSend? { store.pending.first { $0.clientMessageId == clientMessageId } }
}
