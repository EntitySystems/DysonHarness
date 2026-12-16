import Foundation

nonisolated enum AttentionKind: Equatable, Sendable { case question, runDone, agentBlocked, agentFailed, agentDone, planBuilt }

/// One attention notification to post. `key` is the stable identity (replaces the same notification); `sessionId` /
/// `workDirId` are what a tap opens (either may be nil); `arg` fills the `{1}` of the string: the agent number or plan title,
/// or nil when the notifier fills in the session title.
nonisolated struct NotificationSpec: Equatable, Sendable {
    var kind: AttentionKind
    var key: String
    var sessionId: String?
    var workDirId: String?
    var arg: String? = nil
}

/// What the rules remember between events. `agents` / `plans` hold the last snapshot per Meta root / work directory; a
/// missing key means "no baseline yet", so the first snapshot after each connect only records and never notifies.
nonisolated struct AttentionMemory: Equatable, Sendable {
    /// Oldest first, at most `AttentionRules.maxSeen`.
    var seenQuestions: [String] = []
    var busy: [String: Bool] = [:]
    var agents: [String: [String: String]] = [:]
    var plans: [String: [Int: String]] = [:]

    /// A (re)connect: the next snapshots are baselines again. Question dedup and busy flags survive.
    func rebaseline() -> AttentionMemory {
        var m = self
        m.agents = [:]
        m.plans = [:]
        return m
    }
}

nonisolated struct AttentionResult: Equatable, Sendable {
    var specs: [NotificationSpec]
    var memory: AttentionMemory
}

/// Port of Android `AttentionRules` (plan 443 B4, plan 479 F37).
nonisolated enum AttentionRules {
    // ponytail: the dedup list is trimmed to the newest entries; a question older than that could notify again (needs 200 newer ones first).
    static let maxSeen = 200

    /// Pure: the notifications `event` causes and the new memory. The memory always advances; specs are returned only while
    /// not `visible` and `settings.notifyAttention` is on. `revoked` posts nothing (S8 handles it).
    static func decide(_ event: HubEvent, memory: AttentionMemory, visible: Bool, settings: AppSettings) -> AttentionResult {
        var specs: [NotificationSpec] = []
        var next = memory
        switch event {
        case .turnUpserted(let sessionId, let turn):
            if let q = turn.question, q.answer == nil, !memory.seenQuestions.contains(q.id) {
                specs.append(NotificationSpec(kind: .question, key: sessionId, sessionId: sessionId, workDirId: nil))
                next.seenQuestions.append(q.id)
                if next.seenQuestions.count > maxSeen { next.seenQuestions.removeFirst(next.seenQuestions.count - maxSeen) }
            }
        case .sessionStatus(let sessionId, let status):
            if memory.busy[sessionId] == true && !status.isBusy {
                specs.append(NotificationSpec(kind: .runDone, key: sessionId, sessionId: sessionId, workDirId: nil))
            }
            next.busy[sessionId] = status.isBusy
        case .metaAgentsChanged(let sessionId, let dto):
            // Direct children of the Meta root only (nested workers are the panel's business).
            if let before = memory.agents[sessionId] {
                for a in dto.agents where before[a.id] == "Active" {
                    let kind: AttentionKind? = switch a.status {
                    case "Blocked": .agentBlocked
                    case "Failed": .agentFailed
                    case "Completed": .agentDone
                    default: nil
                    }
                    if let kind {
                        specs.append(NotificationSpec(kind: kind, key: "agent:\(a.id)", sessionId: sessionId, workDirId: nil, arg: String(a.subagentId)))
                    }
                }
            }
            next.agents[sessionId] = Dictionary(dto.agents.map { ($0.id, $0.status) }, uniquingKeysWith: { _, last in last })
        case .plansChanged(let workDirectoryId, let plans):
            if let before = memory.plans[workDirectoryId] {
                for p in plans where before[p.id] == "Building" && p.status == "Completed" {
                    specs.append(NotificationSpec(kind: .planBuilt, key: "plan:\(p.id)", sessionId: nil, workDirId: workDirectoryId, arg: p.title))
                }
            }
            next.plans[workDirectoryId] = Dictionary(plans.map { ($0.id, $0.status) }, uniquingKeysWith: { _, last in last })
        case .revoked, .metaHudChanged, .desktopActive: // a HUD update never notifies (plan 522: no chime)
            break
        }
        return AttentionResult(specs: visible || !settings.notifyAttention ? [] : specs, memory: next)
    }
}
