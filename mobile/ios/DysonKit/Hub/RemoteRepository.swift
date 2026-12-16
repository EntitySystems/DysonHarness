import Foundation

/// Typed hub calls for the connected host and the router for server pushes. Built by `ConnectionSupervisor` per connection
/// (`supervisor.repository`, non-nil only while connected). Part 2+ add their calls through `call`.
final class RemoteRepository {
    typealias Invoke = @Sendable (String, [JSONValue]) async throws -> JSONValue?

    let hostId: String
    private let bus: AppEventBus
    private let invoke: Invoke
    private let onRevoked: @MainActor () -> Void

    init(hostId: String, bus: AppEventBus, invoke: @escaping Invoke, onRevoked: @escaping @MainActor () -> Void = {}) {
        self.hostId = hostId
        self.bus = bus
        self.invoke = invoke
        self.onRevoked = onRevoked
    }

    /// A repository over a live client.
    convenience init(hostId: String, bus: AppEventBus, client: HubClient, onRevoked: @escaping @MainActor () -> Void) {
        self.init(hostId: hostId, bus: bus, invoke: { try await client.invokeRaw($0, $1) }, onRevoked: onRevoked)
    }

    /// One positional-argument call decoded into `T`; throws `HubError`.
    func call<T: Decodable & Sendable>(_ target: String, _ arguments: [JSONValue] = []) async throws -> T {
        guard let value = try await invoke(target, arguments) else { throw HubError.decoding }
        do { return try value.decoded(T.self) } catch { throw HubError.decoding }
    }

    func getServerInfo() async throws -> ServerInfo { try await call("GetServerInfo") }

    func listWorkDirectories() async throws -> [WorkDirectoryDto] { try await call("ListWorkDirectories") }

    /// A void call (`Subscribe`, `CancelPrompt`...): the server answers with a completion without a result.
    func callVoid(_ target: String, _ arguments: [JSONValue] = []) async throws { _ = try await invoke(target, arguments) }

    // MARK: Sessions and conversation (C11-C13, C23-C25). Every argument is sent positionally, nil as an explicit null.

    func listSessions(_ workDirectoryId: String) async throws -> [SessionDto] {
        try await call("ListSessions", [.string(workDirectoryId)])
    }

    /// C25: find-or-create the Meta root of a work directory.
    func openMetaSession(_ workDirectoryId: String) async throws -> SessionDto {
        try await call("OpenMetaSession", [.string(workDirectoryId)])
    }

    func getConversation(
        _ sessionId: String, beforeTurnId: String? = nil, sinceTurnId: String? = nil, limit: Int? = nil
    ) async throws -> ConversationDto {
        try await call("GetConversation", [
            .string(sessionId), JSONValue.string(beforeTurnId), JSONValue.string(sinceTurnId), limit.map { .int(Int64($0)) } ?? .null,
        ])
    }

    // Subscribe / Unsubscribe are refcounted per session by owner: a closing screen's late Unsubscribe must not cancel the
    // subscription a new screen of the same session just made (the server keeps one flag per connection).
    private var subscribers: [String: Set<ObjectIdentifier>] = [:] // main actor only (the type's default isolation)

    /// Always sent (idempotent on the server).
    func subscribe(_ sessionId: String, owner: AnyObject? = nil) async throws {
        subscribers[sessionId, default: []].insert(ObjectIdentifier(owner ?? self))
        try await callVoid("Subscribe", [.string(sessionId)])
    }

    /// Only the last owner's Unsubscribe reaches the server.
    func unsubscribe(_ sessionId: String, owner: AnyObject? = nil) async throws {
        subscribers[sessionId]?.remove(ObjectIdentifier(owner ?? self))
        if subscribers[sessionId]?.isEmpty == false { return }
        subscribers[sessionId] = nil
        try await callVoid("Unsubscribe", [.string(sessionId)])
    }

    func sendPrompt(_ sessionId: String, text: String, clientMessageId: String?) async throws -> SendPromptResult {
        try await call("SendPrompt", [.string(sessionId), .string(text), JSONValue.string(clientMessageId)])
    }

    /// C23: `[sessionId, text|null, clientMessageId|null, [{ fileName?, dataBase64 }]]` (a nil `fileName` is omitted).
    func sendPromptWithImages(
        _ sessionId: String, text: String?, clientMessageId: String?, images: [ImageUploadDto]
    ) async throws -> SendPromptResult {
        let list: [JSONValue]
        do { list = try images.map { try JSONValue(encoding: $0) } } catch { throw HubError.decoding }
        return try await call("SendPromptWithImages", [
            .string(sessionId), JSONValue.string(text), JSONValue.string(clientMessageId), .array(list),
        ])
    }

    /// C33: `[sessionId, text|null, clientMessageId|null, [uploadId]]` (uploads staged with `POST /api/remote/uploads`).
    func sendPromptWithUploads(
        _ sessionId: String, text: String?, clientMessageId: String?, uploadIds: [String]
    ) async throws -> SendPromptResult {
        try await call("SendPromptWithUploads", [
            .string(sessionId), JSONValue.string(text), JSONValue.string(clientMessageId), .array(uploadIds.map { JSONValue.string($0) }),
        ])
    }

    func cancelPrompt(_ sessionId: String) async throws { try await callVoid("CancelPrompt", [.string(sessionId)]) }

    func answerQuestion(_ sessionId: String, questionId: String, selected: [String], customText: String?) async throws {
        try await callVoid("AnswerQuestion", [
            .string(sessionId), .string(questionId), .array(selected.map { JSONValue.string($0) }), JSONValue.string(customText),
        ])
    }

    /// C24. A `model_switch_unsupported` HubException (or an old server without the method) throws `HubError.server`.
    func getSessionModel(_ sessionId: String) async throws -> SessionModelDto {
        try await call("GetSessionModel", [.string(sessionId)])
    }

    func setSessionModel(_ sessionId: String, slug: String, effort: String?) async throws -> SessionModelDto {
        try await call("SetSessionModel", [.string(sessionId), .string(slug), JSONValue.string(effort)])
    }

    // MARK: Files (C29-C31, plan 476). Errors such as `file_not_found` arrive as `HubError.server`.

    func getWorkFile(_ workDirectoryId: String, relativePath: String) async throws -> WorkFileDto {
        try await call("GetWorkFile", [.string(workDirectoryId), .string(relativePath)])
    }

    func listWorkDirectoryEntries(_ workDirectoryId: String, relativePath: String) async throws -> WorkDirectoryListingDto {
        try await call("ListWorkDirectoryEntries", [.string(workDirectoryId), .string(relativePath)])
    }

    func getScratchFile(_ workDirectoryId: String, scratchId: Int) async throws -> ScratchFileDto {
        try await call("GetScratchFile", [.string(workDirectoryId), .int(Int64(scratchId))])
    }

    // MARK: Meta panel and tool log (C21, C22, C27, C38)

    func listMetaAgents(_ sessionId: String) async throws -> MetaAgentsDto { try await call("ListMetaAgents", [.string(sessionId)]) }

    func listPlans(_ workDirectoryId: String) async throws -> [PlanDto] { try await call("ListPlans", [.string(workDirectoryId)]) }

    func getPlan(_ workDirectoryId: String, planId: Int) async throws -> PlanDetailDto {
        try await call("GetPlan", [.string(workDirectoryId), .int(Int64(planId))])
    }

    func listPendingQuestions(_ sessionId: String) async throws -> [PendingQuestionDto] {
        try await call("ListPendingQuestions", [.string(sessionId)])
    }

    func getToolCall(_ sessionId: String, turnId: String, callId: String) async throws -> ToolCallDetailDto {
        try await call("GetToolCall", [.string(sessionId), .string(turnId), .string(callId)])
    }

    /// C45: the Meta root's HUD; nil = none (a null result, or not a Meta root). An old server's missing method throws `HubError.server`.
    func getMetaHud(_ sessionId: String) async throws -> MetaHudDto? {
        guard let v = try await invoke("GetMetaHud", [.string(sessionId)]), v != .null else { return nil }
        do { return try v.decoded(MetaHudDto.self) } catch { throw HubError.decoding }
    }

    // MARK: A2UI (C35)

    /// C35: `[sessionId, turnId, surfaceId, sourceComponentId, localModel]`. Errors (`unknown_surface`, `not_question_bound`,
    /// `already answered`, `checks_failed: ...`, an old server's missing method) arrive as `HubError.server`.
    func submitA2uiAction(
        _ sessionId: String, turnId: String, surfaceId: String, sourceComponentId: String, localModel: JSONValue
    ) async throws -> A2uiActionResult {
        try await call("SubmitA2uiAction", [.string(sessionId), .string(turnId), .string(surfaceId), .string(sourceComponentId), localModel])
    }

    /// C36: `[sessionId, turnId, componentId]`, one PipelineRun snapshot (polled by the renderer while `isActive`).
    func getPipelineCard(_ sessionId: String, turnId: String, componentId: String) async throws -> PipelineCardDto {
        try await call("GetPipelineCard", [.string(sessionId), .string(turnId), .string(componentId)])
    }

    // MARK: Pushes

    /// Parses a push; nil for an unknown or malformed event (C39-C42 pushes included): those are dropped.
    static func event(target: String, arguments a: [JSONValue]) -> HubEvent? {
        func text(_ i: Int) -> String? { a.indices.contains(i) ? a[i].string : nil }
        func dto<T: Decodable>(_ i: Int, _ type: T.Type) -> T? { a.indices.contains(i) ? try? a[i].decoded(type) : nil }
        switch target {
        case "Revoked":
            return .revoked
        case "SessionStatus":
            guard let id = text(0), let s = dto(1, SessionStatusDto.self) else { return nil }
            return .sessionStatus(sessionId: id, status: s)
        case "TurnUpserted":
            guard let id = text(0), let t = dto(1, TurnDto.self) else { return nil }
            return .turnUpserted(sessionId: id, turn: t)
        case "MetaAgentsChanged":
            guard let id = text(0), let m = dto(1, MetaAgentsDto.self) else { return nil }
            return .metaAgentsChanged(sessionId: id, agents: m)
        case "PlansChanged":
            guard let id = text(0), let p = dto(1, [PlanDto].self) else { return nil }
            return .plansChanged(workDirectoryId: id, plans: p)
        case "MetaHudChanged":
            // A null (or missing) payload clears the HUD; a malformed one is dropped.
            guard let id = text(0) else { return nil }
            guard a.indices.contains(1), a[1] != .null else { return .metaHudChanged(sessionId: id, hud: nil) }
            guard let h = dto(1, MetaHudDto.self) else { return nil }
            return .metaHudChanged(sessionId: id, hud: h)
        case "DesktopActive":
            guard let active = a.first?.bool else { return nil }
            return .desktopActive(active)
        default:
            return nil
        }
    }

    /// Routes one push: `Revoked` first tells the supervisor (synchronously, before any later frame is looked at), then the host
    /// topic gets everything and the per-session / meta / plans topics get theirs.
    func route(target: String, arguments: [JSONValue]) {
        guard let e = Self.event(target: target, arguments: arguments) else { return }
        if case .revoked = e { onRevoked() }
        bus.publish(Topics.hub(hostId), e)
        switch e {
        case .turnUpserted(let id, _), .sessionStatus(let id, _):
            bus.publish(Topics.session(id), e)
        case .metaAgentsChanged(let id, let agents):
            bus.publish(Topics.metaAgents(id), .snapshot(sessionId: id, agents: agents))
        case .plansChanged(let id, let plans):
            bus.publish(Topics.plans(id), .snapshot(workDirectoryId: id, plans: plans))
        case .metaHudChanged(let id, let hud):
            bus.publish(Topics.metaHud(id), .changed(sessionId: id, hud: hud))
        case .revoked, .desktopActive:
            break
        }
    }

    /// For `-DysonFakeMode` and UI tests: a stateful scripted desktop (`FakeHub`), no socket. Its pushes go through `route`.
    static func fake(hostId: String = "fake", bus: AppEventBus, workDirectories: [WorkDirectoryDto] = []) -> RemoteRepository {
        let hub = FakeHub(hostId: hostId, workDirectories: workDirectories)
        let repository = RemoteRepository(hostId: hostId, bus: bus, invoke: { target, arguments in try await hub.handle(target, arguments) })
        hub.repository = repository
        return repository
    }
}

/// What the screens ask of a hub error.
nonisolated extension HubError {
    /// A desktop that predates the method (the contract `api` stays 1, so this is the version signal).
    var isMissingMethod: Bool {
        if case .server(let m) = self { m.localizedCaseInsensitiveContains("Method does not exist") } else { false }
    }
    var isModelSwitchUnsupported: Bool {
        if case .server(let m) = self { m.contains("model_switch_unsupported") } else { false }
    }
    /// C33: a staged upload id expired, was evicted or belongs to another device; the files must go up again.
    var isUploadNotFound: Bool {
        if case .server(let m) = self { m.contains("upload_not_found") } else { false }
    }
    /// `AnswerQuestion` lost the race against the desktop or another phone.
    var isAlreadyAnswered: Bool {
        if case .server(let m) = self { m.localizedCaseInsensitiveContains("already answered") } else { false }
    }
}
