import Foundation

/// The app's URL scheme: `dysonremote://open?host=<hostId>&wd=<workDirId>&session=<sessionId>` (the share extension's "Open
/// Dyson" button). The app publishes the parsed event on `Topics.notifications`, the same path as a notification tap.
nonisolated enum DeepLink {
    static let scheme = "dysonremote"
    static let openHost = "open"
    /// Opens the app without a target (S14.b "Open Dyson").
    static let appURL = URL(string: "dysonremote://open")!

    /// Strict encoding: `&`, `=`, `+` and spaces inside ids are percent-encoded.
    static func url(hostId: String, workDirId: String?, sessionId: String?) -> URL? {
        let allowed = CharacterSet.alphanumerics.union(CharacterSet(charactersIn: "-._~"))
        func item(_ name: String, _ value: String?) -> URLQueryItem? {
            value.map { URLQueryItem(name: name, value: $0.addingPercentEncoding(withAllowedCharacters: allowed) ?? $0) }
        }
        var c = URLComponents()
        c.scheme = scheme
        c.host = openHost
        c.percentEncodedQueryItems = [item("host", hostId), item("wd", workDirId), item("session", sessionId)].compactMap { $0 }
        return c.url
    }

    /// `.opened` for a `dysonremote://open` URL with a non-empty `host`; nil for anything else. Empty `wd` / `session` are nil.
    static func parse(_ url: URL) -> NotificationEvent? {
        guard let c = URLComponents(url: url, resolvingAgainstBaseURL: false),
              c.scheme?.lowercased() == scheme, c.host?.lowercased() == openHost else { return nil }
        func value(_ name: String) -> String? {
            guard let v = c.queryItems?.first(where: { $0.name == name })?.value, !v.isEmpty else { return nil }
            return v
        }
        guard let host = value("host") else { return nil }
        return .opened(hostId: host, workDirId: value("wd"), sessionId: value("session"))
    }
}
