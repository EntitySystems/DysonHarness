import Foundation
import Testing
@testable import DysonKit

@MainActor
struct A2uiSurfaceTests {
    private func fixtureTurn(_ name: String) throws -> TurnDto {
        try #require(try TestFixtures.decode([JSONValue].self, name)[safe: 1]).decoded(TurnDto.self)
    }

    @Test func parsesComponentsModelAndRevision() throws {
        let s = A2uiSurfaceData.parse(try #require(try fixtureTurn("hub-event-turn-upserted-a2ui").a2ui))
        #expect(s.surfaceId == "deploy_status" && s.revision == 3 && s.questionId == nil && s.lastError == nil)
        #expect(s.components["root"]?["component"] == .string("Column") && s.components.count == 8)
        #expect(s.dataModel["rows"]?.array?.count == 2)
        #expect(A2uiSurfaceData.childIds(try #require(s.components["root"])) == ["title", "name", "greet", "items", "go"])
        #expect(A2uiSurfaceData.childIds(try #require(s.components["items"])) == ["row"])
    }

    @Test func parsesEmbeddedQuestionsAndSurvivesGarbage() throws {
        let s = A2uiSurfaceData.parse(try #require(try fixtureTurn("hub-event-turn-upserted-a2ui-question").a2ui))
        guard case .present(let q, let card)? = s.embedded["7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f"] else { Issue.record("not present"); return }
        #expect(q.choices == ["staging", "production"])
        #expect(card?["surfaceId"]?.string == "dyson_question_7c8d9e0f1a2b4c3d8e4f5a6b7c8d9e0f" && card?["questionId"]?.string == q.id)
        #expect(s.embedded["8d9e0f1a-2b3c-4d4e-9f5a-6b7c8d9e0f1a"] == .withdrawn)
        let junk = A2uiSurfaceData.parse(.object(["components": .array([.int(1), .object(["component": .string("Text")])]),
                                                  "dataModel": .array([]), "revision": .string("x"), "lastError": .string("  ")]))
        #expect(junk.components.isEmpty && junk.dataModel == .object([:]) && junk.revision == 0 && junk.lastError == nil)
        #expect(A2uiSurfaceData.parse(.null) == A2uiSurfaceData())
    }

    @Test func localStateResetsOnANewRevisionOrSurface() throws {
        let dto = try #require(try fixtureTurn("hub-event-turn-upserted-a2ui").a2ui)
        let a = A2uiSurfaceData.parse(dto)
        let state = A2uiSurfaceState(model: a.dataModel)
        #expect(!state.dirty)
        #expect(state.write("/name", .string("api")))
        #expect(state.dirty && state.model["name"] == .string("api"))
        #expect(!state.write("", .int(1)) || state.model.object != nil) // the model stays an object
        guard case .object(var o) = dto else { return }
        o["revision"] = .int(4)
        #expect(A2uiSurfaceData.parse(.object(o)).stateKey != a.stateKey)
        o["revision"] = .int(3); o["surfaceId"] = .string("other")
        #expect(A2uiSurfaceData.parse(.object(o)).stateKey != a.stateKey)
        o["surfaceId"] = .string("deploy_status"); o["components"] = .array([])
        #expect(A2uiSurfaceData.parse(.object(o)).stateKey == a.stateKey) // same revision: local edits survive a re-render
    }

    /// C34c: the derived card couples its inputs (single-select only); an agent form without the card's shape does not.
    @Test func derivedCardCouplesSingleSelectInputs() throws {
        let card = try #require(try fixtureTurn("hub-event-turn-upserted-question-card").a2ui)
        let data = A2uiSurfaceData.parse(card)
        #expect(data.singleSelectQuestion && data.questionId == "b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e")
        #expect(data.components["submit"] != nil)
        let host = A2uiHost(data: data, state: A2uiSurfaceState(model: data.dataModel), turnId: "t", ctx: .preview, renderers: [:])
        let choices = A2uiNode(id: "choices", props: try #require(data.components["choices"]), scope: "", depth: 1, inline: false, host: host)
        let custom = A2uiNode(id: "custom", props: try #require(data.components["custom"]), scope: "", depth: 1, inline: false, host: host)
        #expect(choices.write("value", .array([.string("eu-west")])))
        #expect(custom.write("value", .string("ap-south")))
        #expect(host.state.model["selected"] == .array([]) && host.state.model["custom"] == .string("ap-south"))
        #expect(choices.write("value", .array([.string("us-east")])))
        #expect(host.state.model["custom"] == .string("") && host.state.model["selected"] == .array([.string("us-east")]))
        // Multi-select or no question binding: no coupling.
        guard case .object(var o) = card, case .array(var comps)? = o["components"] else { return }
        comps = comps.map { c in
            guard case .object(var p) = c, p["id"] == .string("choices") else { return c }
            p["variant"] = .string("multipleSelection")
            return .object(p)
        }
        o["components"] = .array(comps)
        #expect(!A2uiSurfaceData.parse(.object(o)).singleSelectQuestion)
        #expect(!A2uiSurfaceData.parse(try #require(try fixtureTurn("hub-event-turn-upserted-a2ui").a2ui)).singleSelectQuestion)
        // The answered card: no Submit, the pick filled, a new revision (local state resets).
        let answered = A2uiSurfaceData.parse(try #require(try fixtureTurn("hub-event-turn-upserted-question-card-answered").a2ui))
        #expect(answered.components["submit"] == nil && answered.dataModel["selected"] == .array([.string("eu-west")]))
        #expect(answered.stateKey != data.stateKey)
    }

    /// QuestionSlot: the card's context is bound to its question and sends C35 under the card's surface id.
    @Test func questionSlotCardContextRoutesToTheCardSurface() throws {
        let card: JSONValue = .object(["surfaceId": .string("dyson_question_abc"), "questionId": .string("q")])
        var sent: [String] = []
        var host = A2uiContext.inert
        host.error = "layout error"
        host.busy = true
        host.onCardAction = { sid, src, _ in sent.append(sid + "/" + src) }
        let c = A2uiQuestionSlot.cardContext(host, card: card, answered: false)
        #expect(c.questionBound && !c.answered && c.busy && c.error == nil)
        c.onAction?("submit", .object([:]))
        #expect(sent == ["dyson_question_abc/submit"])
        #expect(A2uiQuestionSlot.cardContext(host, card: card, answered: true).answered)
        #expect(A2uiQuestionSlot.cardContext(.inert, card: card, answered: false).onAction == nil) // an agent log: read-only
    }

    @Test func errorStripText() {
        #expect(A2uiSurfaceData.errorText(lastError: nil, hostError: nil) == nil)
        #expect(A2uiSurfaceData.errorText(lastError: nil, hostError: " ") == nil)
        #expect(A2uiSurfaceData.errorText(lastError: "bad tree", hostError: "x") == L("a2ui_error") + ": bad tree")
        #expect(A2uiSurfaceData.errorText(lastError: nil, hostError: "checks_failed: Enter a name") == L("a2ui_error") + ": checks_failed: Enter a name")
    }

    @Test func nodeHelpersResolveAndWrite() throws {
        let data = A2uiSurfaceData.parse(try #require(try fixtureTurn("hub-event-turn-upserted-a2ui").a2ui))
        let host = A2uiHost(data: data, state: A2uiSurfaceState(model: data.dataModel), turnId: "t", ctx: .preview, renderers: [:])
        let go = A2uiNode(id: "go", props: try #require(data.components["go"]), scope: "", depth: 1, inline: false, host: host)
        let name = A2uiNode(id: "name", props: try #require(data.components["name"]), scope: "", depth: 1, inline: false, host: host)
        let items = A2uiNode(id: "items", props: try #require(data.components["items"]), scope: "", depth: 1, inline: false, host: host)
        #expect(go.name == "Button" && go.child()?.id == "go_label")
        #expect(go.checks() == ["Enter a name."] && go.visibleChecks().isEmpty && !go.actionEnabled)
        #expect(items.children().map(\.scope) == ["/rows/0", "/rows/1"])
        #expect(name.write("value", .string("api")) && name.string("value") == "api")
        #expect(go.checks().isEmpty && go.actionEnabled && go.dirty)
        #expect(!go.write("child", .string("x"))) // a literal prop is not written
        var fired: [String] = []
        var ctx = A2uiContext.preview
        ctx.onAction = { id, model in fired.append(id + "=" + (model["name"]?.string ?? "")) }
        let host2 = A2uiHost(data: data, state: host.state, turnId: "t", ctx: ctx, renderers: [:])
        A2uiNode(id: "go", props: try #require(data.components["go"]), scope: "", depth: 1, inline: false, host: host2).performAction()
        #expect(fired == ["go=api"])
        var answered = ctx
        answered.answered = true
        let host3 = A2uiHost(data: data, state: host.state, turnId: "t", ctx: answered, renderers: [:])
        let ro = A2uiNode(id: "name", props: try #require(data.components["name"]), scope: "", depth: 1, inline: false, host: host3)
        #expect(ro.readOnly && !ro.write("value", .string("x")))
    }

    @Test func surfaceEntryFollowsTheTurnBeforeItsActions() throws {
        var t = try fixtureTurn("hub-event-turn-upserted-a2ui")
        t.actions = [try JSONValue.object(["label": .string("Open"), "func": .string("open_plan:1"), "runsOn": .string("phone")]).decoded(ActionDto.self)]
        #expect(Feed.entries(turns: [t], pending: [], isMetaRoot: true).map(\.id) == ["t-" + t.id, "k-" + t.id, "x-" + t.id])
        #expect(Feed.entries(turns: [t], pending: [], isMetaRoot: false).map(\.id) == ["t-" + t.id, "k-" + t.id])
        let deleted = try fixtureTurn("hub-event-turn-upserted-a2ui-deleted")
        #expect(!Feed.entries(turns: [deleted], pending: [], isMetaRoot: true).contains { $0.id.hasPrefix("k-") })
    }

    @Test func questionBinding() throws {
        let surface: JSONValue = .object(["surfaceId": .string("s"), "questionId": .string("q1")])
        let none = a2uiBinding(surface: .object([:]), turns: [])
        #expect(!none.questionBound && !none.answered)
        let open = a2uiBinding(surface: surface, turns: [])
        #expect(open.questionBound && !open.answered)
        let answered = try JSONValue.object([
            "id": .string("t"), "kind": .string("Normal"), "startedUtc": .string("2026-12-06T08:00:00Z"),
            "question": .object(["id": .string("q1"), "question": .string("?"),
                                 "answer": .object(["selected": .array([]), "answeredUtc": .string("2026-12-06T08:00:00Z")])]),
        ]).decoded(TurnDto.self)
        let done = a2uiBinding(surface: surface, turns: [answered])
        #expect(done.questionBound && done.answered)
        // An embedded question's turn omits `question`: the surface's own entry, or a local action, marks it answered.
        #expect(a2uiBinding(surface: surface, turns: [], answeredHere: ["q1"]).answered)
        let embedded: JSONValue = .object(["surfaceId": .string("s"), "questionId": .string("q1"), "embeddedQuestions": .array([
            .object(["id": .string("q1"), "answer": .object(["selected": .array([]), "answeredUtc": .string("2026-12-06T08:00:00Z")])]),
        ])])
        #expect(a2uiBinding(surface: embedded, turns: []).answered)
        #expect(!a2uiBinding(surface: surface, turns: [], answeredHere: ["q2"]).answered)
    }

    @Test func actionErrorMapping() {
        #expect(a2uiActionErrorText(HubError.server("HubException: question already answered")) == nil)
        #expect(a2uiActionErrorText(HubError.server("Method does not exist.")) == L("a2ui_feature_unavailable"))
        #expect(a2uiActionErrorText(HubError.server("An unexpected error occurred. HubException: checks_failed: Enter a name.")) == "checks_failed: Enter a name")
        #expect(a2uiActionErrorText(HubError.server("not_question_bound")) == "not_question_bound")
        #expect(a2uiActionErrorText(HubError.closed) == L("share_error_offline"))
        #expect(a2uiActionErrorText(HubError.decoding) == L("common_server_error"))
    }

    @Test func submitArgsMatchTheFixtureShape() async throws {
        let fixture = try #require(try TestFixtures.decode(JSONValue.self, "hub-submit-a2ui-action-args").array)
        let (repo, calls) = makeRepo { _, _ in .object(["ok": .bool(true)]) }
        let r = try await repo.submitA2uiAction(
            try #require(fixture[0].string), turnId: try #require(fixture[1].string), surfaceId: try #require(fixture[2].string),
            sourceComponentId: try #require(fixture[3].string), localModel: fixture[4])
        #expect(r.ok)
        #expect(calls.all == [Call(target: "SubmitA2uiAction", args: fixture)])
    }

    @Test func modelSubmitsRefetchesAndMapsErrors() async throws {
        let bus = AppEventBus()
        let fail = Box<String>()
        let (repo, calls) = makeRepo(bus: bus) { t, _ in
            switch t {
            case "SubmitA2uiAction":
                if let m = fail.all.last { throw HubError.server(m) }
                return .object(["ok": .bool(true)])
            case "GetConversation": return page([])
            default: return nil
            }
        }
        let sup = ConnectionSupervisor.fake(bus: bus, hostId: "h", state: .connected, repository: repo)
        let m = ConversationModel(supervisor: sup, bus: bus, sessionId: "s", isMetaRoot: true, workDirName: nil, title: nil)
        await m.submitA2uiAction(turnId: "t1", surfaceId: "f", sourceComponentId: "go", localModel: .object([:]))
        #expect(calls.all.map(\.target) == ["SubmitA2uiAction", "GetConversation"])
        #expect(calls.all[1].args[2] == .string("t1"))
        #expect(m.a2uiBusy.isEmpty && m.a2uiErrors.isEmpty)
        fail.append("HubException: checks_failed: Enter a name.")
        await m.submitA2uiAction(turnId: "t1", surfaceId: "f", sourceComponentId: "go", localModel: .object([:]))
        #expect(m.a2uiErrors["t1"] == "checks_failed: Enter a name" && m.a2uiBusy.isEmpty)
        let ctx = m.a2uiContext(turnId: "t1", surface: .object(["surfaceId": .string("f"), "questionId": .string("q")])) { _ in }
        #expect(ctx.error == "checks_failed: Enter a name" && ctx.questionBound && !ctx.answered && ctx.onAction != nil)
        fail.append("HubException: question already answered")
        await m.submitA2uiAction(turnId: "t1", surfaceId: "f", sourceComponentId: "go", localModel: .object([:]))
        #expect(m.a2uiErrors.isEmpty && calls.all.last?.target == "GetConversation")
        // A QuestionSlot card acts under its own surface id through the same C35 path.
        let before = calls.all.count
        ctx.onCardAction?("dyson_question_abc", "submit", .object(["selected": .array([.string("a")])]))
        #expect(await eventually { calls.all.count > before })
        #expect(calls.all[before].target == "SubmitA2uiAction" && calls.all[before].args[1] == .string("t1")
                && calls.all[before].args[2] == .string("dyson_question_abc") && calls.all[before].args[3] == .string("submit"))
    }
}

private extension Array {
    subscript(safe i: Int) -> Element? { indices.contains(i) ? self[i] : nil }
}
