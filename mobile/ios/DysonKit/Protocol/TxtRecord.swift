import Foundation

nonisolated enum TxtIncompatibility: String, Equatable, Sendable {
    case api, tls, fp
}

/// Parsed mDNS TXT record (C1, C2). `fp` is lowercased and nil unless it is 64 hex chars.
nonisolated struct TxtInfo: Equatable, Sendable {
    var id: String
    var name: String
    var ver: String?
    var api: Int?
    var fp: String?
    var incompatible: TxtIncompatibility?
    var compatible: Bool { incompatible == nil }
}

nonisolated enum TxtRecord {
    static let maxValueBytes = 256

    /// Nil when `id` is missing (drop the service). Incompatibility reasons are checked in the order api, tls, fp.
    /// A value longer than 256 bytes counts as absent.
    static func parse(serviceName: String, txt: [String: String], appMajor: Int = Contract.apiMajor) -> TxtInfo? {
        func value(_ key: String) -> String? {
            guard let v = txt[key], !v.isEmpty, v.utf8.count <= maxValueBytes else { return nil }
            return v
        }
        guard let id = value("id") else { return nil }
        let api = value("api").flatMap { Int($0.trimmingCharacters(in: .whitespaces)) }
        let fp = value("fp").map { $0.trimmingCharacters(in: .whitespaces).lowercased() }.flatMap { Fingerprint.isValid($0) ? $0 : nil }
        let reason: TxtIncompatibility? =
            if api != appMajor { .api } else if value("tls") != "1" { .tls } else if fp == nil { .fp } else { nil }
        return TxtInfo(id: id, name: value("name") ?? serviceName, ver: value("ver"), api: api, fp: fp, incompatible: reason)
    }
}
