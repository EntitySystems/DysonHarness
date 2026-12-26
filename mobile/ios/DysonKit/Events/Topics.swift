import Foundation

/// Server to client hub events (C12). Unknown events are dropped by the router; C39-C42 pushes (desktop-only consumers) too.
nonisolated enum HubEvent: Equatable, Sendable {
    case turnUpserted(sessionId: String, turn: TurnDto)
    case sessionStatus(sessionId: String, status: SessionStatusDto)
    case revoked
    /// C21: full agent tree of a Meta root.
    case metaAgentsChanged(sessionId: String, agents: MetaAgentsDto)
    /// C22: full plan list of a work directory.
    case plansChanged(workDirectoryId: String, plans: [PlanDto])
    /// C45: the Meta root's HUD; nil = cleared.
    case metaHudChanged(sessionId: String, hud: MetaHudDto?)
    /// C46: someone uses Dyson on the host PC right now (sent on connect and on each change); notifications go silent (F63).
    case desktopActive(Bool)
}

/// State of the one hub connection (F13, F14).
nonisolated enum ConnState: Equatable, Sendable {
    case idle
    case connecting
    case connected
    case reconnecting(attempt: Int, nextInS: Int)
    case rateLimited(retryInS: Int)
    case offline(reason: String?)
    case unauthorized
    case identityChanged
    case incompatible(serverApi: Int?)
}

nonisolated enum DisconnectReason: Equatable, Sendable { case hosts, forget }

nonisolated enum ConnectionEvent: Equatable, Sendable {
    /// Published only when the state value changes (backoff countdowns are not events).
    case hubConnection(hostId: String?, state: ConnState, epoch: Int)
    /// The user ended the connection (S1, Forget).
    case userDisconnect(hostId: String?, reason: DisconnectReason)
}

nonisolated enum MetaAgentsEvent: Equatable, Sendable {
    case snapshot(sessionId: String, agents: MetaAgentsDto)
    /// A direct-child drone the client saw appear.
    case started(sessionId: String, node: AgentNodeDto)
}

nonisolated enum PlansEvent: Equatable, Sendable {
    case snapshot(workDirectoryId: String, plans: [PlanDto])
}

nonisolated enum MetaHudEvent: Equatable, Sendable {
    /// C45 `MetaHudChanged`: the full HUD, nil when cleared.
    case changed(sessionId: String, hud: MetaHudDto?)
}

/// Process foreground or background (scenePhase).
nonisolated struct AppVisibility: Equatable, Sendable { var visible: Bool }

nonisolated enum NotificationEvent: Equatable, Sendable {
    /// An attention notification was tapped; ids are nil when the app could not tell. `isMetaRoot`: the session is a Meta root,
    /// so it opens as the stack root (drawer, edge gesture) instead of a classic conversation above S4.
    case opened(hostId: String, workDirId: String?, sessionId: String?, isMetaRoot: Bool = false)
}

/// Every topic name in the app, same names and buffers as Android. No topic string literals elsewhere.
nonisolated enum Topics {
    /// Every push of that host's connection.
    static func hub(_ hostId: String) -> Topic<HubEvent> { Topic("hub/\(hostId)", buffer: 256) }
    /// `turnUpserted` and `sessionStatus` of that session.
    static func session(_ sessionId: String) -> Topic<HubEvent> { Topic("session/\(sessionId)", buffer: 256) }
    static func metaAgents(_ sessionId: String) -> Topic<MetaAgentsEvent> { Topic("meta/\(sessionId)/agents", buffer: 16) }
    static func plans(_ workDirectoryId: String) -> Topic<PlansEvent> { Topic("plans/\(workDirectoryId)", buffer: 16) }
    static func metaHud(_ sessionId: String) -> Topic<MetaHudEvent> { Topic("meta/\(sessionId)/hud", buffer: 16) }

    static let connection = Topic<ConnectionEvent>("connection", buffer: 64)
    static let app = Topic<AppVisibility>("app", buffer: 8)
    static let notifications = Topic<NotificationEvent>("notifications", buffer: 8)
}
