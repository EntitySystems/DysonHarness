import Foundation
import Observation

/// Loading, failed (no data to show yet) or ready. A refresh that fails keeps the last `.ready` snapshot.
nonisolated enum Loadable<T: Equatable & Sendable>: Equatable, Sendable {
    case loading
    case failed
    case ready(T)

    var value: T? { if case .ready(let v) = self { v } else { nil } }
    var isFailed: Bool { if case .failed = self { true } else { false } }
    fileprivate var keepOrFail: Loadable<T> { if case .ready = self { self } else { .failed } }
}

nonisolated enum MetaTab: Equatable, Sendable, CaseIterable { case agents, plans, questions }

/// F55 Build button state of the open plan sheet. `requested` = the message went out; it settles when the plan turns Building.
nonisolated enum PlanBuildState: Equatable, Sendable { case idle, sending, requested, failed }

/// The UI half of one comment batch (editor, pending list toggle, send state). One per `CommentTarget`: the open plan sheet's
/// `comments` and the model's `chatComments`. The pending items live in `commentDrafts` so they outlive the sheet.
nonisolated struct CommentUi: Equatable, Sendable {
    var editor: CommentEditor?
    var showPending = false
    var sending = false
    var sendError = false
    var confirmDiscard = false
    /// Counts successful sends; the UI shows its confirmation and clears the text selection when it changes.
    var sentNotice = 0
}

/// S10.f: the plan whose body is open. Its comment fields (S10.f2 editor, S10.f3 pending list) are `comments`.
nonisolated struct PlanSheetState: Equatable, Sendable {
    var planId: Int
    var title: String
    var body: Loadable<String> = .loading
    var comments = CommentUi()
    /// Status from `GetPlan`; `MetaPanelModel.planSheetStatus` prefers the live list.
    var status: String?
    var build = PlanBuildState.idle
    /// Counts successful build requests; the UI shows its confirmation once per change.
    var buildNotice = 0
}

/// S10 Meta panel state. Created only for Meta roots. Nothing here edits an agent or a plan; the only write is a comment batch (one
/// per plan and one for the chat), sent as one ordinary chat message through `sendMessage` (no new hub method), plus the Build request
/// (a chat message) and `AnswerQuestion`. After every (re)connect (`run()`, driven by `.task(id: supervisor.epoch)`): Subscribe, then
/// list agents, plans and questions in parallel; pushes replace the held snapshot wholesale (foreign ids ignored). The event streams
/// are opened before the first hub call, so no push is missed.
@Observable @MainActor
final class MetaPanelModel {
    static let relistTries = 3

    let sessionId: String
    let workDirId: String

    private(set) var agents: Loadable<[AgentNodeDto]> = .loading
    private(set) var plans: Loadable<[PlanDto]> = .loading
    /// S10.g: the open question cards (C38), oldest first.
    private(set) var questions: Loadable<[PendingQuestionDto]> = .loading
    /// The question row showing its answer card (one at a time), or nil.
    private(set) var expandedQuestion: String?
    /// Question ids with an `AnswerQuestion` in flight / whose last answer failed.
    private(set) var questionSubmitting: Set<String> = []
    private(set) var questionErrors: Set<String> = []
    /// S10.g Show in chat: the turn S6 should scroll to; S6 calls `scrolledToTurn()` once it did.
    private(set) var scrollToTurn: String?
    private(set) var panelOpen = false
    private(set) var selectedTab = MetaTab.agents
    /// Agent ids whose activity shows 3 lines instead of 1.
    private(set) var expandedCards: Set<String> = []
    /// Agent ids whose nested rows show all children instead of 3.
    private(set) var expandedNested: Set<String> = []
    private(set) var planSheet: PlanSheetState?
    /// S6 Meta chat comments (editor, pending sheet, send state); the items are `commentDrafts[.session]`.
    private(set) var chatComments = CommentUi()
    /// Pending comments per target (a plan, or the Meta chat), kept until sent or discarded.
    /// ponytail: in-memory draft; lost when the model is released or the process dies. Upgrade path: UserDefaults per session.
    private(set) var commentDrafts: [CommentTarget: [CommentItem]] = [:]

    /// False when no send path is wired: neither the plan sheet nor the chat then shows a comment affordance.
    var commentsEnabled: Bool { sendMessage != nil }
    /// The hub is connected (the desktop's runtime-ready half of CanBuild).
    var connected: Bool { supervisor.state == .connected }

    @ObservationIgnored private let supervisor: ConnectionSupervisor
    @ObservationIgnored private let bus: AppEventBus
    @ObservationIgnored private let sendMessage: (@MainActor (String) async -> Bool)?
    @ObservationIgnored private let buildTimeout: Duration
    @ObservationIgnored private let newId: () -> String
    @ObservationIgnored private var cards: [String: QuestionCardModel] = [:]
    @ObservationIgnored private var sendingTargets: Set<CommentTarget> = []
    @ObservationIgnored private var sheetTask: Task<Void, Never>?
    /// The one relist loop for `questionEmbedded` pushes; a push while it runs only asks for one more pass (no task per push).
    @ObservationIgnored private var relistTask: Task<Void, Never>?
    @ObservationIgnored private var relistAgain = false
    /// Push snapshots seen per list: a list result that started before one of them is older than it and must not overwrite it.
    @ObservationIgnored private var agentPushes = 0
    @ObservationIgnored private var planPushes = 0
    @ObservationIgnored private var questionPushes = 0
    /// S6.d7: the first applied snapshot of each connection is history (silent); `known` only grows.
    @ObservationIgnored private var silentNext = true
    @ObservationIgnored private var known: Set<String>?
    /// `run()` restarts whenever the Meta root reappears; only a new connection (epoch) makes the next snapshot silent again.
    @ObservationIgnored private var silentEpoch: Int?

    /// Build requests per plan, in flight or sent and not yet Building; survives closing the sheet so a reopened sheet cannot
    /// double-send. Dropped on failure, when the plan shows Building, or after `buildTimeout` (the Meta Agent never started it).
    private final class BuildRequest { var sent = false }
    @ObservationIgnored private var buildRequests: [Int: BuildRequest] = [:]

    init(
        supervisor: ConnectionSupervisor, bus: AppEventBus, sessionId: String, workDirId: String,
        sendMessage: (@MainActor (String) async -> Bool)? = nil, buildTimeout: Duration = .seconds(120),
        newId: @escaping () -> String = { UUID().uuidString }
    ) {
        self.supervisor = supervisor
        self.bus = bus
        self.sessionId = sessionId
        self.workDirId = workDirId
        self.sendMessage = sendMessage
        self.buildTimeout = buildTimeout
        self.newId = newId
    }

    // MARK: Tab counts

    var agentCount: Int? { agents.value?.count }
    var planCount: Int? { plans.value?.count }
    var questionCount: Int? { questions.value?.count }

    // MARK: Lifecycle

    /// Runs until cancelled (the view's task, restarted on every epoch change = reconnect).
    func run() async {
        let agentEvents = bus.subscribe(Topics.metaAgents(sessionId))
        let planEvents = bus.subscribe(Topics.plans(workDirId))
        let sessionEvents = bus.subscribe(Topics.session(sessionId))
        if silentEpoch != supervisor.epoch { silentEpoch = supervisor.epoch; silentNext = true }
        let a = Task { for await e in agentEvents { if Task.isCancelled { return }; self.handle(e) } }
        let p = Task { for await e in planEvents { if Task.isCancelled { return }; self.handle(e) } }
        let s = Task { for await e in sessionEvents { if Task.isCancelled { return }; self.handle(e) } }
        await withTaskCancellationHandler {
            await resync()
            await a.value
            await p.value
            await s.value
        } onCancel: {
            a.cancel(); p.cancel(); s.cancel()
        }
    }

    /// The panel's screen is gone: the server stops pushing the Meta root to us unless the chat still holds its own subscription.
    func stop() {
        guard let repo = supervisor.repository else { return }
        let id = sessionId
        Task { try? await repo.unsubscribe(id, owner: self) }
    }

    private func handle(_ e: MetaAgentsEvent) {
        guard case .snapshot(let sid, let list) = e, sid == sessionId else { return } // .started is our own output on this topic
        agentPushes += 1
        announceStarts(list.agents)
        agents = .ready(list.agents)
    }

    private func handle(_ e: PlansEvent) {
        guard case .snapshot(let wd, let list) = e, wd == workDirId else { return }
        planPushes += 1
        plans = .ready(list)
        settle()
    }

    private func handle(_ e: HubEvent) {
        if case .turnUpserted(let sid, let turn) = e, sid == sessionId { applyTurn(turn) }
    }

    private func announceStarts(_ list: [AgentNodeDto]) {
        let r = AgentStartRules.detect(known: known, agents: list, silent: silentNext)
        known = r.known
        silentNext = false
        for node in r.started { bus.publish(Topics.metaAgents(sessionId), .started(sessionId: sessionId, node: node)) }
    }

    func resync() async {
        // ponytail: a failed Subscribe is not surfaced; the lists still load, only live pushes would be missing until the next reconnect.
        if let repo = supervisor.repository { try? await repo.subscribe(sessionId, owner: self) }
        await refresh()
    }

    private func capture<T: Sendable>(_ body: () async throws -> T) async -> Result<T, Error> {
        do { return .success(try await body()) } catch { return .failure(error) }
    }

    private func refresh() async {
        guard let repo = supervisor.repository else {
            agents = agents.keepOrFail; plans = plans.keepOrFail; questions = questions.keepOrFail
            return
        }
        // Invocation results are not ordered with pushes: a push that lands during the call is newer than the list result.
        let agentPushesAtStart = agentPushes, planPushesAtStart = planPushes, questionPushesAtStart = questionPushes
        let sid = sessionId, wd = workDirId
        async let ar = capture { try await repo.listMetaAgents(sid) }
        async let pr = capture { try await repo.listPlans(wd) }
        async let qr = capture { try await repo.listPendingQuestions(sid) }
        let (a, p, q) = await (ar, pr, qr)
        // A cancelled run (reconnect, screen gone) is not a failure: the next run lists again.
        if Task.isCancelled { return }
        if agentPushes == agentPushesAtStart, case .success(let v) = a { announceStarts(v.agents) }
        if agentPushes != agentPushesAtStart {
            // a newer push already holds the list
        } else if case .success(let v) = a { agents = .ready(v.agents) } else { agents = agents.keepOrFail }
        if planPushes != planPushesAtStart {
        } else if case .success(let v) = p { plans = .ready(v) } else { plans = plans.keepOrFail }
        if questionPushes != questionPushesAtStart, questions.value != nil {
            // Pushes are deltas: a list that raced one is stale, so the held list stays and the relist below replaces it.
        } else if case .success(let v) = q { questions = .ready(v) }
        else if case .failure(let e) = q, (e as? HubError)?.isMissingMethod == true { questions = .ready([]) } // old server: no C38
        else { questions = questions.keepOrFail }
        settle()
        if questionPushes != questionPushesAtStart, case .success = q { await relistQuestions() }
    }

    /// S0.b Retry on any tab: the lists are fetched again.
    func retry() async {
        if agents.isFailed { agents = .loading }
        if plans.isFailed { plans = .loading }
        if questions.isFailed { questions = .loading }
        await refresh()
    }

    // MARK: S10.g questions

    /// One pushed turn. An open question is added (or replaced by id); an answered one is dropped. A turn that lost its question
    /// (withdrawn) is dropped by turn id. A turn whose card is drawn inside an A2UI surface (`questionEmbedded`) carries no question
    /// on the wire, so the list is fetched again instead.
    private func applyTurn(_ turn: TurnDto) {
        let q = turn.question
        if q == nil && turn.questionEmbedded {
            scheduleRelist()
            return
        }
        // Most pushed turns have nothing to do with questions: leave those alone (and do not invalidate an in-flight list).
        if q == nil && (questions.value?.contains { $0.turnId == turn.id } ?? false) == false { return }
        questionPushes += 1
        if let q { cards[q.id]?.update(q) }
        guard let list = questions.value else { return }
        let kept = list.filter { $0.question.id != q?.id && !(q == nil && $0.turnId == turn.id) }
        guard let q, q.answer == nil else { questions = .ready(kept); return }
        let row = PendingQuestionDto(
            turnId: turn.id, message: (turn.assistantText ?? "").trimmingCharacters(in: .whitespacesAndNewlines),
            postedUtc: turn.startedUtc, question: q)
        if let at = list.firstIndex(where: { $0.question.id == q.id }) {
            var next = list
            next[at] = row
            questions = .ready(next)
        } else {
            questions = .ready(kept + [row])
        }
    }

    /// Coalesces relists: a burst of embedded-question pushes (a streaming A2UI turn) used to start one task, each with up to
    /// `relistTries` hub calls decoded on the main actor, per push; they also queued ahead of `AnswerQuestion` on the connection.
    private func scheduleRelist() {
        guard relistTask == nil else { relistAgain = true; return }
        relistTask = Task {
            repeat {
                relistAgain = false
                await relistQuestions()
            } while relistAgain && !Task.isCancelled
            relistTask = nil
        }
    }

    /// A fresh list replaces the held one; a push during the call makes it stale, so it is fetched again.
    private func relistQuestions() async {
        guard let repo = supervisor.repository else { return }
        for _ in 0..<Self.relistTries { // ponytail: under a steady push storm the push-merged list is kept after 3 tries
            let before = questionPushes
            guard let list = try? await repo.listPendingQuestions(sessionId) else { return }
            if questionPushes == before {
                questions = .ready(list)
                for r in list { cards[r.question.id]?.update(r.question) }
                return
            }
        }
    }

    private func dropQuestion(_ id: String) {
        questionPushes += 1
        if let list = questions.value { questions = .ready(list.filter { $0.question.id != id }) }
        questionSubmitting.remove(id)
        questionErrors.remove(id)
        if expandedQuestion == id { expandedQuestion = nil }
        cards[id] = nil
    }

    /// The answer card of a pending row (created on first use, kept while the row lives).
    func card(for row: PendingQuestionDto) -> QuestionCardModel {
        if let c = cards[row.question.id] { return c }
        let c = QuestionCardModel(question: row.question)
        cards[row.question.id] = c
        return c
    }

    func toggleQuestion(_ id: String) { expandedQuestion = expandedQuestion == id ? nil : id }

    /// Same call and rules as S7: the row disappears on success, or when it was answered elsewhere first.
    @discardableResult
    func answerQuestion(_ questionId: String, selected: [String], customText: String?) -> Task<Void, Never>? {
        guard !questionSubmitting.contains(questionId) else { return nil }
        let custom = customText.flatMap { $0.isBlank ? nil : $0 }
        questionSubmitting.insert(questionId)
        questionErrors.remove(questionId)
        cards[questionId]?.lock()
        return Task {
            guard let repo = supervisor.repository else { return questionFailed(questionId) }
            do {
                try await repo.answerQuestion(sessionId, questionId: questionId, selected: selected, customText: custom)
                dropQuestion(questionId)
            } catch let e as HubError where e.isAlreadyAnswered {
                dropQuestion(questionId)
            } catch {
                questionFailed(questionId)
            }
        }
    }

    private func questionFailed(_ id: String) {
        questionSubmitting.remove(id)
        questionErrors.insert(id)
        cards[id]?.fail()
    }

    /// Closes the panel and asks S6 to scroll to that turn.
    func showQuestionInChat(_ turnId: String) {
        sheetTask?.cancel()
        panelOpen = false
        planSheet = nil
        scrollToTurn = turnId
    }

    func scrolledToTurn() { scrollToTurn = nil }

    // MARK: Panel and agents

    func togglePanel() { if panelOpen { closePanel() } else { panelOpen = true } }

    /// Closing the panel (button, scrim, S6.g) also drops the plan sheet and its in-flight load.
    func closePanel() {
        sheetTask?.cancel()
        panelOpen = false
        planSheet = nil
    }

    /// S6.d7 chip tap: open the panel on Agents with that card expanded.
    func openAgent(_ id: String) {
        panelOpen = true
        selectedTab = .agents
        expandedCards.insert(id)
    }

    /// S6.d4 fallback note tap: open the panel on Questions.
    func openQuestions() {
        panelOpen = true
        selectedTab = .questions
    }

    func selectTab(_ tab: MetaTab) { selectedTab = tab }
    func toggleActivity(_ agentId: String) { toggle(&expandedCards, agentId) }
    func toggleNested(_ agentId: String) { toggle(&expandedNested, agentId) }
    private func toggle(_ set: inout Set<String>, _ id: String) { if set.remove(id) == nil { set.insert(id) } }

    // MARK: S10.f plan sheet

    func openPlan(_ plan: PlanDto) {
        planSheet = PlanSheetState(
            planId: plan.id, title: plan.title, comments: CommentUi(sending: sendingTargets.contains(.plan(plan.id))),
            build: buildRequests[plan.id].map { $0.sent ? .requested : .sending } ?? .idle)
        loadPlan(plan.id)
    }

    /// F44 `open_plan:<id>` action: open the panel on Plans with that plan's sheet; the title comes from the list or, failing that, GetPlan.
    func openPlanById(_ id: Int) {
        let title = plans.value?.first { $0.id == id }?.title ?? ""
        panelOpen = true
        selectedTab = .plans
        openPlan(PlanDto(id: id, title: title, status: "", updatedUtc: ""))
    }

    func retryPlan() {
        guard let id = planSheet?.planId else { return }
        planSheet?.body = .loading
        loadPlan(id)
    }

    func dismissPlan() {
        sheetTask?.cancel()
        planSheet = nil
    }

    private func loadPlan(_ planId: Int) {
        sheetTask?.cancel()
        sheetTask = Task {
            let r: PlanDetailDto?
            if let repo = supervisor.repository { r = try? await repo.getPlan(workDirId, planId: planId) } else { r = nil }
            if Task.isCancelled { return }
            guard var sheet = planSheet, sheet.planId == planId else { return }
            if sheet.title.isEmpty { sheet.title = r?.plan.title ?? "" }
            sheet.body = r.map { .ready($0.markdown) } ?? .failed
            sheet.status = r?.plan.status ?? sheet.status
            planSheet = sheet
            settle()
        }
    }

    /// The open plan's status: the live list (`PlansChanged` pushes) wins over the `GetPlan` snapshot.
    var planSheetStatus: String? {
        guard let sheet = planSheet else { return nil }
        return plans.value?.first { $0.id == sheet.planId }?.status ?? sheet.status
    }

    /// F55: the floating Build button shows once the body is loaded and the comment editor is closed, under the desktop rule
    /// (CanBuild: not Building, a send path and a live connection). A request in flight or sent keeps it shown (disabled).
    var planBuildShown: Bool {
        guard let sheet = planSheet, case .ready = sheet.body, sheet.comments.editor == nil else { return false }
        if sheet.build == .sending || sheet.build == .requested { return true }
        return !Self.isBuilding(planSheetStatus) && commentsEnabled && connected
    }

    /// The desktop parses the status enum ignoring case.
    static func isBuilding(_ status: String?) -> Bool { status?.caseInsensitiveCompare("Building") == .orderedSame }

    /// Sends `formatBuildPrompt` through `sendMessage`, like the desktop. The plan turns Building when the Meta Agent's
    /// BeginBuildPlan lands, through the existing `PlansChanged` push.
    @discardableResult
    func buildPlan() -> Task<Void, Never>? {
        guard let sheet = planSheet, let send = sendMessage else { return nil }
        if sheet.build == .sending || sheet.build == .requested || !planBuildShown { return nil }
        let id = sheet.planId
        if buildRequests[id] != nil { return nil }
        let request = BuildRequest()
        buildRequests[id] = request
        mutateSheet(id) { $0.build = .sending }
        let message = formatBuildPrompt(planId: id, title: sheet.title)
        return Task {
            let ok = await send(message)
            if ok { request.sent = true } else if buildRequests[id] === request { buildRequests[id] = nil }
            mutateSheet(id) { if ok { $0.build = .requested; $0.buildNotice += 1 } else { $0.build = .failed } }
            settle()
            guard ok else { return }
            // Not a dead end: if the plan never turns Building (the turn was stopped, the agent declined), Build comes back.
            try? await Task.sleep(for: buildTimeout)
            if buildRequests[id] === request {
                buildRequests[id] = nil
                mutateSheet(id) { if $0.build == .requested { $0.build = .idle } }
            }
        }
    }

    /// A sent (or failed) request is done once the plan is Building: the button then hides by the rule instead of staying
    /// "requested". Also forgets the sent requests of plans the list now shows Building.
    private func settle() {
        for p in plans.value ?? [] where Self.isBuilding(p.status) && buildRequests[p.id]?.sent == true { buildRequests[p.id] = nil }
        if let sheet = planSheet, sheet.build == .requested || sheet.build == .failed, Self.isBuilding(planSheetStatus) {
            planSheet?.build = .idle
        }
    }

    private func mutateSheet(_ planId: Int, _ change: (inout PlanSheetState) -> Void) {
        guard var s = planSheet, s.planId == planId else { return }
        change(&s)
        planSheet = s
    }

    // MARK: Comment batches: one per plan (S10.f1-f3) and one for the Meta chat (S6), each sent as one message

    private func ui(_ target: CommentTarget) -> CommentUi? {
        switch target {
        case .plan(let id): planSheet?.planId == id ? planSheet?.comments : nil
        case .session: chatComments
        }
    }

    /// Applies `change` to the target's `CommentUi`; a plan target whose sheet is not open (or moved on) leaves the state as is.
    private func mutateUi(_ target: CommentTarget, _ change: (inout CommentUi) -> Void) {
        switch target {
        case .plan(let id): mutateSheet(id) { change(&$0.comments) }
        case .session: change(&chatComments)
        }
    }

    private func idle(_ target: CommentTarget) -> CommentUi? {
        guard let u = ui(target), !u.sending, sendMessage != nil else { return nil }
        return u
    }

    func drafts(_ target: CommentTarget) -> [CommentItem] { commentDrafts[target] ?? [] }

    private func message(_ target: CommentTarget, _ items: [CommentItem]) -> String {
        CommentBatch.message(target, planTitle: planSheet?.title, sessionId: sessionId, items: items)
    }

    /// Whether the batched message with `editor` applied would pass the send limit (the editor's Add is then refused).
    func tooLong(_ target: CommentTarget, editor: CommentEditor) -> Bool {
        CommentBatch.tooLong(target, planTitle: planSheet?.title, sessionId: sessionId, items: drafts(target), editor: editor)
    }

    /// Native menu / a11y Comment: `selected` is the selected text; blank selections do nothing. A chat comment needs the bubble's
    /// `turnId` (`fromAgent` marks a Meta Agent bubble); a plan comment passes neither.
    func commentStart(_ target: CommentTarget, selected: String, turnId: String? = nil, fromAgent: Bool = false) {
        guard idle(target) != nil, !selected.isBlank else { return }
        if target == .session && turnId == nil { return }
        mutateUi(target) { $0.editor = CommentEditor(quote: CommentFormatter.excerpt(selected), turnId: turnId, fromAgent: fromAgent) }
    }

    /// Plan sheet header button (no gesture needed): comments on the plan as a whole, quoting its title. Plan-only.
    func commentHeader() {
        guard let sheet = planSheet else { return }
        let target = CommentTarget.plan(sheet.planId)
        guard idle(target) != nil else { return }
        let quote = CommentFormatter.excerpt(sheet.title.isBlank ? "Plan \(sheet.planId)" : sheet.title)
        mutateUi(target) { $0.editor = CommentEditor(quote: quote) }
    }

    func commentEdit(_ target: CommentTarget, id: String) {
        guard idle(target) != nil, let item = drafts(target).first(where: { $0.id == id }) else { return }
        mutateUi(target) {
            $0.editor = CommentEditor(quote: item.excerpt, text: item.text, editingId: item.id, turnId: item.turnId, fromAgent: item.fromAgent)
        }
    }

    func editorChange(_ target: CommentTarget, text: String) {
        guard idle(target) != nil else { return }
        mutateUi(target) { $0.editor?.text = text }
    }

    func editorCancel(_ target: CommentTarget) {
        guard idle(target) != nil else { return }
        mutateUi(target) { $0.editor = nil }
    }

    /// Adds (or, when editing, replaces in place) the item. Refused when blank or when the batched message would pass the send limit.
    func editorAdd(_ target: CommentTarget) {
        guard let editor = idle(target)?.editor, !editor.text.isBlank, !tooLong(target, editor: editor) else { return }
        commentDrafts[target] = CommentBatch.with(drafts(target), editor: editor, newId: newId())
        mutateUi(target) { $0.editor = nil; $0.sendError = false }
    }

    func commentRemove(_ target: CommentTarget, id: String) {
        guard idle(target) != nil else { return }
        let left = drafts(target).filter { $0.id != id }
        commentDrafts[target] = left.isEmpty ? nil : left
        if left.isEmpty { mutateUi(target) { $0.showPending = false; $0.sendError = false } }
    }

    /// Opening needs an idle target; closing always works, so a stalled send never traps the pending sheet open.
    func pendingToggle(_ target: CommentTarget) {
        guard let u = ui(target) else { return }
        if !u.showPending && idle(target) == nil { return }
        mutateUi(target) { $0.showPending.toggle() }
    }

    /// One SendPrompt for the whole batch. Failure keeps every item and sets `sendError`; Send again retries.
    @discardableResult
    func commentsSend(_ target: CommentTarget) -> Task<Void, Never>? {
        guard idle(target) != nil, let send = sendMessage else { return nil }
        let items = drafts(target)
        guard !items.isEmpty, sendingTargets.insert(target).inserted else { return nil }
        mutateUi(target) { $0.sending = true; $0.sendError = false }
        let text = message(target, items)
        return Task {
            let ok = await send(text)
            sendingTargets.remove(target)
            // A plan sheet may have closed or moved to another plan meanwhile: only the sent target's draft is touched then.
            if ok { commentDrafts[target] = nil }
            mutateUi(target) {
                if ok { $0.sending = false; $0.showPending = false; $0.confirmDiscard = false; $0.sentNotice += 1 }
                else { $0.sending = false; $0.sendError = true }
            }
        }
    }

    func discardRequest(_ target: CommentTarget) {
        guard idle(target) != nil, !drafts(target).isEmpty else { return }
        mutateUi(target) { $0.confirmDiscard = true }
    }

    func discardCancel(_ target: CommentTarget) { mutateUi(target) { $0.confirmDiscard = false } }

    func discardConfirm(_ target: CommentTarget) {
        guard idle(target) != nil else { return }
        commentDrafts[target] = nil
        mutateUi(target) { $0.showPending = false; $0.confirmDiscard = false; $0.sendError = false }
    }
}
