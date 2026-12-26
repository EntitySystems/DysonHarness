import Foundation

/// Why S8 is shown (LAYOUT S8.a / S8.b / S8.c).
nonisolated enum BlockReason: Hashable, Sendable {
    case revoked, identityChanged, updateApp, updateDesktop

    /// The S8 reason for a blocking connection state; nil for banner-only states.
    static func from(_ state: ConnState) -> BlockReason? {
        switch state {
        case .unauthorized: .revoked
        case .identityChanged: .identityChanged
        case .incompatible(let api): ApiCompatibility.check(serverApi: api) == .updateApp ? .updateApp : .updateDesktop
        default: nil
        }
    }

    /// The version gate for a host's api (F4); nil when compatible.
    static func gate(serverApi: Int?) -> BlockReason? {
        switch ApiCompatibility.check(serverApi: serverApi) {
        case .compatible: nil
        case .updateApp: .updateApp
        case .updateDesktop: .updateDesktop
        }
    }
}

/// Screens above S1 in the navigation stack (LAYOUT navigation graph). S2 and S9 are sheets, not routes.
nonisolated enum Route: Hashable, Sendable {
    /// S3. `autoStart` requests access at once (screenshots only).
    case pairing(hostId: String, autoStart: Bool = false)
    /// S4 (Part 1: placeholder).
    case workDirs(hostId: String)
    /// S8.
    case blocked(hostId: String, reason: BlockReason)
    /// S5: the session list of one work directory.
    case sessions(hostId: String, workDir: WorkDirectoryDto)
    /// S6 / S7: one conversation. `isMetaRoot` = the Meta Agent root of `workDir`; `title` is the session title when known.
    case conversation(hostId: String, workDir: WorkDirectoryDto, sessionId: String, isMetaRoot: Bool, title: String?)
    /// S6 read-only: the log of an agent opened from the S10 Meta panel (no composer).
    case agentLog(hostId: String, workDir: WorkDirectoryDto, sessionId: String, title: String)
}
