import Foundation

/// Wire-contract constants (docs/remote/README.md, API version 1) and the lexical validators the pairing flow shares.
nonisolated enum Contract {
    static let apiMajor = 1
    static let defaultPort = 47100
    static let serviceType = "_dysonharness._tcp"
    static let platform = "ios"
    static let hubPath = "/hubs/remote"
    static let tokenPrefix = "dyson1."
    static let maxTokenBytes = 4096
    /// Client-side send guard (an old desktop accepts 8 MB hub messages).
    static let maxSendBytes = 8 * 1024 * 1024
    static let keepAliveInterval: TimeInterval = 15
    static let silenceTimeout: TimeInterval = 30
    static let maxDeviceNameLength = 64

    /// 32 random bytes as base64url without padding: 43 chars of `[A-Za-z0-9_-]`.
    static func isValidTicketId(_ s: String) -> Bool {
        s.utf8.count == 43 && s.utf8.allSatisfy {
            ($0 >= 48 && $0 <= 57) || ($0 >= 65 && $0 <= 90) || ($0 >= 97 && $0 <= 122) || $0 == 45 || $0 == 95
        }
    }

    static func isValidToken(_ s: String) -> Bool { s.hasPrefix(tokenPrefix) && s.utf8.count <= maxTokenBytes }

    private static func isStripped(_ u: Unicode.Scalar) -> Bool {
        switch u.value {
        case 0x200E, 0x200F, 0x061C, 0x202A...0x202E, 0x2066...0x2069: true
        default: u.properties.generalCategory == .control
        }
    }

    /// C4: control and bidi characters are stripped, the result is trimmed and must be 1-64 UTF-16 code units (the server
    /// counts .NET string length); nil otherwise.
    static func sanitizeDeviceName(_ raw: String) -> String? {
        let cleaned = String(String.UnicodeScalarView(raw.unicodeScalars.filter { !isStripped($0) }))
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return (1...maxDeviceNameLength).contains(cleaned.utf16.count) ? cleaned : nil
    }
}
