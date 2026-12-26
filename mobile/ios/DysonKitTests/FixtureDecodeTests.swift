import Foundation
import Testing
@testable import DysonKit

/// Every non-`a2ui-*` fixture in mobile/contract-fixtures/v1 decodes into its DTO (the A2UI catalog fixtures are Part 5/6).
struct FixtureDecodeTests {
    private typealias Check = @Sendable (Data) throws -> Void

    private static func one<T: Decodable>(_: T.Type) -> Check { { _ = try JSONDecoder().decode(T.self, from: $0) } }

    /// Hub event / argument arrays: `[String, B]`.
    private static func idAnd<B: Decodable>(_: B.Type) -> Check {
        { data in
            let a = try JSONDecoder().decode([JSONValue].self, from: data)
            guard a.count == 2 else { throw DecodingError.dataCorrupted(.init(codingPath: [], debugDescription: "expected 2 args")) }
            _ = try a[0].decoded(String.self)
            _ = try a[1].decoded(B.self)
        }
    }

    /// `{ cases: [...] }` message fixtures: every case has a string `message`.
    private static let messageCases: Check = { data in
        let v = try JSONDecoder().decode(JSONValue.self, from: data)
        let cases = try #require(v["cases"]?.array)
        for c in cases { _ = try #require(c["message"]?.string) }
    }

    private static let checks: [String: Check] = [
        "auth-poll-accepted": one(AuthPoll.self), "auth-poll-denied": one(AuthPoll.self),
        "auth-poll-expired": one(AuthPoll.self), "auth-poll-pending": one(AuthPoll.self),
        "auth-request-body": one(AuthRequestBody.self), "auth-request-body-desktop": one(AuthRequestBody.self),
        "auth-request-created": one(AuthRequestCreated.self),
        "hub-conversation-a2ui": one(ConversationDto.self), "hub-conversation-meta": one(ConversationDto.self),
        "hub-conversation-minimal": one(ConversationDto.self), "hub-conversation-page": one(ConversationDto.self),
        "hub-conversation-tool-calls": one(ConversationDto.self), "hub-event-desktop-active": one([Bool].self),
        "hub-event-meta-agents-changed": idAnd(MetaAgentsDto.self), "hub-event-meta-hud-changed": idAnd(MetaHudDto.self),
        "hub-meta-hud": one(MetaHudDto.self), "hub-event-plans-changed": idAnd([PlanDto].self),
        "hub-event-scratch-changed": idAnd([ScratchFileSummaryDto].self), "hub-event-session-status": idAnd(SessionStatusDto.self),
        "hub-event-turn-upserted": idAnd(TurnDto.self), "hub-event-turn-upserted-a2ui": idAnd(TurnDto.self),
        "hub-event-turn-upserted-a2ui-deleted": idAnd(TurnDto.self), "hub-event-turn-upserted-a2ui-question": { data in
            let v = try JSONDecoder().decode(JSONValue.self, from: data)
            // Either `[sessionId, TurnDto]` or a list of such pairs; every TurnDto inside must decode.
            let pairs = v.array?.first?.array != nil ? try #require(v.array) : [v]
            for p in pairs { _ = try #require(p.array)[1].decoded(TurnDto.self) }
        },
        "hub-event-turn-upserted-actions": idAnd(TurnDto.self), "hub-event-turn-upserted-tool-calls": idAnd(TurnDto.self),
        "hub-event-turn-upserted-question-card": idAnd(TurnDto.self), "hub-event-turn-upserted-question-card-answered": idAnd(TurnDto.self),
        "hub-meta-agents": one(MetaAgentsDto.self), "hub-pending-questions": one([PendingQuestionDto].self),
        "hub-pipeline-card": one(PipelineCardDto.self), "hub-plan": one(PlanDetailDto.self), "hub-plans": one([PlanDto].self),
        "hub-scratch-file": one(ScratchFileDto.self), "hub-scratch-files": one([ScratchFileSummaryDto].self),
        "hub-send-prompt-images-args": { data in
            let a = try JSONDecoder().decode([JSONValue].self, from: data)
            #expect(a.count == 4)
            _ = try a[3].decoded([ImageUploadDto].self)
        },
        "hub-send-prompt-result": one(SendPromptResult.self), "hub-send-prompt-result-queued": one(SendPromptResult.self),
        "hub-server-info": one(ServerInfo.self), "hub-session-model": one(SessionModelDto.self),
        "hub-session-status": one(SessionStatusDto.self), "hub-session-todos": one([SessionTodoDto].self),
        "hub-sessions": one([SessionDto].self), "hub-stop-agent-args": one([String].self),
        "hub-submit-a2ui-action-args": { data in
            let a = try JSONDecoder().decode([JSONValue].self, from: data)
            #expect(a.count == 5)
            #expect(a[4].object != nil)
        },
        "hub-tool-call": one(ToolCallDetailDto.self), "hub-work-directories": one([WorkDirectoryDto].self),
        "hub-work-directory-entries": one(WorkDirectoryListingDto.self),
        "hub-work-file-binary": one(WorkFileDto.self), "hub-work-file-image": one(WorkFileDto.self),
        "hub-work-file-text": one(WorkFileDto.self), "hub-work-file-unplayable": one(WorkFileDto.self),
        "hub-work-file-video": one(WorkFileDto.self),
        "info": one(InfoDto.self), "me": one(MeDto.self),
        "plan-build-message": messageCases, "plan-comment-message": messageCases, "session-comment-message": messageCases,
        "problem-bad-request": one(ProblemDetails.self), "problem-invalid-token": one(ProblemDetails.self),
        "problem-rate-limited": one(ProblemDetails.self), "problem-revoked": one(ProblemDetails.self),
        "problem-server-error": one(ProblemDetails.self), "problem-too-many-pending": one(ProblemDetails.self),
        "txt-records": one(JSONValue.self),
    ]

    @Test func everyNonA2uiFixtureHasADecoder() {
        let files = Set(TestFixtures.allNames().filter { !$0.hasPrefix("a2ui-") })
        #expect(files.subtracting(Self.checks.keys).sorted() == [])
        #expect(Set(Self.checks.keys).subtracting(files).sorted() == [])
    }

    @Test func everyFixtureDecodes() throws {
        for (name, check) in Self.checks.sorted(by: { $0.key < $1.key }) {
            do { try check(TestFixtures.data(name)) } catch { Issue.record("\(name): \(error)") }
        }
    }

    @Test func a2uiFixturesAreValidJson() throws {
        for name in TestFixtures.allNames() where name.hasPrefix("a2ui-") {
            _ = try TestFixtures.decode(JSONValue.self, name)
        }
    }

    @Test func omittedNullsDecodeAsNilAndDefaults() throws {
        let page: ConversationDto = try TestFixtures.decode("hub-conversation-minimal")
        let t = try #require(page.turns.first)
        #expect(t.instruction == nil && t.assistantText == nil && t.completedUtc == nil && t.question == nil)
        #expect(t.toolCallCount == 0 && t.imageCount == 0 && t.comments.isEmpty && t.actions.isEmpty && t.a2ui == nil)
        #expect(!page.hasMore)
        let sessions: [SessionDto] = try TestFixtures.decode("hub-sessions")
        #expect(sessions[2].title == nil)
        #expect(sessions[0].queuedCount == 2 && sessions[1].isMetaAgent)
    }

    @Test func unknownFieldsAndKindsAreIgnored() throws {
        let page: ConversationDto = try TestFixtures.decode("hub-conversation-page")
        #expect(page.hasMore)
        #expect(page.turns[0].kind == "SomeFutureKind")
        let q = try #require(page.turns[1].question)
        #expect(q.multiSelect && q.answer?.selected == ["Android", "iOS"] && q.answer?.customText == "and a quick smoke on macOS")
        let actions = try TestFixtures.decode([JSONValue].self, "hub-event-turn-upserted-actions")[1].decoded(TurnDto.self).actions
        #expect(actions.count == 8)
        #expect(actions[0].isPhone && !actions[5].isPhone && !actions[7].isPhone) // unknown runsOn "watch" is pc
        let calls: ConversationDto = try TestFixtures.decode("hub-conversation-tool-calls")
        #expect(calls.turns[0].toolCallCount == 312 && calls.turns[0].toolCalls.count == 1)
        #expect(calls.turns.flatMap(\.toolCalls).contains { $0.status == "Paused" })
    }

    @Test func a2uiSurfaceIsKeptAsRawJson() throws {
        let turn = try TestFixtures.decode([JSONValue].self, "hub-event-turn-upserted-a2ui")[1].decoded(TurnDto.self)
        let surface = try #require(turn.a2ui)
        #expect(surface["components"]?.array?.isEmpty == false)
        let deleted = try TestFixtures.decode([JSONValue].self, "hub-event-turn-upserted-a2ui-deleted")[1].decoded(TurnDto.self)
        #expect(deleted.a2ui == nil)
    }

    @Test func sevenDigitFractionalDatesParse() throws {
        let plain = try #require(DysonDate.parse("2026-12-06T10:05:31Z"))
        let seven = try #require(DysonDate.parse("2026-12-06T10:05:31.2200000Z"))
        let three = try #require(DysonDate.parse("2026-12-06T10:05:31.220Z"))
        let one = try #require(DysonDate.parse("2026-12-06T10:05:31.5Z"))
        #expect(abs(seven.timeIntervalSince(plain) - 0.22) < 1e-6)
        #expect(abs(three.timeIntervalSince(plain) - 0.22) < 1e-6)
        #expect(abs(one.timeIntervalSince(plain) - 0.5) < 1e-6)
        #expect(DysonDate.parse("garbage") == nil && DysonDate.parse(nil) == nil)
        let plans: [PlanDto] = try TestFixtures.decode("hub-plans")
        #expect(DysonDate.parse(plans[0].updatedUtc) != nil && plans[4].archivedUtc != nil && plans[0].buildAgentId != nil)
    }

    @Test func metaAgentsTreeAndPlanDetail() throws {
        let agents: MetaAgentsDto = try TestFixtures.decode("hub-meta-agents")
        #expect(agents.agents.map(\.subagentId).first == 3)
        #expect(agents.agents[0].children.count == 2 && agents.agents[0].todoDone == 2)
        #expect(agents.agents[1].modelLabel == nil)
        let plan: PlanDetailDto = try TestFixtures.decode("hub-plan")
        #expect(plan.plan.id == 14 && plan.markdown.hasPrefix("# Plan A"))
    }

    @Test @MainActor func metaHudKeepsTheSurfaceAsRawJson() throws {
        let hud: MetaHudDto = try TestFixtures.decode("hub-meta-hud")
        #expect(hud.turnId == "c3d4e5f6-a7b8-4c9d-8e0f-1a2b3c4d5e6f" && hud.revision == 3)
        #expect(hud.surface["surfaceId"]?.string == "meta_hud_surface" && hud.surface["components"]?.array?.count == 4)
        let pushed = try TestFixtures.decode([JSONValue].self, "hub-event-meta-hud-changed")
        let e = RemoteRepository.event(target: "MetaHudChanged", arguments: pushed)
        #expect(e == .metaHudChanged(sessionId: "d4e5f6a7-b8c9-4d0e-9f1a-2b3c4d5e6f70", hud: hud))
        #expect(RemoteRepository.event(target: "MetaHudChanged", arguments: [.string("s"), .null]) == .metaHudChanged(sessionId: "s", hud: nil))
        #expect(RemoteRepository.event(target: "MetaHudChanged", arguments: [.string("s"), .int(1)]) == nil)
    }

    @Test func desktopActiveParsesABoolAndDropsMalformed() throws {
        let pushed = try TestFixtures.decode([JSONValue].self, "hub-event-desktop-active")
        #expect(RemoteRepository.event(target: "DesktopActive", arguments: pushed) == .desktopActive(true))
        #expect(RemoteRepository.event(target: "DesktopActive", arguments: [.bool(false)]) == .desktopActive(false))
        #expect(RemoteRepository.event(target: "DesktopActive", arguments: []) == nil)
        #expect(RemoteRepository.event(target: "DesktopActive", arguments: [.string("true")]) == nil)
        #expect(RemoteRepository.event(target: "DesktopActive", arguments: [.null]) == nil)
    }

    @Test func authBodyEncodesPlatformIos() throws {
        let body = AuthRequestBody(deviceName: "iPhone", appVersion: "0.1.0")
        let v = try JSONValue(encoding: body)
        #expect(v["platform"]?.string == "ios" && v["deviceName"]?.string == "iPhone" && v["appVersion"]?.string == "0.1.0")
    }
}
