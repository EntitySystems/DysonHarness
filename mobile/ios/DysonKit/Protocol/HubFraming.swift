import Foundation

nonisolated enum HubFramingError: Error, Equatable, Sendable {
    case tooLarge(bytes: Int)
}

/// SignalR JSON protocol framing: every message is followed by the record separator 0x1E.
nonisolated enum HubFraming {
    static let separator: UInt8 = 0x1E
    /// First frame the client sends after the WebSocket opens.
    static let handshake = Data(#"{"protocol":"json","version":1}"#.utf8) + [separator]

    /// Appends the separator. Throws when the framed message would exceed the 8 MB client send guard.
    static func frame(_ json: Data) throws -> Data {
        guard json.count + 1 <= Contract.maxSendBytes else { throw HubFramingError.tooLarge(bytes: json.count + 1) }
        return json + [separator]
    }
}

/// Reassembles frames from WebSocket messages (one message may hold several frames, a frame may span messages).
nonisolated struct HubFrameBuffer: Sendable {
    private var pending = Data()

    /// Complete frames (without separator, empties dropped); the unfinished tail stays buffered.
    mutating func append(_ data: Data) -> [Data] {
        pending.append(data)
        var parts = pending.split(separator: HubFraming.separator, omittingEmptySubsequences: false).map { Data($0) }
        pending = parts.removeLast()
        return parts.filter { !$0.isEmpty }
    }
}
