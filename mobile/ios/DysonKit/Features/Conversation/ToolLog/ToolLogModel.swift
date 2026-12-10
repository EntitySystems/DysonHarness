import Foundation
import Observation

/// C27: what an expanded tool-call row shows below its preview.
enum ToolDetailState: Equatable, Sendable {
    case loading
    /// `prettyArgs` is `argumentsJson` pretty-printed (raw on a parse failure); `forStatus` is the row status it was fetched for.
    case loaded(ToolCallDetailDto, prettyArgs: String, forStatus: String)
    /// The fetch failed, or the server is too old for `GetToolCall`: keep showing the previews.
    case unavailable
}

nonisolated enum ToolCategory: Equatable, Sendable { case file, search, shell, web, agent, todo, other }

/// Pure helpers of the S6.d9 tool log (F43, C27).
nonisolated enum ToolLog {
    /// Category by tool name, for the row icon. ponytail: name heuristics; ceiling: a new tool family shows as Other until added here.
    static func category(_ name: String) -> ToolCategory {
        let n = name.lowercased()
        func has(_ s: String...) -> Bool { s.contains { n.contains($0) } }
        if has("search", "grep", "find") { return .search }
        if has("web", "fetch", "browser", "http") { return .web }
        if has("shell", "execute", "command") { return .shell }
        if n.contains("agent") { return .agent }
        if has("todo", "plan") { return .todo }
        if has("file", "read", "write", "edit", "director", "image") { return .file }
        return .other
    }

    /// `0.4 s`, `12 s`, `1 m 05 s`.
    static func formatDuration(ms: Int) -> String {
        let m = max(ms, 0)
        if m < 10_000 { return "\(m / 1000).\((m % 1000) / 100) s" }
        if m < 60_000 { return "\(m / 1000) s" }
        return String(format: "%ld m %02ld s", m / 60_000, (m / 1000) % 60)
    }

    /// Working: `now` minus the start; terminal: completed minus start; nil when a stamp is missing.
    static func durationMs(_ call: ToolCallDto, now: Date) -> Int? {
        guard let start = DysonDate.parse(call.startedUtc) else { return nil }
        if call.status == "Working" { return Int((now.timeIntervalSince(start) * 1000).rounded(.down)) }
        guard let end = DysonDate.parse(call.completedUtc) else { return nil }
        return Int((end.timeIntervalSince(start) * 1000).rounded(.down))
    }

    /// The status word; an unknown status renders raw, a blank one is empty.
    static func statusLabel(_ status: String) -> String {
        switch status {
        case "Queued": L("tool_status_queued")
        case "Working": L("tool_status_working")
        case "Completed": L("tool_status_completed")
        case "Failed": L("tool_status_failed")
        default: status
        }
    }

    /// Pretty-printed JSON (sorted keys, 2-space indent), or `text` unchanged when it does not parse.
    static func prettyPrintJson(_ text: String) -> String {
        guard let data = text.data(using: .utf8),
              let obj = try? JSONSerialization.jsonObject(with: data, options: [.fragmentsAllowed]),
              let out = try? JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys, .fragmentsAllowed, .withoutEscapingSlashes]),
              let s = String(data: out, encoding: .utf8) else { return text }
        return s
    }

    /// Key of a call in the expanded set and the detail map.
    static func key(_ turnId: String, _ callId: String) -> String { "\(turnId)/\(callId)" }
}

/// Expanded rows and their `GetToolCall` details of one conversation. A pushed turn that changes the status of an expanded row
/// whose detail was loaded for the old status refetches it. Old server or failure: `.unavailable` (previews stay).
@Observable @MainActor
final class ToolLogModel {
    private(set) var expandedCalls: Set<String> = []
    private(set) var details: [String: ToolDetailState] = [:]

    @ObservationIgnored private let sessionId: String
    @ObservationIgnored private let repository: @MainActor () -> RemoteRepository?
    @ObservationIgnored private let turns: @MainActor () -> [TurnDto]
    @ObservationIgnored private var fetching: Set<String> = []

    init(sessionId: String, repository: @escaping @MainActor () -> RemoteRepository?, turns: @escaping @MainActor () -> [TurnDto]) {
        self.sessionId = sessionId
        self.repository = repository
        self.turns = turns
    }

    func isExpanded(_ turnId: String, _ callId: String) -> Bool { expandedCalls.contains(ToolLog.key(turnId, callId)) }
    func detail(_ turnId: String, _ callId: String) -> ToolDetailState? { details[ToolLog.key(turnId, callId)] }

    private func call(_ turnId: String, _ callId: String) -> ToolCallDto? {
        turns().first { $0.id == turnId }?.toolCalls.first { $0.callId == callId }
    }

    /// Row tap. Returns the fetch task (tests await it); nil when nothing is fetched.
    @discardableResult
    func toggle(turnId: String, callId: String) -> Task<Void, Never>? {
        let key = ToolLog.key(turnId, callId)
        if expandedCalls.remove(key) != nil { return nil }
        expandedCalls.insert(key)
        // A redacted call has nothing to fetch: the row shows the tool_redacted note.
        let c = call(turnId, callId)
        if c?.redacted == true { return nil }
        switch details[key] {
        case nil, .unavailable?: return fetch(turnId, callId)
        case .loaded(_, _, let forStatus)? where forStatus != c?.status: return fetch(turnId, callId)
        default: return nil
        }
    }

    /// A pushed or resynced turn changed the status of an expanded call the detail was loaded for: fetch it again.
    @discardableResult
    func turnsChanged(_ changed: [TurnDto]) -> [Task<Void, Never>] {
        guard !expandedCalls.isEmpty else { return [] }
        var tasks: [Task<Void, Never>] = []
        for t in changed {
            for c in t.toolCalls {
                let key = ToolLog.key(t.id, c.callId)
                if expandedCalls.contains(key), case .loaded(_, _, let forStatus)? = details[key], forStatus != c.status,
                   let task = fetch(t.id, c.callId) { tasks.append(task) }
            }
        }
        return tasks
    }

    /// A status change during the call (a push the in-flight guard skipped) is caught by the re-check, so the detail ends up for
    /// the newest status.
    private func fetch(_ turnId: String, _ callId: String) -> Task<Void, Never>? {
        let key = ToolLog.key(turnId, callId)
        guard fetching.insert(key).inserted else { return nil }
        if case .loaded? = details[key] {} else { details[key] = .loading }
        return Task { [self] in
            defer { fetching.remove(key) }
            while !Task.isCancelled {
                let forStatus = call(turnId, callId)?.status
                guard let repo = repository(), let dto = try? await repo.getToolCall(sessionId, turnId: turnId, callId: callId) else {
                    // A failed refetch keeps the detail already shown; the next status change tries again.
                    if case .loaded? = details[key] {} else { details[key] = .unavailable }
                    return
                }
                details[key] = .loaded(dto, prettyArgs: ToolLog.prettyPrintJson(dto.argumentsJson), forStatus: forStatus ?? "")
                if !expandedCalls.contains(key) || call(turnId, callId)?.status == forStatus { return }
            }
        }
    }
}
