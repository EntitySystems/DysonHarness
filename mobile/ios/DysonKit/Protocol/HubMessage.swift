import Foundation

/// SignalR JSON hub protocol messages the client reads (types 1, 3, 6, 7); every other type is ignored.
nonisolated enum HubMessage: Equatable, Sendable {
    case invocation(invocationId: String?, target: String, arguments: [JSONValue])
    case completion(invocationId: String, result: JSONValue?, error: String?)
    case ping
    case close(error: String?)

    /// Nil for an unknown type or a malformed frame (never throws: a bad frame must not kill the connection).
    static func parse(_ frame: Data) -> HubMessage? {
        guard let v = try? JSONDecoder().decode(JSONValue.self, from: frame), let type = v["type"]?.int else { return nil }
        switch type {
        case 1:
            guard let target = v["target"]?.string else { return nil }
            return .invocation(invocationId: v["invocationId"]?.string, target: target, arguments: v["arguments"]?.array ?? [])
        case 3:
            guard let id = v["invocationId"]?.string else { return nil }
            return .completion(invocationId: id, result: v["result"], error: v["error"]?.string)
        case 6: return .ping
        case 7: return .close(error: v["error"]?.string)
        default: return nil
        }
    }

    /// The server's answer to the handshake: nil on success (`{}`), the error text otherwise; nil frame = malformed.
    static func parseHandshakeResponse(_ frame: Data) -> Result<Void, HubHandshakeError> {
        guard let v = try? JSONDecoder().decode(JSONValue.self, from: frame), let o = v.object else { return .failure(.malformed) }
        if let e = o["error"]?.string { return .failure(.rejected(e)) }
        return .success(())
    }

    // MARK: Encoding (client to server, already framed with the 0x1E separator)

    /// `{type:1, invocationId, target, arguments}`: arguments are positional, absent optionals are explicit `.null`.
    static func encodeInvocation(invocationId: String, target: String, arguments: [JSONValue]) throws -> Data {
        try encode(.object(["type": .int(1), "invocationId": .string(invocationId), "target": .string(target), "arguments": .array(arguments)]))
    }

    static func encodePing() throws -> Data { try encode(.object(["type": .int(6)])) }

    private static func encode(_ v: JSONValue) throws -> Data {
        let enc = JSONEncoder()
        enc.outputFormatting = [.sortedKeys, .withoutEscapingSlashes]
        return try HubFraming.frame(enc.encode(v))
    }
}

nonisolated enum HubHandshakeError: Error, Equatable, Sendable {
    case rejected(String)
    case malformed
}
