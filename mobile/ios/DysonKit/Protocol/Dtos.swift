import Foundation

// DTOs for the whole remote contract (docs/remote/README.md C1-C42). The server omits null fields, so optionals decode as nil
// and counters/lists default; unknown fields are ignored. Timestamps stay strings (use `DysonDate.parse`).

nonisolated struct AnyKey: CodingKey {
    var stringValue: String
    var intValue: Int? { nil }
    init(_ s: String) { stringValue = s }
    init?(stringValue: String) { self.stringValue = stringValue }
    init?(intValue: Int) { nil }
}

nonisolated extension KeyedDecodingContainer where Key == AnyKey {
    /// A required field.
    func req<T: Decodable>(_ k: String) throws -> T { try decode(T.self, forKey: AnyKey(k)) }
    /// An optional field: absent, null or malformed is nil.
    func opt<T: Decodable>(_ k: String) -> T? { try? decodeIfPresent(T.self, forKey: AnyKey(k)) }
    /// A field with a default for absent or malformed values.
    func val<T: Decodable>(_ k: String, _ d: T) -> T { opt(k) ?? d }
}

/// ISO-8601 UTC with `Z` and 0, 3 or 7 fractional digits (Foundation's parser rejects 7).
nonisolated enum DysonDate {
    /// One shared formatter: creating an `ISO8601DateFormatter` per call is expensive and `parse` runs per turn on every insert.
    /// It is configured once and only read afterwards (`date(from:)` is thread-safe).
    nonisolated(unsafe) private static let formatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f
    }()

    static func parse(_ s: String?) -> Date? {
        guard let s else { return nil }
        var whole = s
        var fraction = 0.0
        if let dot = s.firstIndex(of: ".") {
            let digits = s[s.index(after: dot)...].prefix { $0.isNumber }
            fraction = Double("0." + digits) ?? 0
            whole = String(s[..<dot]) + s[s.index(dot, offsetBy: 1 + digits.count)...]
        }
        return formatter.date(from: whole).map { $0.addingTimeInterval(fraction) }
    }
}

// MARK: Pairing and identity (C1-C7, C17)

nonisolated struct InfoDto: Decodable, Equatable, Sendable {
    var id: String, name: String, ver: String, api: Int, fingerprint: String
}

nonisolated struct ServerInfo: Decodable, Equatable, Sendable {
    var id: String, name: String, ver: String, api: Int
}

nonisolated struct AuthRequestBody: Codable, Equatable, Sendable {
    var deviceName: String
    var platform: String = Contract.platform
    var appVersion: String
}

nonisolated struct AuthRequestCreated: Decodable, Equatable, Sendable {
    var ticketId: String, pairingCode: String, pollAfterMs: Int, expiresInMs: Int
}

nonisolated extension AuthRequestCreated {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        ticketId = try c.req("ticketId"); pairingCode = try c.req("pairingCode")
        pollAfterMs = c.val("pollAfterMs", 2000); expiresInMs = c.val("expiresInMs", 300_000)
    }
}

/// status: pending | denied | expired | accepted; token and deviceId only on accepted, exactly once.
nonisolated struct AuthPoll: Decodable, Equatable, Sendable {
    var status: String
    var retryAfterMs: Int?, token: String?, deviceId: String?
}

nonisolated struct MeDto: Decodable, Equatable, Sendable {
    var deviceId: String, name: String, platform: String, createdUtc: String
}

// MARK: Work directories and sessions (C11-C13)

nonisolated struct WorkDirectoryDto: Decodable, Hashable, Sendable, Identifiable {
    var id: String, name: String, path: String
    var lastOpenedUtc: String?
}

nonisolated struct SessionDto: Decodable, Equatable, Sendable, Identifiable {
    var id: String
    var title: String?
    var agentMode: String, status: String
    var isMetaAgent: Bool, isBusy: Bool
    var queuedCount: Int
    var lastActivityUtc: String?
}

nonisolated extension SessionDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); title = c.opt("title"); agentMode = try c.req("agentMode"); status = try c.req("status")
        isMetaAgent = c.val("isMetaAgent", false); isBusy = c.val("isBusy", false); queuedCount = c.val("queuedCount", 0)
        lastActivityUtc = c.opt("lastActivityUtc")
    }
}

nonisolated struct SessionStatusDto: Decodable, Equatable, Sendable {
    var status: String, isBusy: Bool, queuedCount: Int
}

nonisolated extension SessionStatusDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        status = try c.req("status"); isBusy = c.val("isBusy", false); queuedCount = c.val("queuedCount", 0)
    }
}

nonisolated struct SendPromptResult: Decodable, Equatable, Sendable {
    var turnId: String, queued: Bool
    var clientMessageId: String?
}

nonisolated extension SendPromptResult {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        turnId = try c.req("turnId"); queued = c.val("queued", false); clientMessageId = c.opt("clientMessageId")
    }
}

// MARK: Conversation (C15, C23, C26-C28, C34, C38)

nonisolated struct ConversationDto: Decodable, Equatable, Sendable {
    var turns: [TurnDto], hasMore: Bool
}

nonisolated extension ConversationDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        turns = c.val("turns", []); hasMore = c.val("hasMore", false)
    }
}

/// `kind` is the desktop DysonAgentTurnKind name; unknown kinds render as plain text. Turns are replaced by `id`.
nonisolated struct TurnDto: Decodable, Equatable, Sendable, Identifiable {
    var id: String, kind: String
    var instruction: String?, assistantText: String?, title: String?
    var startedUtc: String
    var completedUtc: String?
    var toolCallCount: Int
    var clientMessageId: String?
    var question: QuestionDto?
    var imageCount: Int
    var comments: [String]
    var images: [TurnImageDto]
    var toolCalls: [ToolCallDto]
    var interimTexts: [InterimTextDto]
    var actions: [ActionDto]
    /// C34: the A2UI surface snapshot, raw (`{ surfaceId, questionId?, revision, components[], dataModel, ... }`).
    var a2ui: JSONValue?
    var questionEmbedded: Bool
}

nonisolated extension TurnDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); kind = try c.req("kind"); startedUtc = try c.req("startedUtc")
        instruction = c.opt("instruction"); assistantText = c.opt("assistantText"); title = c.opt("title")
        completedUtc = c.opt("completedUtc"); toolCallCount = c.val("toolCallCount", 0); clientMessageId = c.opt("clientMessageId")
        question = c.opt("question"); imageCount = c.val("imageCount", 0); comments = c.val("comments", [])
        images = c.val("images", []); toolCalls = c.val("toolCalls", []); interimTexts = c.val("interimTexts", [])
        actions = c.val("actions", []); a2ui = c.opt("a2ui"); questionEmbedded = c.val("questionEmbedded", false)
    }
}

/// C28. `runsOn` is "phone" or "pc"; any other value is treated as "pc".
nonisolated struct ActionDto: Decodable, Equatable, Sendable {
    var label: String, fn: String, runsOn: String
    var isPhone: Bool { runsOn == "phone" }
}

nonisolated extension ActionDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        label = c.val("label", ""); fn = c.val("func", ""); runsOn = c.val("runsOn", "pc")
    }
}

/// C27. `status` is Queued, Working, Completed or Failed; an unknown value renders raw.
nonisolated struct ToolCallDto: Decodable, Equatable, Sendable, Identifiable {
    var callId: String, name: String
    var stage: Int, round: Int
    var status: String
    var summary: String?, resultPreview: String?
    var isError: Bool
    var startedUtc: String?, completedUtc: String?
    var redacted: Bool
    var id: String { callId }
}

nonisolated extension ToolCallDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        callId = try c.req("callId"); name = try c.req("name"); stage = c.val("stage", 0); round = c.val("round", 0)
        status = c.val("status", ""); summary = c.opt("summary"); resultPreview = c.opt("resultPreview")
        isError = c.val("isError", false); startedUtc = c.opt("startedUtc"); completedUtc = c.opt("completedUtc")
        redacted = c.val("redacted", false)
    }
}

nonisolated struct InterimTextDto: Decodable, Equatable, Sendable {
    var round: Int, text: String
}

nonisolated extension InterimTextDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        round = c.val("round", 0); text = c.val("text", "")
    }
}

/// C27 `GetToolCall` result.
nonisolated struct ToolCallDetailDto: Decodable, Equatable, Sendable {
    var callId: String, name: String
    var stage: Int, round: Int
    var status: String, argumentsJson: String
    var summary: String?, resultPreview: String?
    var isError: Bool
    var startedUtc: String?, completedUtc: String?
    var redacted: Bool, argumentsTruncated: Bool
    var result: String?
    var resultTruncated: Bool
    var argumentsError: String?
}

nonisolated extension ToolCallDetailDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        callId = try c.req("callId"); name = try c.req("name"); stage = c.val("stage", 0); round = c.val("round", 0)
        status = c.val("status", ""); argumentsJson = c.val("argumentsJson", ""); summary = c.opt("summary")
        resultPreview = c.opt("resultPreview"); isError = c.val("isError", false); startedUtc = c.opt("startedUtc")
        completedUtc = c.opt("completedUtc"); redacted = c.val("redacted", false)
        argumentsTruncated = c.val("argumentsTruncated", false); result = c.opt("result")
        resultTruncated = c.val("resultTruncated", false); argumentsError = c.opt("argumentsError")
    }
}

nonisolated struct TurnImageDto: Decodable, Equatable, Sendable {
    var fileName: String
    var url: String?
}

nonisolated extension TurnImageDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        fileName = c.val("fileName", ""); url = c.opt("url")
    }
}

nonisolated struct QuestionDto: Decodable, Equatable, Sendable, Identifiable {
    var id: String, question: String
    var choices: [String]
    var multiSelect: Bool, allowCustomAnswer: Bool
    var answer: QuestionAnswerDto?
}

nonisolated extension QuestionDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); question = try c.req("question"); choices = c.val("choices", [])
        multiSelect = c.val("multiSelect", false); allowCustomAnswer = c.val("allowCustomAnswer", false); answer = c.opt("answer")
    }
}

nonisolated struct QuestionAnswerDto: Decodable, Equatable, Sendable {
    var selected: [String]
    var customText: String?
    var answeredUtc: String
}

nonisolated extension QuestionAnswerDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        selected = c.val("selected", []); customText = c.opt("customText"); answeredUtc = try c.req("answeredUtc")
    }
}

/// C38 `ListPendingQuestions` item.
nonisolated struct PendingQuestionDto: Decodable, Equatable, Sendable {
    var turnId: String, message: String, postedUtc: String
    var question: QuestionDto
}

nonisolated extension PendingQuestionDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        turnId = try c.req("turnId"); message = c.val("message", ""); postedUtc = try c.req("postedUtc"); question = try c.req("question")
    }
}

// MARK: Meta panel (C21, C22, C40, C41)

nonisolated struct AgentNodeDto: Decodable, Equatable, Sendable, Identifiable {
    var id: String
    var subagentId: Int
    var agentMode: String
    var title: String?
    var status: String
    var isRunning: Bool
    var modelLabel: String?, activity: String?
    var todoDone: Int?, todoTotal: Int?
    var children: [AgentNodeDto]
}

nonisolated extension AgentNodeDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); subagentId = try c.req("subagentId"); agentMode = try c.req("agentMode"); title = c.opt("title")
        status = try c.req("status"); isRunning = c.val("isRunning", false); modelLabel = c.opt("modelLabel")
        activity = c.opt("activity"); todoDone = c.opt("todoDone"); todoTotal = c.opt("todoTotal"); children = c.val("children", [])
    }
}

nonisolated extension AgentNodeDto {
    /// Depth-first search of a C21 tree by node id.
    static func find(_ nodes: [AgentNodeDto], id: String) -> AgentNodeDto? {
        for n in nodes {
            if n.id == id { return n }
            if let hit = find(n.children, id: id) { return hit }
        }
        return nil
    }
}

/// Result of `ListMetaAgents` and payload of `MetaAgentsChanged` (a full snapshot).
nonisolated struct MetaAgentsDto: Decodable, Equatable, Sendable {
    var agents: [AgentNodeDto]
}

nonisolated extension MetaAgentsDto {
    init(from d: Decoder) throws { agents = try d.container(keyedBy: AnyKey.self).val("agents", []) }
}

/// C45 `GetMetaHud` / `MetaHudChanged`: the Meta root's HUD. `surface` is the raw C34 wire surface (kept as JSON like `TurnDto.a2ui`);
/// `turnId` is the hosting turn.
nonisolated struct MetaHudDto: Decodable, Equatable, Sendable {
    var turnId: String
    var surface: JSONValue
    var revision: Int { surface["revision"]?.int ?? 0 }
}

/// status: Draft | Building | Completed | Stale (unknown renders raw); `archivedUtc` set = archived.
nonisolated struct PlanDto: Decodable, Equatable, Sendable, Identifiable {
    var id: Int
    var title: String, status: String, updatedUtc: String
    var archivedUtc: String?, buildAgentId: String?
}

nonisolated extension PlanDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); title = c.val("title", ""); status = try c.req("status"); updatedUtc = try c.req("updatedUtc")
        archivedUtc = c.opt("archivedUtc"); buildAgentId = c.opt("buildAgentId")
    }
}

/// `GetPlan`: the plan row plus its markdown body.
nonisolated struct PlanDetailDto: Decodable, Equatable, Sendable {
    var plan: PlanDto
    var markdown: String
}

nonisolated extension PlanDetailDto {
    init(from d: Decoder) throws {
        plan = try PlanDto(from: d); markdown = try d.container(keyedBy: AnyKey.self).val("markdown", "")
    }
}

/// C40 summary (no body).
nonisolated struct ScratchFileSummaryDto: Decodable, Equatable, Sendable, Identifiable {
    var id: Int
    var title: String, updatedUtc: String
    var chars: Int
}

nonisolated extension ScratchFileSummaryDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); title = c.val("title", ""); updatedUtc = try c.req("updatedUtc"); chars = c.val("chars", 0)
    }
}

/// C41 `GetSessionTodos` item; `status` is the todo status name (Pending, Ongoing, Complete).
nonisolated struct SessionTodoDto: Decodable, Equatable, Sendable {
    var taskCode: String, displayName: String, status: String
    var comments: [String]
    var updatedUtc: String
}

nonisolated extension SessionTodoDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        taskCode = try c.req("taskCode"); displayName = c.val("displayName", ""); status = try c.req("status")
        comments = c.val("comments", []); updatedUtc = try c.req("updatedUtc")
    }
}

// MARK: Files (C29-C31)

nonisolated struct ScratchFileDto: Decodable, Equatable, Sendable {
    var id: Int
    var title: String, markdown: String
    var updatedUtc: String?
}

nonisolated extension ScratchFileDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = try c.req("id"); title = c.val("title", ""); markdown = c.val("markdown", ""); updatedUtc = c.opt("updatedUtc")
    }
}

/// C30 `GetWorkFile`. `kind` is zip, audio, video, pdf, image, binary, markdown, text or tooLarge (unknown renders the info card).
nonisolated struct WorkFileDto: Decodable, Equatable, Sendable {
    var relativePath: String, fileName: String, kind: String
    var contentType: String?
    var size: Int
    var modifiedUtc: String?, text: String?
    var textTruncated: Bool
    var lineCount: Int?
    var mediaToken: String?, etag: String?
    var width: Int?, height: Int?
}

nonisolated extension WorkFileDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        relativePath = try c.req("relativePath"); fileName = c.val("fileName", ""); kind = c.val("kind", "")
        contentType = c.opt("contentType"); size = c.val("size", 0); modifiedUtc = c.opt("modifiedUtc"); text = c.opt("text")
        textTruncated = c.val("textTruncated", false); lineCount = c.opt("lineCount"); mediaToken = c.opt("mediaToken")
        etag = c.opt("etag"); width = c.opt("width"); height = c.opt("height")
    }
}

/// C31 `ListWorkDirectoryEntries`; `relativePath` is "" for the work root, whose `parent` is nil.
nonisolated struct WorkDirectoryListingDto: Decodable, Equatable, Sendable {
    var relativePath: String
    var parent: String?
    var entries: [WorkDirectoryEntryDto]
    var truncated: Bool
}

nonisolated extension WorkDirectoryListingDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        relativePath = c.val("relativePath", ""); parent = c.opt("parent"); entries = c.val("entries", []); truncated = c.val("truncated", false)
    }
}

nonisolated struct WorkDirectoryEntryDto: Decodable, Equatable, Sendable {
    var name: String, relativePath: String
    var isDirectory: Bool
    var size: Int?
    var modifiedUtc: String?
}

nonisolated extension WorkDirectoryEntryDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        name = try c.req("name"); relativePath = try c.req("relativePath"); isDirectory = c.val("isDirectory", false)
        size = c.opt("size"); modifiedUtc = c.opt("modifiedUtc")
    }
}

// MARK: Model switching and images (C23, C24)

nonisolated struct ModelOptionDto: Decodable, Equatable, Sendable {
    var slug: String, label: String
    var efforts: [String]
    var defaultEffort: String?
}

nonisolated extension ModelOptionDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        slug = try c.req("slug"); label = try c.req("label"); efforts = c.val("efforts", []); defaultEffort = c.opt("defaultEffort")
    }
}

nonisolated struct CurrentModelDto: Decodable, Equatable, Sendable {
    var slug: String, label: String
    var efforts: [String]
    var defaultEffort: String?, effort: String?
}

nonisolated extension CurrentModelDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        slug = try c.req("slug"); label = try c.req("label"); efforts = c.val("efforts", [])
        defaultEffort = c.opt("defaultEffort"); effort = c.opt("effort")
    }
}

/// Result of `GetSessionModel` and `SetSessionModel`.
nonisolated struct SessionModelDto: Decodable, Equatable, Sendable {
    var current: CurrentModelDto
    var models: [ModelOptionDto]
}

nonisolated extension SessionModelDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        current = try c.req("current"); models = c.val("models", [])
    }
}

/// One image of `SendPromptWithImages` (JPEG bytes, base64). A nil `fileName` is omitted.
nonisolated struct ImageUploadDto: Codable, Equatable, Sendable {
    var fileName: String?
    var dataBase64: String
}

// MARK: Share uploads (C33)

/// `201` body of `POST /api/remote/uploads`.
nonisolated struct UploadDto: Decodable, Equatable, Sendable {
    var uploadId: String
    var fileName: String
    var size: Int
}

nonisolated extension UploadDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        uploadId = try c.req("uploadId"); fileName = c.val("fileName", ""); size = c.val("size", 0)
    }
}

// MARK: A2UI (C35-C37)

nonisolated struct A2uiActionResult: Decodable, Equatable, Sendable {
    var ok: Bool
}

nonisolated extension A2uiActionResult {
    init(from d: Decoder) throws { ok = try d.container(keyedBy: AnyKey.self).val("ok", false) }
}

/// C36 `GetPipelineCard`. `run` and jobs are typed; unknown fields ignored.
nonisolated struct PipelineCardDto: Decodable, Equatable, Sendable {
    var message: String?
    var groups: [PipelineGroupDto]
    var isActive: Bool
}

nonisolated extension PipelineCardDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        message = c.opt("message"); groups = c.val("groups", []); isActive = c.val("isActive", false)
    }
}

nonisolated struct PipelineGroupDto: Decodable, Equatable, Sendable {
    var run: PipelineRunDto?
    var jobs: [PipelineJobDto]
    var hiddenJobs: Int
}

nonisolated extension PipelineGroupDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        run = c.opt("run"); jobs = c.val("jobs", []); hiddenJobs = c.val("hiddenJobs", 0)
    }
}

nonisolated struct PipelineRunDto: Decodable, Equatable, Sendable {
    var runId: Int
    var header: String, title: String, meta: String, stateLabel: String, stateClass: String
    var isRunning: Bool, isActive: Bool
    var openFunc: String?
}

nonisolated extension PipelineRunDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        runId = c.val("runId", 0); header = c.val("header", ""); title = c.val("title", ""); meta = c.val("meta", "")
        stateLabel = c.val("stateLabel", ""); stateClass = c.val("stateClass", "neutral")
        isRunning = c.val("isRunning", false); isActive = c.val("isActive", false); openFunc = c.opt("openFunc")
    }
}

nonisolated struct PipelineJobDto: Decodable, Equatable, Sendable {
    var id: Int
    var name: String, stateLabel: String, stateClass: String
    var isRunning: Bool, isActive: Bool
    var duration: String?, openFunc: String?, message: String?
}

nonisolated extension PipelineJobDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        id = c.val("id", 0); name = c.val("name", ""); stateLabel = c.val("stateLabel", ""); stateClass = c.val("stateClass", "neutral")
        isRunning = c.val("isRunning", false); isActive = c.val("isActive", false)
        duration = c.opt("duration"); openFunc = c.opt("openFunc"); message = c.opt("message")
    }
}

/// C37: the `@media` decoration the server adds to Image / ImageGallery / AudioPlayer / LocalVideo components.
nonisolated struct A2uiMediaDto: Decodable, Equatable, Sendable {
    var token: String, contentType: String
    var size: Int
    var kind: String
    var etag: String?
    var width: Int?, height: Int?
}

nonisolated extension A2uiMediaDto {
    init(from d: Decoder) throws {
        let c = try d.container(keyedBy: AnyKey.self)
        token = try c.req("token"); contentType = c.val("contentType", ""); size = c.val("size", 0); kind = c.val("kind", "")
        etag = c.opt("etag"); width = c.opt("width"); height = c.opt("height")
    }
}
