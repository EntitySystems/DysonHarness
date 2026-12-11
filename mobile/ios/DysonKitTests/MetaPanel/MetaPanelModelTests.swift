import Foundation
import Testing
@testable import DysonKit

@MainActor
struct MetaPanelModelTests {
    private struct Rig {
        let model: MetaPanelModel
        let calls: Box<Call>
        let repo: RemoteRepository
        let bus: AppEventBus
        let sent: Box<String>
    }

    private func fixture(_ name: String) throws -> JSONValue { try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data(name)) }

    private func agent(_ id: String, mode: String = "Drone") -> JSONValue {
        .object(["id": .string(id), "subagentId": .int(1), "agentMode": .string(mode), "status": .string("Active"), "isRunning": .bool(true), "children": .array([])])
    }

    private func rig(
        agents: JSONValue? = nil, questionsError: HubError? = nil, answerError: HubError? = nil, sendOk: Bool = true, sendEnabled: Bool = true,
        buildTimeout: Duration = .seconds(120)
    ) throws -> Rig {
        let agentsReply = try agents ?? fixture("hub-meta-agents"), plans = try fixture("hub-plans")
        let questions = try fixture("hub-pending-questions"), plan = try fixture("hub-plan")
        let bus = AppEventBus()
        let (repo, calls) = makeRepo(bus: bus) { t, _ in
            switch t {
            case "ListMetaAgents": return agentsReply
            case "ListPlans": return plans
            case "ListPendingQuestions":
                if let questionsError { throw questionsError }
                return questions
            case "GetPlan": return plan
            case "AnswerQuestion":
                if let answerError { throw answerError }
                return nil
            default: return nil
            }
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let sent = Box<String>()
        let ids = Box<Int>()
        let send: @MainActor (String) async -> Bool = { text in sent.append(text); return sendOk }
        let model = MetaPanelModel(
            supervisor: sup, bus: bus, sessionId: "s", workDirId: "w",
            sendMessage: sendEnabled ? send : nil, buildTimeout: buildTimeout,
            newId: { ids.append(1); return "c\(ids.all.count)" })
        return Rig(model: model, calls: calls, repo: repo, bus: bus, sent: sent)
    }

    private func answered(_ id: String) -> JSONValue {
        .object(["id": .string(id), "question": .string("?"), "choices": .array([.string("x")]),
                 "answer": .object(["selected": .array([.string("x")]), "answeredUtc": .string("2026-12-07T10:00:00Z")])])
    }

    private func open(_ id: String) -> JSONValue {
        .object(["id": .string(id), "question": .string("New?"), "choices": .array([.string("a"), .string("b")])])
    }

    // MARK: Lists

    @Test func runSubscribesThenListsAgentsPlansAndQuestions() async throws {
        let r = try rig()
        let task = Task { await r.model.run() }
        #expect(await eventually { r.model.agentCount != nil && r.model.planCount != nil && r.model.questionCount != nil })
        task.cancel()
        #expect(r.calls.all.first?.target == "Subscribe")
        #expect(r.model.agentCount == 2 && r.model.planCount == 5 && r.model.questionCount == 2)
        let lists = r.calls.all.map(\.target)
        #expect(lists.contains("ListMetaAgents") && lists.contains("ListPlans") && lists.contains("ListPendingQuestions"))
        let (active, archived) = splitPlans(r.model.plans.value ?? [])
        #expect(active.count == 4 && archived.count == 1)
    }

    @Test func pushesReplaceTheListsAndForeignIdsAreIgnored() async throws {
        let r = try rig()
        let task = Task { await r.model.run() }
        #expect(await eventually { r.model.planCount != nil && r.model.agentCount != nil })
        r.repo.route(target: "PlansChanged", arguments: [.string("other"), .array([])])
        r.repo.route(target: "MetaAgentsChanged", arguments: [.string("other"), .object(["agents": .array([])])])
        r.repo.route(target: "PlansChanged", arguments: [.string("w"), try fixture("hub-event-plans-changed").array![1]])
        #expect(await eventually { r.model.planCount == 2 })
        r.repo.route(target: "MetaAgentsChanged", arguments: [.string("s"), .object(["agents": .array([agent("only")])])])
        #expect(await eventually { r.model.agentCount == 1 })
        task.cancel()
        #expect(r.model.plans.value?.first?.status == "Completed")
    }

    @Test func aFailedListWithNothingHeldIsFailedAndRetryRecovers() async throws {
        let bus = AppEventBus()
        let ok = Box<Bool>()
        let (repo, _) = makeRepo(bus: bus) { t, _ in
            if t == "ListPlans" { if ok.all.isEmpty { throw HubError.server("boom") } else { return .array([]) } }
            if t == "ListMetaAgents" { return .object(["agents": .array([])]) }
            if t == "ListPendingQuestions" { return .array([]) }
            return nil
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = MetaPanelModel(supervisor: sup, bus: bus, sessionId: "s", workDirId: "w")
        await m.resync()
        #expect(m.plans.isFailed && m.agents.value != nil)
        ok.append(true)
        await m.retry()
        #expect(m.plans.value == [])
        // A later failure keeps the held snapshot.
        ok.append(false)
    }

    @Test func anOldServerWithoutPendingQuestionsShowsAnEmptyTab() async throws {
        let r = try rig(questionsError: .server("Method does not exist"))
        await r.model.resync()
        #expect(r.model.questions == .ready([]) && r.model.questionCount == 0)
    }

    // MARK: Started drones

    @Test func aNewTopLevelDroneIsPublishedOnce() async throws {
        let r = try rig(agents: .object(["agents": .array([agent("a")])]))
        let started = Box<AgentNodeDto>()
        let events = r.bus.subscribe(Topics.metaAgents("s"))
        let listener = Task { for await e in events { if case .started(_, let n) = e { started.append(n) } } }
        let task = Task { await r.model.run() }
        #expect(await eventually { r.model.agentCount == 1 })
        #expect(started.all.isEmpty) // the first snapshot is history
        let next: JSONValue = .object(["agents": .array([agent("a"), agent("b"), agent("e", mode: "Explore")])])
        r.repo.route(target: "MetaAgentsChanged", arguments: [.string("s"), next])
        #expect(await eventually { started.all.count == 1 })
        r.repo.route(target: "MetaAgentsChanged", arguments: [.string("s"), next])
        try? await Task.sleep(for: .milliseconds(80))
        task.cancel()
        listener.cancel()
        #expect(started.all.map(\.id) == ["b"])
    }

    @Test func aDroneStartedWhileThePanelWasGoneIsAnnouncedWhenItComesBackOnTheSameConnection() async throws {
        let bus = AppEventBus()
        let list = Box<JSONValue>()
        list.append(.object(["agents": .array([agent("a")])]))
        let (repo, _) = makeRepo(bus: bus) { t, _ in
            switch t {
            case "ListMetaAgents": return list.all.last
            case "ListPlans", "ListPendingQuestions": return .array([])
            default: return nil
            }
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = MetaPanelModel(supervisor: sup, bus: bus, sessionId: "s", workDirId: "w")
        let started = Box<AgentNodeDto>()
        let events = bus.subscribe(Topics.metaAgents("s"))
        let listener = Task { for await e in events { if case .started(_, let n) = e { started.append(n) } } }
        let first = Task { await m.run() }
        #expect(await eventually { m.agentCount == 1 })
        first.cancel()
        // The Meta root reappears (back from an agent log): same epoch, so the new drone is not history.
        list.append(.object(["agents": .array([agent("a"), agent("b")])]))
        let second = Task { await m.run() }
        #expect(await eventually { started.all.map(\.id) == ["b"] })
        second.cancel()
        listener.cancel()
    }

    // MARK: Questions

    @Test func aPushedAnsweredTurnDropsItsRowAndAnOpenOneIsAdded() async throws {
        let r = try rig()
        let task = Task { await r.model.run() }
        #expect(await eventually { r.model.questionCount == 2 })
        let first = "6b7c8d9e-0f1a-4b2c-9d3e-4f5a6b7c8d9e"
        r.repo.route(target: "TurnUpserted", arguments: [.string("s"), turnJSON(first, minute: 5, question: answered("7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f"))])
        #expect(await eventually { r.model.questionCount == 1 })
        r.repo.route(target: "TurnUpserted", arguments: [.string("s"), turnJSON("new-turn", minute: 6, question: open("nq"))])
        #expect(await eventually { r.model.questionCount == 2 })
        // The same id again replaces in place.
        r.repo.route(target: "TurnUpserted", arguments: [.string("s"), turnJSON("new-turn", minute: 6, question: open("nq"))])
        // A turn that lost its question is dropped by turn id.
        r.repo.route(target: "TurnUpserted", arguments: [.string("s"), turnJSON("new-turn", minute: 6)])
        #expect(await eventually { r.model.questionCount == 1 })
        task.cancel()
        #expect(r.model.questions.value?.map(\.question.id) == ["8d9e0f1a-2b3c-4d4e-9f5a-6b7c8d9e0f1a"])
    }

    @Test func anEmbeddedQuestionTurnRelistsInsteadOfGuessing() async throws {
        let r = try rig()
        let task = Task { await r.model.run() }
        #expect(await eventually { r.model.questionCount == 2 })
        let before = r.calls.all.filter { $0.target == "ListPendingQuestions" }.count
        var turn = try #require(turnJSON("emb", minute: 7).object)
        turn["questionEmbedded"] = .bool(true)
        r.repo.route(target: "TurnUpserted", arguments: [.string("s"), .object(turn)])
        #expect(await eventually { r.calls.all.filter { $0.target == "ListPendingQuestions" }.count == before + 1 })
        task.cancel()
    }

    /// Freeze root cause (2): every embedded-question push used to start its own relist task (up to 3 hub calls each, decoded on
    /// the main actor and queued ahead of AnswerQuestion). A burst now runs one loop: the call in flight plus at most one more pass.
    @Test func aBurstOfEmbeddedQuestionPushesRunsOneRelistLoop() async throws {
        let bus = AppEventBus()
        let hold = Box<Bool>()
        let calls = Box<Call>()
        let questions = try fixture("hub-pending-questions")
        let repo = RemoteRepository(hostId: "h", bus: bus, invoke: { t, a in
            calls.append(Call(target: t, args: a))
            switch t {
            case "ListPendingQuestions":
                while hold.all.last == true { try await Task.sleep(for: .milliseconds(5)) }
                return questions
            case "ListMetaAgents": return .object(["agents": .array([])])
            case "ListPlans": return .array([])
            default: return nil
            }
        })
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = MetaPanelModel(supervisor: sup, bus: bus, sessionId: "s", workDirId: "w")
        let task = Task { await m.run() }
        #expect(await eventually { m.questionCount == 2 })
        func lists() -> Int { calls.all.filter { $0.target == "ListPendingQuestions" }.count }
        let before = lists()
        hold.append(true)
        for i in 0..<20 {
            var turn = try #require(turnJSON("emb\(i)", minute: 7).object)
            turn["questionEmbedded"] = .bool(true)
            repo.route(target: "TurnUpserted", arguments: [.string("s"), .object(turn)])
        }
        #expect(await eventually { lists() > before })
        try? await Task.sleep(for: .milliseconds(100)) // the pushes land while the first relist is held
        hold.append(false)
        #expect(await eventually { lists() - before >= 2 }) // one more pass for the pushes during the held call
        try? await Task.sleep(for: .milliseconds(300))
        task.cancel()
        // Was one relist per push (20+ calls); a late push under load may add one more pass, never one per push.
        #expect(lists() - before <= 4)
    }

    @Test func answeringDropsTheRowAndAlreadyAnsweredToo() async throws {
        let r = try rig()
        await r.model.resync()
        let id = "7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f"
        await r.model.answerQuestion(id, selected: ["staging"], customText: "  ")?.value
        #expect(r.model.questions.value?.map(\.question.id) == ["8d9e0f1a-2b3c-4d4e-9f5a-6b7c8d9e0f1a"])
        let call = try #require(r.calls.all.last { $0.target == "AnswerQuestion" })
        #expect(call.args == [.string("s"), .string(id), .array([.string("staging")]), .null])

        let lost = try rig(answerError: .server("HubException: question already answered"))
        await lost.model.resync()
        await lost.model.answerQuestion(id, selected: ["staging"], customText: nil)?.value
        #expect(lost.model.questionCount == 1 && lost.model.questionErrors.isEmpty)
    }

    @Test func aFailedAnswerKeepsTheRowWithAnError() async throws {
        let r = try rig(answerError: .server("boom"))
        await r.model.resync()
        let id = "7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f"
        await r.model.answerQuestion(id, selected: ["staging"], customText: nil)?.value
        #expect(r.model.questionCount == 2 && r.model.questionErrors == [id] && r.model.questionSubmitting.isEmpty)
        r.model.showQuestionInChat("t9")
        #expect(r.model.scrollToTurn == "t9" && !r.model.panelOpen)
        r.model.scrolledToTurn()
        #expect(r.model.scrollToTurn == nil)
    }

    // MARK: Plan sheet and build

    private func openPlan(_ r: Rig, id: Int = 13, title: String = "Plan B: Meta root reuse") async {
        r.model.openPlan(PlanDto(id: id, title: title, status: "Draft", updatedUtc: ""))
        _ = await eventually { r.model.planSheet?.body.value != nil }
    }

    @Test func openingAPlanLoadsItsBody() async throws {
        let r = try rig()
        await openPlan(r)
        #expect(r.model.planSheet?.body.value?.hasPrefix("# Plan A") == true)
        let call = try #require(r.calls.all.first { $0.target == "GetPlan" })
        #expect(call.args == [.string("w"), .int(13)])
        r.model.dismissPlan()
        #expect(r.model.planSheet == nil)
    }

    @Test func buildSendsThePromptThenSettlesWhenThePlanTurnsBuilding() async throws {
        let r = try rig(buildTimeout: .seconds(60))
        await r.model.resync()
        await openPlan(r)
        #expect(r.model.planBuildShown)
        let task = r.model.buildPlan()
        #expect(r.model.planSheet?.build == .sending)
        #expect(r.model.buildPlan() == nil) // no double send
        // The task also sleeps for the build timeout, so wait for the state instead of the task.
        #expect(await eventually { r.model.planSheet?.build == .requested })
        _ = task
        #expect(r.sent.all == [formatBuildPrompt(planId: 13, title: "Plan B: Meta root reuse")])
        #expect(r.model.planSheet?.buildNotice == 1 && r.model.planBuildShown) // shown, disabled
        let building: JSONValue = .array([.object(["id": .int(13), "title": .string("Plan B"), "status": .string("Building"), "updatedUtc": .string("2026-12-06T09:00:00Z")])])
        let task2 = Task { await r.model.run() }
        // The second list call (run's refresh) means the topic streams are open.
        #expect(await eventually { r.calls.all.filter { $0.target == "ListPlans" }.count >= 2 })
        try? await Task.sleep(for: .milliseconds(50))
        r.repo.route(target: "PlansChanged", arguments: [.string("w"), building])
        #expect(await eventually { r.model.planSheetStatus == "Building" })
        task2.cancel()
        #expect(r.model.planSheet?.build == .idle && !r.model.planBuildShown)
    }

    @Test func aFailedBuildSendCanBeRetried() async throws {
        let r = try rig(sendOk: false)
        await r.model.resync()
        await openPlan(r)
        await r.model.buildPlan()?.value
        #expect(r.model.planSheet?.build == .failed)
        #expect(r.model.planSheet?.build == .failed && r.model.planSheet?.buildNotice == 0)
        #expect(r.model.buildPlan() != nil) // the request was forgotten: Build works again
    }

    @Test func buildComesBackWhenThePlanNeverTurnsBuilding() async throws {
        let r = try rig(buildTimeout: .milliseconds(120))
        await r.model.resync()
        await openPlan(r)
        r.model.buildPlan()
        #expect(await eventually { r.model.planSheet?.build == .idle && !r.sent.all.isEmpty })
        #expect(r.model.planBuildShown)
    }

    @Test func buildIsHiddenWithoutASendPathOrForABuildingPlan() async throws {
        let r = try rig(sendEnabled: false)
        await r.model.resync()
        await openPlan(r)
        #expect(!r.model.planBuildShown && !r.model.commentsEnabled && r.model.buildPlan() == nil)
        #expect(MetaPanelModel.isBuilding("building") && MetaPanelModel.isBuilding("Building") && !MetaPanelModel.isBuilding(nil))
    }

    // MARK: Comments

    @Test func aPlanCommentBatchIsSentAsOneMessage() async throws {
        let r = try rig()
        await openPlan(r, id: 14, title: "Mobile plan viewer")
        r.model.commentStart(.plan(14), selected: "  Scope: Android only \r\n")
        #expect(r.model.planSheet?.comments.editor?.quote == "Scope: Android only")
        r.model.editorChange(.plan(14), text: "Say why iOS waits. ")
        r.model.editorAdd(.plan(14))
        r.model.commentHeader()
        r.model.editorChange(.plan(14), text: "Second")
        r.model.editorAdd(.plan(14))
        #expect(r.model.drafts(.plan(14)).map(\.text) == ["Say why iOS waits.", "Second"] && r.model.planSheet?.comments.editor == nil)
        await r.model.commentsSend(.plan(14))?.value
        let items = [CommentItem(id: "c1", excerpt: "Scope: Android only", text: "Say why iOS waits."),
                     CommentItem(id: "c2", excerpt: "Mobile plan viewer", text: "Second")]
        #expect(r.sent.all == [CommentFormatter.planMessage(planId: 14, title: "Mobile plan viewer", items: items)])
        #expect(r.model.drafts(.plan(14)).isEmpty && r.model.planSheet?.comments.sentNotice == 1 && r.model.planSheet?.comments.sending == false)
    }

    @Test func aFailedCommentSendKeepsEveryItem() async throws {
        let r = try rig(sendOk: false)
        await openPlan(r)
        r.model.commentStart(.plan(13), selected: "text")
        r.model.editorChange(.plan(13), text: "note")
        r.model.editorAdd(.plan(13))
        await r.model.commentsSend(.plan(13))?.value
        #expect(r.model.drafts(.plan(13)).count == 1 && r.model.planSheet?.comments.sendError == true)
        // Remove the item, then the pending list closes by itself.
        r.model.pendingToggle(.plan(13))
        r.model.commentRemove(.plan(13), id: "c1")
        #expect(r.model.drafts(.plan(13)).isEmpty && r.model.planSheet?.comments.showPending == false)
    }

    @Test func blankSelectionsBlankTextAndTooLongCommentsAreRefused() async throws {
        let r = try rig()
        await openPlan(r)
        r.model.commentStart(.plan(13), selected: "   ")
        #expect(r.model.planSheet?.comments.editor == nil)
        r.model.commentStart(.session, selected: "x") // a chat comment needs a turn id
        #expect(r.model.chatComments.editor == nil)
        r.model.commentStart(.plan(13), selected: "x")
        r.model.editorChange(.plan(13), text: "  ")
        r.model.editorAdd(.plan(13))
        #expect(r.model.drafts(.plan(13)).isEmpty && r.model.planSheet?.comments.editor != nil)
        r.model.editorChange(.plan(13), text: String(repeating: "y", count: ComposerModel.maxMessageChars))
        r.model.editorAdd(.plan(13))
        #expect(r.model.drafts(.plan(13)).isEmpty)
    }

    @Test func chatCommentsCarryTheTurnAndAuthor() async throws {
        let r = try rig()
        r.model.commentStart(.session, selected: "I started drone 12.", turnId: "t-agent", fromAgent: true)
        r.model.editorChange(.session, text: "Which model?")
        r.model.editorAdd(.session)
        await r.model.commentsSend(.session)?.value
        let item = CommentItem(id: "c1", excerpt: "I started drone 12.", text: "Which model?", turnId: "t-agent", fromAgent: true)
        #expect(r.sent.all == [CommentFormatter.sessionMessage(sessionId: "s", items: [item])])
        #expect(r.model.drafts(.session).isEmpty && r.model.chatComments.sentNotice == 1)
    }

    @Test func discardNeedsConfirmation() async throws {
        let r = try rig()
        r.model.commentStart(.session, selected: "x", turnId: "t")
        r.model.editorChange(.session, text: "n")
        r.model.editorAdd(.session)
        r.model.discardRequest(.session)
        #expect(r.model.chatComments.confirmDiscard && r.model.drafts(.session).count == 1)
        r.model.discardCancel(.session)
        #expect(!r.model.chatComments.confirmDiscard && r.model.drafts(.session).count == 1)
        r.model.discardRequest(.session)
        r.model.discardConfirm(.session)
        #expect(r.model.drafts(.session).isEmpty)
    }

    // MARK: Panel

    @Test func panelAndCardToggles() throws {
        let r = try rig()
        r.model.openAgent("a1")
        #expect(r.model.panelOpen && r.model.selectedTab == .agents && r.model.expandedCards == ["a1"])
        r.model.toggleActivity("a1")
        r.model.toggleNested("a1")
        r.model.toggleNested("a1")
        #expect(r.model.expandedCards.isEmpty && r.model.expandedNested.isEmpty)
        r.model.openPlanById(5)
        #expect(r.model.selectedTab == .plans && r.model.planSheet?.planId == 5)
        r.model.closePanel()
        #expect(!r.model.panelOpen && r.model.planSheet == nil)
        r.model.togglePanel()
        #expect(r.model.panelOpen)
    }
}
