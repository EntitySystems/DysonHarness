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
        case .revoked:
            break
        }
    }

    /// For `-DysonFakeMode` and UI tests: canned answers, no socket.
    static func fake(hostId: String = "fake", bus: AppEventBus, workDirectories: [WorkDirectoryDto] = []) -> RemoteRepository {
        let info = JSONValue.object(["id": .string(hostId), "name": .string("Fake"), "ver": .string("0"), "api": .int(Int64(Contract.apiMajor))])
        let dirs = JSONValue.array(workDirectories.map {
            .object(["id": .string($0.id), "name": .string($0.name), "path": .string($0.path), "lastOpenedUtc": .string($0.lastOpenedUtc)])
        })
        return RemoteRepository(hostId: hostId, bus: bus, invoke: { target, _ in
            switch target {
            case "GetServerInfo": return info
            case "ListWorkDirectories": return dirs
            default: throw HubError.server("not_in_fake_mode")
            }
        })
    }
}
