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
        case "GetPlan": return planDetail(a.indices.contains(1) ? a[1].int ?? 0 : 0)
        default:
            throw HubError.server("not_in_fake_mode")
        }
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
        tools: Int = 0, cmid: String? = nil, images: Int = 0, comments: [String] = [], question: JSONValue? = nil
    ) -> Obj {
        var t: Obj = ["id": .string(id), "kind": .string(kind), "startedUtc": .string(started), "toolCallCount": .int(Int64(tools))]
        if let instruction { t["instruction"] = .string(instruction) }
        if let text { t["assistantText"] = .string(text) }
        if let completed { t["completedUtc"] = .string(completed) }
        if let cmid { t["clientMessageId"] = .string(cmid) }
        if images > 0 { t["imageCount"] = .int(Int64(images)) }
        if !comments.isEmpty { t["comments"] = .array(comments.map { JSONValue.string($0) }) }
        if let question { t["question"] = question }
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
                turn("mt-6", text: "I need a decision before continuing.", started: Self.at(8), completed: Self.at(9), question: branch),
            ]
        }
        let first = turn("ct-1", instruction: "List the failing tests", text: "Two tests fail:\n\n- `RetryTests.Backoff`\n- `HubTests.Reconnect`",
                         started: Self.at(10), completed: Self.at(12), tools: 3)
        return sid == "s-fix-ci" ? [first, turn("ct-2", instruction: "Fix them", text: "Looking at RetryTests.Backoff…", started: Self.at(13), tools: 1)] : [first]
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
