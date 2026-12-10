import SwiftUI
import UIKit

/// A QuestionSlot's target, from the surface's `embeddedQuestions` (C34): the open/answered question, or one the server says is withdrawn.
nonisolated enum A2uiEmbeddedQuestion: Equatable, Sendable {
    case present(QuestionDto)
    case withdrawn
}

/// Everything a surface needs from the screen that hosts it (port of Android `A2uiContext`). Built by `ConversationModel.a2uiContext`
/// per surface; renderers read it through `A2uiNode.ctx` and never reach for a model or the hub themselves. Every hook has a safe
/// no-op default, so a test builds `A2uiContext(...)` with only what it checks, or uses `.inert` / `.preview`.
///
/// - `questionBound`: the surface answers a still-open question (C34 `questionId`) the phone may answer through C35. False: Buttons
///   are disabled with the `a2ui_not_bound` note (S6.k4).
/// - `answered`: the bound question was answered (here or on the desktop): inputs and Buttons are read-only.
/// - `busy`: an action of this surface is in flight. `error`: host error text of the last action (shown in the S6.k2 strip).
/// - `onAction`: C35, a question-bound Button/Pressable was tapped (source component id + a copy of the local data model). nil = no actions.
/// - `onFunc`: a built-in func key (`open_plan:7`, `open_url:https://...`); the host routes it through `FuncRouter` only.
/// - `onAnswer`: an embedded QuestionSlot's Submit (the existing `AnswerQuestion` path); `questionCard` reuses the feed's card models.
/// - `loadImage`: the PC's 1080 px rendition of a `@media`-decorated work-dir path (C37; phone cache first, one token refresh on
///   404); nil = failed. `mediaPlayer`: the S13 streamed audio/video player for such a path (nil = no player: show the info card).
/// - `listDirectory`: C31 for DirectoryView. `pipelineCard`: C36 for a PipelineRun component id of this turn.
/// - `agents`: the Meta root's C21 agent tree (SubagentTasks); `onOpenAgent` opens an agent's log by node id.
/// - `live`: the surface just arrived: nodes fade in once (not under Reduce Motion). False = static.
struct A2uiContext {
    var questionBound = false
    var answered = false
    var busy = false
    var error: String? = nil
    var onAction: (@MainActor (_ sourceComponentId: String, _ localModel: JSONValue) -> Void)? = nil
    var onFunc: @MainActor (String) -> Void = { _ in }
    var onAnswer: @MainActor (_ questionId: String, _ selected: [String], _ customText: String?) -> Void = { _, _, _ in }
    var submittingQuestions: Set<String> = []
    var errorQuestions: Set<String> = []
    var questionCard: (@MainActor (QuestionDto) -> QuestionCardModel)? = nil
    var loadImage: @MainActor (_ relativePath: String, _ media: A2uiMediaDto) async -> UIImage? = { _, _ in nil }
    var mediaPlayer: (@MainActor (_ relativePath: String, _ media: A2uiMediaDto) -> AnyView)? = nil
    var listDirectory: @MainActor (_ relativePath: String) async throws -> WorkDirectoryListingDto = { _ in throw HubError.closed }
    var pipelineCard: @MainActor (_ componentId: String) async throws -> PipelineCardDto = { _ in throw HubError.closed }
    var agents: [AgentNodeDto] = []
    var onOpenAgent: @MainActor (_ agentId: String) -> Void = { _ in }
    var workDirectoryId: String? = nil
    var live = false

    /// Nothing wired: static, read-only, actions unavailable.
    static let inert = A2uiContext()
    /// A question-bound surface whose actions are accepted and dropped.
    static let preview = A2uiContext(questionBound: true, onAction: { _, _ in })
}
