import Foundation

/// The scripted desktop behind `RemoteRepository.fake` (`-DysonFakeMode`, UI tests, screenshots). Stateful: sending a prompt
/// makes a running turn, a second send while busy is queued, Stop (`CancelPrompt`) ends it. Pushes go through the repository's
/// real `route`, so the bus and the screens see them exactly like live ones. Main-actor isolated, so it is Sendable.
///
/// Sessions of every work directory: the Meta root `meta-<workDirId>` (idle), `s-fix-ci` (busy, 2 queued) and `s-plan` (idle).
/// The Meta conversation holds every C26 row kind; `s-fix-ci` ends in a running turn that only Stop finishes.
final class FakeHub {
    private let hostId: String
    private let workDirectories: [WorkDirectoryDto]
    private let completionDelay: Duration
    weak var repository: RemoteRepository?

    private typealias Obj = [String: JSONValue]
    private var turns: [String: [Obj]] = [:]
    private var busy: Set<String> = ["s-fix-ci"]
    private var queue: [String: [Obj]] = [:]
    private var runToken: [String: Int] = [:]
    private var serial = 0
    private var currentSlug = "claude-sonnet-5-5"
    private var currentEffort: String? = "medium"

    init(hostId: String, workDirectories: [WorkDirectoryDto], completionDelay: Duration = .seconds(6)) {
        self.hostId = hostId
        self.workDirectories = workDirectories
        self.completionDelay = completionDelay
        queue["s-fix-ci"] = [
            turn("q-1", instruction: "Also run the full suite", started: Self.at(40), cmid: "queued-1"),
            turn("q-2", instruction: "And update the docs", started: Self.at(41), cmid: "queued-2"),
        ]
    }

    func handle(_ target: String, _ a: [JSONValue]) async throws -> JSONValue? {
        func text(_ i: Int) -> String? { a.indices.contains(i) ? a[i].string : nil }
        let sid = text(0) ?? ""
        switch target {
        case "GetServerInfo":
            return .object(["id": .string(hostId), "name": .string("Fake"), "ver": .string("0"), "api": .int(Int64(Contract.apiMajor))])
        case "ListWorkDirectories":
            return .array(workDirectories.map {
                .object(["id": .string($0.id), "name": .string($0.name), "path": .string($0.path), "lastOpenedUtc": JSONValue.string($0.lastOpenedUtc)])
            })
        case "ListSessions":
            return .array([session("meta-\(sid)"), session("s-fix-ci"), session("s-plan")])
        case "OpenMetaSession":
            return session("meta-\(sid)")
        case "GetConversation":
            return try conversation(sid, before: text(1), since: text(2), limit: a.indices.contains(3) ? a[3].int : nil)
        case "Subscribe", "Unsubscribe":
            return nil
        case "SendPrompt", "SendPromptWithImages":
            return send(sid, text: text(1) ?? "", clientMessageId: text(2), images: a.indices.contains(3) ? a[3].array?.count ?? 0 : 0)
        case "CancelPrompt":
            cancel(sid)
            return nil
        case "AnswerQuestion":
            try answer(sid, questionId: text(1) ?? "", selected: a.indices.contains(2) ? (a[2].array ?? []).compactMap(\.string) : [], custom: text(3))
            return nil
        case "GetSessionModel":
            return modelState()
        case "SetSessionModel":
            currentSlug = text(1) ?? currentSlug
            currentEffort = text(2)
            return modelState()
        case "GetWorkFile": return try workFile(text(1) ?? "")
        case "ListWorkDirectoryEntries": return listing(text(1) ?? "")
        case "GetScratchFile": return scratchFile(a.indices.contains(1) ? a[1].int ?? 0 : 0)
        case "ListMetaAgents":
            return Self.agents
        case "ListPlans":
            return Self.plans
        case "GetPlan":
            guard a.indices.contains(1), let id = a[1].int else { throw HubError.server("unknown_plan") }
            // Plans outside the panel list (the S6.d10 `open_plan:464` action) get the files-plan detail.
            guard case .array(let all) = Self.plans, case .object(var plan)? = all.first(where: { $0["id"]?.int == id }) else { return planDetail(id) }
            plan["markdown"] = .string("# \(plan["title"]?.string ?? "Plan")\n\n## Goal\n\nShip the **Meta panel** on iOS.\n\n- Agents tab\n- Plans tab\n- Questions tab\n")
            return .object(plan)
        case "ListPendingQuestions":
            return pendingQuestions(sid)
        case "GetToolCall":
            return try toolCall(sid, turnId: text(1) ?? "", callId: text(2) ?? "")
        case "GetPipelineCard":
            return Self.pipelineCard
        case "GetMetaHud":
            return sid.hasPrefix("meta-") ? Self.metaHud : .null
        case "SubmitA2uiAction":
            try submitA2uiAction(sid, turnId: text(1) ?? "", surfaceId: text(2) ?? "", model: a.indices.contains(4) ? a[4] : .null)
            return .object(["ok": .bool(true)])
        default:
            throw HubError.server("not_in_fake_mode")
        }
    }

    // MARK: Meta panel and tool log

    private static let agents: JSONValue = .object(["agents": .array([
        .object([
            "id": .string("ag-1"), "subagentId": .int(3), "agentMode": .string("Meta Agent Drone"), "title": .string("Add the Meta panel"),
            "status": .string("Active"), "isRunning": .bool(true), "modelLabel": .string("Sonnet 5.5 · Anthropic / claude-sonnet-5-5"),
            "activity": .string("Editing MetaPanelModel.swift"), "todoDone": .int(2), "todoTotal": .int(5),
            "children": .array([
                .object(["id": .string("ag-2"), "subagentId": .int(4), "agentMode": .string("Explore"), "title": .string("Find the plan writers"),
                         "status": .string("Completed"), "isRunning": .bool(false), "children": .array([])]),
                .object(["id": .string("ag-3"), "subagentId": .int(5), "agentMode": .string("Drone"), "status": .string("Active"),
                         "isRunning": .bool(true), "activity": .string("Running the facade tests"), "children": .array([])]),
            ]),
        ]),
        .object(["id": .string("ag-4"), "subagentId": .int(1), "agentMode": .string("Drone"), "title": .string("Typed roster"),
                 "status": .string("Completed"), "isRunning": .bool(false), "children": .array([])]),
    ])])

    /// C45 / S6.l: the Meta root's HUD (collapsed on open: the first snapshot never auto-opens).
    private static let metaHud: JSONValue = .object([
        "turnId": .string("mt-hud"),
        "surface": .object([
            "surfaceId": .string("meta_hud_surface"), "revision": .int(1), "dataModel": .object([:]),
            "components": .array([
                .object(["id": .string("root"), "component": .string("Column"), "children": .array([.string("stats"), .string("plan")])]),
                .object(["id": .string("stats"), "component": .string("StatGroup"), "items": .array([
                    .object(["label": .string("Drones"), "value": .string("2")]),
                    .object(["label": .string("Plans"), "value": .string("1 building")]),
                    .object(["label": .string("Questions"), "value": .string("1")]),
                ])]),
                .object(["id": .string("plan"), "component": .string("ActionButton"), "label": .string("Plan 14"), "func": .string("open_plan:14")]),
            ]),
        ]),
    ])

    private static let plans: JSONValue = .array([
        .object(["id": .int(14), "title": .string("Meta panel on iOS"), "status": .string("Building"), "updatedUtc": .string("2026-12-06T09:40:12Z")]),
        .object(["id": .int(13), "title": .string("Agent logs"), "status": .string("Draft"), "updatedUtc": .string("2026-12-06T08:15:00Z")]),
        .object(["id": .int(12), "title": .string("Remote device access"), "status": .string("Completed"), "updatedUtc": .string("2026-12-04T17:02:44Z")]),
        .object(["id": .int(9), "title": .string("Retired spike"), "status": .string("Stale"), "updatedUtc": .string("2026-11-20T10:00:00Z"),
                 "archivedUtc": .string("2026-11-28T12:00:00Z")]),
    ])

    /// C38: the turns of the session that hold an unanswered question.
    private func pendingQuestions(_ sid: String) -> JSONValue {
        .array(list(sid).compactMap { t in
            guard let q = t["question"], q["answer"] == nil, let id = t["id"] else { return nil }
            return .object(["turnId": id, "message": t["assistantText"] ?? .string(""), "postedUtc": t["startedUtc"] ?? .string(Self.at(0)), "question": q])
        })
    }

    /// C27 detail of one call: the listed row plus canned arguments and result.
    private func toolCall(_ sid: String, turnId: String, callId: String) throws -> JSONValue {
        guard let t = list(sid).first(where: { $0["id"]?.string == turnId }), let calls = t["toolCalls"]?.array,
              case .object(var c)? = calls.first(where: { $0["callId"]?.string == callId }) else { throw HubError.server("unknown_call") }
        c["argumentsJson"] = .string("{\"path\":\"\(c["summary"]?.string ?? "")\",\"stage\":1}")
        c["result"] = c["resultPreview"]
        return .object(c)
    }

    private func calls(_ turnId: String, _ rows: [(String, String, Int, String, String?)]) -> JSONValue {
        .array(rows.enumerated().map { i, r in
            var o: Obj = [
                "callId": .string("\(turnId)-c\(i)"), "name": .string(r.0), "stage": .int(1), "round": .int(Int64(r.2)), "status": .string(r.3),
                "summary": .string(r.1), "startedUtc": .string(Self.at(10 + i)),
            ]
            if r.3 != "Working" { o["completedUtc"] = .string(Self.at(10 + i)) }
            if let p = r.4 { o["resultPreview"] = .string(p) }
            return .object(o)
        })
    }

    // MARK: Sessions

    private func session(_ id: String) -> JSONValue {
        let meta = id.hasPrefix("meta-")
        var o: Obj = [
            "id": .string(id), "agentMode": .string(meta ? "Meta Agent" : id == "s-plan" ? "Plan" : "Work"), "status": .string("Active"),
            "isMetaAgent": .bool(meta), "isBusy": .bool(busy.contains(id)), "queuedCount": .int(Int64(queue[id]?.count ?? 0)),
            "lastActivityUtc": .string(id == "s-fix-ci" ? "2026-12-10T09:58:12Z" : meta ? "2026-12-10T09:30:00Z" : "2026-12-08T14:20:31Z"),
        ]
        if meta { o["title"] = .string("Meta Agent") } else if id == "s-fix-ci" { o["title"] = .string("Fix flaky CI test") }
        return .object(o)
    }

    // MARK: Conversation

    private static func at(_ minute: Int) -> String { String(format: "2026-12-06T08:%02d:00Z", minute) }

    private func now() -> String {
        serial += 1
        return ISO8601DateFormatter().string(from: Date().addingTimeInterval(Double(serial) * 0.001))
    }

    private func turn(
        _ id: String, kind: String = "Normal", instruction: String? = nil, text: String? = nil, started: String, completed: String? = nil,
        tools: Int = 0, cmid: String? = nil, images: Int = 0, comments: [String] = [], question: JSONValue? = nil,
        toolCalls: JSONValue? = nil, interim: [(Int, String)] = []
    ) -> Obj {
        var t: Obj = ["id": .string(id), "kind": .string(kind), "startedUtc": .string(started), "toolCallCount": .int(Int64(tools))]
        if let instruction { t["instruction"] = .string(instruction) }
        if let text { t["assistantText"] = .string(text) }
        if let completed { t["completedUtc"] = .string(completed) }
        if let cmid { t["clientMessageId"] = .string(cmid) }
        if images > 0 { t["imageCount"] = .int(Int64(images)) }
        if !comments.isEmpty { t["comments"] = .array(comments.map { JSONValue.string($0) }) }
        if let question { t["question"] = question }
        if let toolCalls { t["toolCalls"] = toolCalls }
        if !interim.isEmpty { t["interimTexts"] = .array(interim.map { .object(["round": .int(Int64($0.0)), "text": .string($0.1)]) }) }
        return t
    }

    private func initialTurns(_ sid: String) -> [Obj] {
        if sid.hasPrefix("meta-") {
            let branch: JSONValue = .object([
                "id": .string("fq-1"), "question": .string("Which **branch** should I use?"),
                "choices": .array([.string("dev-bleeding-edge"), .string("master")]), "multiSelect": .bool(false), "allowCustomAnswer": .bool(true),
            ])
            return [
                turn("mt-1", instruction: "Summarise the open plans", text: "## Plans\n\nThere are **2** open plans. Run `BeginBuildPlan` to start one.\n\n- Part 2: sessions\n- Part 3: files",
                     started: Self.at(1), completed: Self.at(2)),
                filesActionsTurn(),
                turn("mt-2", instruction: "", started: Self.at(3), completed: Self.at(3), comments: ["Please keep it short", "And skip the tests"]),
                turn("mt-3", kind: "DisplayInfo", text: "Opened plan 446 for you.", started: Self.at(4), completed: Self.at(4)),
                turn("mt-4", kind: "DisplayInfo", text: "[spoken] Opened plan 446.", started: Self.at(5), completed: Self.at(5)),
                turn("mt-5", instruction: "What is in these photos?", started: Self.at(6), completed: Self.at(7), images: 2),
                // Before mt-6 so the newest turn (the feed's landing spot in UI tests) stays the question card.
                a2uiFormTurn(),
                turn("mt-6", text: "I need a decision before continuing.", started: Self.at(8), completed: Self.at(9), question: branch)
                    .merging(["a2ui": Self.questionCard(branch)]) { a, _ in a },
            ] + (ProcessInfo.processInfo.arguments.contains("-DysonFakeDashboard") ? [a2uiDashboardTurn()] : [])
        }
        let first = turn("ct-1", instruction: "List the failing tests", text: "Two tests fail:\n\n- `RetryTests.Backoff`\n- `HubTests.Reconnect`",
                         started: Self.at(10), completed: Self.at(12), tools: 3,
                         toolCalls: calls("ct-1", [
                            ("Grep", "\"Retry\" in src", 0, "Completed", "src/RetryTests.cs:12"),
                            ("ReadFile", "src/RetryTests.cs", 0, "Completed", "1|using Xunit;"),
                            ("ShellExecute", "dotnet test", 1, "Failed", "exitCode=1"),
                         ]), interim: [(0, "Let me look for the retry tests.")])
        return sid == "s-fix-ci"
            ? [first, turn("ct-2", instruction: "Fix them", text: "Looking at RetryTests.Backoff…", started: Self.at(13), tools: 1,
                           toolCalls: calls("ct-2", [("ShellExecute", "dotnet test --filter Backoff", 0, "Working", nil)]))]
            : [first]
    }

    private func list(_ sid: String) -> [Obj] {
        if turns[sid] == nil { turns[sid] = initialTurns(sid) }
        return turns[sid] ?? []
    }

    private func conversation(_ sid: String, before: String?, since: String?, limit: Int?) throws -> JSONValue {
        let all = list(sid)
        var page = all
        var hasMore = false
        if let before {
            guard let i = all.firstIndex(where: { $0["id"]?.string == before }) else { throw HubError.server("unknown_turn") }
            let older = Array(all[..<i])
            page = limit.map { Array(older.suffix($0)) } ?? older
            hasMore = page.count < older.count
        } else if let since {
            guard let i = all.firstIndex(where: { $0["id"]?.string == since }) else { throw HubError.server("unknown_turn") }
            page = Array(all[i...])
        } else if let limit {
            page = Array(all.suffix(limit))
            hasMore = page.count < all.count
        }
        return .object(["turns": .array(page.map { .object($0) }), "hasMore": .bool(hasMore)])
    }

    // MARK: Prompts

    private func push(_ target: String, _ args: [JSONValue]) { repository?.route(target: target, arguments: args) }

    private func pushTurn(_ sid: String, _ t: Obj) { push("TurnUpserted", [.string(sid), .object(t)]) }

    private func pushStatus(_ sid: String) {
        let isBusy = busy.contains(sid)
        push("SessionStatus", [.string(sid), .object([
            "status": .string("Active"), "isBusy": .bool(isBusy), "queuedCount": .int(Int64(queue[sid]?.count ?? 0)),
        ])])
    }

    private func send(_ sid: String, text: String, clientMessageId: String?, images: Int) -> JSONValue {
        serial += 1
        let t = turn("new-\(serial)", instruction: text, started: now(), cmid: clientMessageId, images: images)
        let queued = busy.contains(sid)
        if queued {
            queue[sid, default: []].append(t)
            pushStatus(sid)
        } else {
            start(sid, t)
        }
        var r: Obj = ["turnId": t["id"] ?? .null, "queued": .bool(queued)]
        if let clientMessageId { r["clientMessageId"] = .string(clientMessageId) }
        return .object(r)
    }

    private func start(_ sid: String, _ t: Obj) {
        var t = t
        t["startedUtc"] = .string(now())
        _ = list(sid)
        turns[sid]?.append(t)
        busy.insert(sid)
        pushTurn(sid, t)
        pushStatus(sid)
        let token = (runToken[sid] ?? 0) + 1
        runToken[sid] = token
        let delay = completionDelay
        Task {
            try? await Task.sleep(for: delay)
            self.finish(sid, token: token)
        }
    }

    /// Completes the running turn (`reply` nil = stopped), then starts the next queued one.
    private func completeRunning(_ sid: String, reply: Bool) {
        guard var list = turns[sid], let i = list.lastIndex(where: { $0["completedUtc"] == nil }) else { return }
        list[i]["completedUtc"] = .string(now())
        if reply { list[i]["assistantText"] = .string("Done: \(list[i]["instruction"]?.string ?? "")") }
        turns[sid] = list
        pushTurn(sid, list[i])
    }

    private func finish(_ sid: String, token: Int) {
        guard runToken[sid] == token else { return }
        completeRunning(sid, reply: true)
        startNextOrIdle(sid)
    }

    /// Stop ends only the running turn: like the desktop (`CancelPromptAsync`), queued turns stay queued and the next one starts.
    private func cancel(_ sid: String) {
        runToken[sid] = (runToken[sid] ?? 0) + 1
        completeRunning(sid, reply: false)
        startNextOrIdle(sid)
    }

    private func startNextOrIdle(_ sid: String) {
        if var q = queue[sid], !q.isEmpty {
            let next = q.removeFirst()
            queue[sid] = q
            start(sid, next)
        } else {
            busy.remove(sid)
            pushStatus(sid)
        }
    }

    private func answer(_ sid: String, questionId: String, selected: [String], custom: String?) throws {
        _ = list(sid)
        guard var list = turns[sid], let i = list.firstIndex(where: { $0["question"]?["id"]?.string == questionId }),
              case .object(var q)? = list[i]["question"] else { throw HubError.server("unknown_question") }
        if q["answer"] != nil { throw HubError.server("HubException: question already answered") }
        var ans: Obj = ["selected": .array(selected.map { JSONValue.string($0) }), "answeredUtc": .string(now())]
        if let custom { ans["customText"] = .string(custom) }
        q["answer"] = .object(ans)
        list[i]["question"] = .object(q)
        // C34c: a derived card is rebuilt answered (no Submit, the pick filled).
        if list[i]["a2ui"]?["surfaceId"]?.string?.hasPrefix(Self.questionPrefix) == true { list[i]["a2ui"] = Self.questionCard(.object(q)) }
        turns[sid] = list
        pushTurn(sid, list[i])
    }

    // MARK: A2UI (S6.k, C35)

    private static let questionPrefix = "dyson_question_"

    /// C34c: the host-derived question card (the shape of `DysonA2uiQuestionCard.Build`); revision 2 once answered.
    private static func questionCard(_ q: JSONValue) -> JSONValue {
        func c(_ id: String, _ component: String, _ props: Obj = [:]) -> JSONValue {
            .object(props.merging(["id": .string(id), "component": .string(component)]) { a, _ in a })
        }
        func path(_ p: String) -> JSONValue { .object(["@path": .string(p)]) }
        let answer = q["answer"]
        let custom = q["allowCustomAnswer"]?.bool == true || answer?["customText"]?.string != nil
        var children: [String] = ["title", "choices"]
        var components: [JSONValue] = [
            c("root", "Card", ["child": .string("body")]),
            c("title", "Text", ["text": q["question"] ?? .string(""), "variant": .string("h5")]),
            c("choices", "ChoicePicker", [
                "options": .array((q["choices"]?.array ?? []).map { JSONValue.object(["label": $0, "value": $0]) }), "value": path("/selected"),
                "variant": .string(q["multiSelect"]?.bool == true ? "multipleSelection" : "mutuallyExclusive"), "displayStyle": .string("checkbox"),
            ]),
        ]
        if custom {
            children.append("custom")
            components.append(c("custom", "TextField", ["label": .string("Other"), "value": path("/custom"), "variant": .string("longText")]))
        }
        if answer == nil {
            children.append("submit")
            components.append(c("submit", "Button", ["child": .string("submit_label"), "variant": .string("primary"), "action": .object(["event": .object([
                "name": .string("answer"), "context": .object(["selected": path("/selected"), "custom": path("/custom")]),
            ])])]))
            components.append(c("submit_label", "Text", ["text": .string("Submit answer")]))
        }
        components.append(c("body", "Column", ["children": .array(children.map { JSONValue.string($0) })]))
        let id = q["id"]?.string ?? ""
        return .object([
            "surfaceId": .string(questionPrefix + id.replacingOccurrences(of: "-", with: "")), "questionId": .string(id),
            "components": .array(components), "revision": .int(answer == nil ? 1 : 2),
            "dataModel": .object(["selected": answer?["selected"] ?? .array([]), "custom": answer?["customText"] ?? .string("")]),
        ])
    }

    /// A question-bound form surface: TextField with `@checks`, ChoicePicker, Select, CheckBox inside Tabs/Card, a submit Button.
    /// The question itself is embedded (the turn carries `questionEmbedded`, no standalone card).
    private func a2uiFormTurn(revision: Int = 1, model: JSONValue? = nil, note: String? = nil) -> Obj {
        func c(_ id: String, _ component: String, _ props: Obj = [:]) -> JSONValue {
            .object(props.merging(["id": .string(id), "component": .string(component)]) { a, _ in a })
        }
        func path(_ p: String) -> JSONValue { .object(["@path": .string(p)]) }
        let required: JSONValue = .array([.object([
            "condition": .object(["@call": .string("required"), "args": .object(["value": path("/name")])]),
            "message": .string("Enter a service name."),
        ])])
        func option(_ v: String, _ label: String) -> JSONValue { .object(["value": .string(v), "label": .string(label)]) }
        let components: [JSONValue] = [
            c("root", "Column", ["children": .array([.string("title"), .string("tabs")]), "gap": .int(2)]),
            c("title", "Text", ["text": .string("Deploy request"), "variant": .string("h3")]),
            c("tabs", "Tabs", ["tabs": .array([
                .object(["title": .string("Form"), "child": .string("card")]),
                .object(["title": .string("Summary"), "child": .string("summary")]),
            ])]),
            c("card", "Card", ["child": .string("form")]),
            c("form", "Column", ["children": .array(["name", "env", "region", "notify", "go"].map { JSONValue.string($0) }), "gap": .int(3)]),
            c("name", "TextField", ["label": .string("Service name"), "value": path("/name"), "@checks": required]),
            c("env", "ChoicePicker", ["label": .string("Environment"), "options": .array([option("staging", "Staging"), option("production", "Production")]),
                                      "value": path("/env")]),
            c("region", "Select", ["label": .string("Region"), "options": .array([.string("eu-west"), .string("us-east")]), "value": path("/region")]),
            c("notify", "CheckBox", ["label": .string("Notify the team"), "value": path("/notify")]),
            c("go", "Button", ["child": .string("go_label"), "variant": .string("primary"), "@checks": required,
                               "action": .object(["event": .object(["name": .string("submit")])])]),
            c("go_label", "Text", ["text": .string("Deploy")]),
            c("summary", "Text", ["text": .object(["@call": .string("formatString"), "args": .object([
                "value": .string("Deploy ${/name} to ${/env} (${/region})")])])]),
        ]
        let dataModel = model ?? .object(["name": .string(""), "env": .array([.string("staging")]), "region": .string("eu-west"), "notify": .bool(true)])
        return [
            "id": .string("mt-7"), "kind": .string("DisplayInfo"), "assistantText": .string(note ?? "Fill in the deploy request."),
            "startedUtc": .string(Self.at(7)), "completedUtc": .string(Self.at(7)), "toolCallCount": .int(0), "questionEmbedded": .bool(true),
            "a2ui": .object([
                "surfaceId": .string("deploy_form"), "questionId": .string("fq-form"), "revision": .int(Int64(revision)),
                "components": .array(components), "dataModel": dataModel,
            ]),
        ]
    }

    /// `-DysonFakeDashboard` (screenshots only, so UI tests keep landing on the question card): a Part 6 surface with data,
    /// chart, table and Dyson components as the newest turn.
    private func a2uiDashboardTurn() -> Obj {
        func c(_ id: String, _ component: String, _ props: Obj = [:]) -> JSONValue {
            .object(props.merging(["id": .string(id), "component": .string(component)]) { a, _ in a })
        }
        func point(_ x: String, _ y: Int) -> JSONValue { .object(["x": .string(x), "y": .int(Int64(y))]) }
        func stat(_ label: String, _ value: String) -> JSONValue { .object(["label": .string(label), "value": .string(value)]) }
        let components: [JSONValue] = [
            c("root", "Column", ["children": .array(["title", "stats", "chart", "progress", "table", "tags", "agents", "pipeline"].map { JSONValue.string($0) }), "gap": .int(2)]),
            c("title", "Text", ["text": .string("Build dashboard"), "variant": .string("h3")]),
            c("stats", "StatGroup", ["items": .array([stat("Tests", "452"), stat("Failures", "0"), stat("Coverage", "81%")])]),
            c("chart", "BarChart", ["title": .string("Tests per part"), "data": .array([point("P1", 120), point("P2", 84), point("P3", 96), point("P4", 61), point("P5", 91)])]),
            c("progress", "Progress", ["value": .int(72), "label": .string("Plan 478")]),
            c("table", "Table", ["columns": .array([.string("Group"), .object(["label": .string("Components"), "align": .string("end")])]),
                                  "rows": .array([.array([.string("Data"), .int(13)]), .array([.string("Charts"), .int(7)]), .array([.string("Media"), .int(8)])])]),
            c("tags", "TagList", ["tags": .array([.string("ios"), .string("a2ui"), .string("part-6")])]),
            c("agents", "SubagentTasks", ["agentId": .int(3)]),
            c("pipeline", "PipelineRun", ["runId": .int(12)]),
        ]
        return [
            "id": .string("mt-8"), "kind": .string("DisplayInfo"), "assistantText": .string("Here is the build dashboard."),
            "startedUtc": .string(Self.at(10)), "completedUtc": .string(Self.at(10)), "toolCallCount": .int(0),
            "a2ui": .object(["surfaceId": .string("dashboard"), "revision": .int(1), "components": .array(components), "dataModel": .object([:])]),
        ]
    }

    /// C36 snapshot for the dashboard's PipelineRun (the shape of hub-pipeline-card.json).
    private static let pipelineCard: JSONValue = .object([
        "isActive": .bool(false),
        "groups": .array([.object([
            "run": .object(["runId": .int(12), "header": .string("CI #345"), "title": .string("iOS Part 6"), "meta": .string("dev-bleeding-edge · 1a2b3c4 · push"),
                            "stateLabel": .string("Success"), "stateClass": .string("success"), "isRunning": .bool(false), "isActive": .bool(false)]),
            "jobs": .array([
                .object(["id": .int(101), "name": .string("build"), "stateLabel": .string("Success"), "stateClass": .string("success"),
                         "isRunning": .bool(false), "isActive": .bool(false), "duration": .string("1m 12s")]),
                .object(["id": .int(102), "name": .string("test"), "stateLabel": .string("Success"), "stateClass": .string("success"),
                         "isRunning": .bool(false), "isActive": .bool(false), "duration": .string("4m 3s")]),
            ]),
            "hiddenJobs": .int(0),
        ])]),
    ])

    private var a2uiAnswered = false

    /// C35: validates like the desktop (`checks_failed`, `already answered`), then answers and republishes the surface.
    private func submitA2uiAction(_ sid: String, turnId: String, surfaceId: String, model: JSONValue) throws {
        // C35 on a derived card: resolved from the question (turnId ignored), like the desktop.
        if surfaceId.hasPrefix(Self.questionPrefix) {
            guard let q = list(sid).lazy.compactMap({ $0["a2ui"]?["surfaceId"]?.string == surfaceId ? $0["question"] : nil }).first,
                  let qid = q["id"]?.string else { throw HubError.server("HubException: unknown_surface") }
            let custom = model["custom"]?.string.flatMap { $0.isBlank ? nil : $0 }
            return try answer(sid, questionId: qid, selected: (model["selected"]?.array ?? []).compactMap(\.string), custom: custom)
        }
        guard turnId == "mt-7", surfaceId == "deploy_form" else { throw HubError.server("HubException: unknown_surface") }
        if a2uiAnswered { throw HubError.server("HubException: question already answered") }
        let name = model["name"]?.string ?? ""
        if name.isBlank { throw HubError.server("HubException: checks_failed: Enter a service name.") }
        a2uiAnswered = true
        _ = list(sid)
        guard var list = turns[sid], let i = list.firstIndex(where: { $0["id"]?.string == turnId }) else { return }
        list[i] = a2uiFormTurn(revision: 2, model: model, note: "Deploying \(name).")
        turns[sid] = list
        pushTurn(sid, list[i])
    }

    // MARK: Model

    private func modelState() -> JSONValue {
        func model(_ slug: String, _ label: String, _ efforts: [String], _ def: String?) -> JSONValue {
            var o: Obj = ["slug": .string(slug), "label": .string(label), "efforts": .array(efforts.map { JSONValue.string($0) })]
            if let def { o["defaultEffort"] = .string(def) }
            return .object(o)
        }
        let all: [(String, String, [String], String?)] = [
            ("claude-opus-5-5", "claude-opus-5-5 · Anthropic / claude-opus-5-5", ["none", "low", "medium", "high", "xhigh"], "high"),
            ("claude-sonnet-5-5", "claude-sonnet-5-5 · Anthropic / claude-sonnet-5-5", ["none", "low", "medium", "high"], "high"),
            ("local-small", "Local small · Local / local-small", [], nil),
        ]
        let cur = all.first { $0.0 == currentSlug } ?? all[1]
        guard case .object(var current) = model(cur.0, cur.1, cur.2, cur.3) else { return .null }
        if let currentEffort { current["effort"] = .string(currentEffort) }
        return .object(["current": .object(current), "models": .array(all.map { model($0.0, $0.1, $0.2, $0.3) })])
    }

    // MARK: Files (plan 476)

    /// S6.d10: one Meta message with every route kind plus a PC-only action.
    private func filesActionsTurn() -> Obj {
        func action(_ label: String, _ fn: String, _ runsOn: String) -> JSONValue {
            .object(["label": .string(label), "func": .string(fn), "runsOn": .string(runsOn)])
        }
        return [
            "id": .string("mt-x"), "kind": .string("DisplayInfo"), "assistantText": .string("Plan 464 is ready. Pick what to open."),
            "startedUtc": .string(Self.at(2)), "completedUtc": .string(Self.at(2)), "toolCallCount": .int(0),
            "actions": .array([
                action("Open plan", "open_plan:464", "phone"), action("Scratch notes", "open_scratch:12", "phone"),
                action("README", "open_file:docs/remote/README.md", "phone"), action("Photo", "open_file:photos/garden.jpg", "phone"),
                action("Repo root", "open_folder:.", "phone"), action("Docs site", "open_url:https://example.com/docs", "phone"),
                action("Rebuild", "rebuild_index", "pc"),
            ]),
        ]
    }

    private func workFile(_ path: String) throws -> JSONValue {
        let name = path.split(separator: "/").last.map(String.init) ?? path
        var o: Obj = ["relativePath": .string(path), "fileName": .string(name), "modifiedUtc": .string(Self.at(20))]
        if path.hasSuffix(".md") {
            let text = "# Dyson remote\n\nPair the phone with the desktop, then open a work directory.\n"
            o["kind"] = .string("markdown"); o["contentType"] = .string("text/markdown")
            o["text"] = .string(text); o["size"] = .int(Int64(text.utf8.count)); o["lineCount"] = .int(3); o["textTruncated"] = .bool(false)
        } else if path == "photos/garden.jpg" {
            // No media client in fake mode: the viewer shows media_error for the picture.
            o["kind"] = .string("image"); o["contentType"] = .string("image/jpeg"); o["size"] = .int(184_320)
            o["mediaToken"] = .string("fake-token"); o["etag"] = .string("r1-fake"); o["width"] = .int(1600); o["height"] = .int(1200)
        } else {
            throw HubError.server("HubException: file_not_found")
        }
        return .object(o)
    }

    private func listing(_ path: String) -> JSONValue {
        func entry(_ name: String, _ rel: String, dir: Bool, size: Int? = nil) -> JSONValue {
            var e: Obj = ["name": .string(name), "relativePath": .string(rel), "isDirectory": .bool(dir), "modifiedUtc": .string(Self.at(20))]
            if let size { e["size"] = .int(Int64(size)) }
            return .object(e)
        }
        var o: Obj = ["relativePath": .string(path), "truncated": .bool(false)]
        switch path {
        case "":
            o["entries"] = .array([entry("docs", "docs", dir: true), entry("photos", "photos", dir: true), entry("README.md", "README.md", dir: false, size: 2048)])
        case "docs":
            o["parent"] = .string("")
            o["entries"] = .array([entry("remote", "docs/remote", dir: true), entry("README.md", "docs/README.md", dir: false, size: 1024)])
        default:
            let parent = path.split(separator: "/").dropLast().joined(separator: "/")
            o["parent"] = .string(parent)
            o["entries"] = .array(path == "docs/remote" ? [entry("README.md", "docs/remote/README.md", dir: false, size: 512)] : [])
        }
        return .object(o)
    }

    private func scratchFile(_ id: Int) -> JSONValue {
        .object([
            "id": .int(Int64(id)), "title": .string("Build notes"), "updatedUtc": .string(Self.at(30)),
            "markdown": .string("# Build notes\n\n- S1 server landed\n- A2 viewer next\n"),
        ])
    }

    private func planDetail(_ id: Int) -> JSONValue {
        .object([
            "id": .int(Int64(id)), "title": .string("Mobile files"), "status": .string("Building"), "updatedUtc": .string(Self.at(31)),
            "markdown": .string("# Plan\n\nBody"),
        ])
    }
}
