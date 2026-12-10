import Foundation

/// The app's URL scheme: `dysonremote://open?host=<hostId>&wd=<workDirId>&session=<sessionId>[&meta=1]`. The app routes a parsed
/// link like a notification tap (`AppRootView.openTarget`); `meta=1` marks a Meta root session. The share extension does not
/// use it (a share extension cannot open its app).
nonisolated enum DeepLink {
    static let scheme = "dysonremote"
    static let openHost = "open"

    /// `.opened` for a `dysonremote://open` URL with a non-empty `host`; nil for anything else. Empty `wd` / `session` are nil.
    static func parse(_ url: URL) -> NotificationEvent? {
        guard let c = URLComponents(url: url, resolvingAgainstBaseURL: false),
              c.scheme?.lowercased() == scheme, c.host?.lowercased() == openHost else { return nil }
        func value(_ name: String) -> String? {
            guard let v = c.queryItems?.first(where: { $0.name == name })?.value, !v.isEmpty else { return nil }
            return v
        }
        guard let host = value("host") else { return nil }
        return .opened(hostId: host, workDirId: value("wd"), sessionId: value("session"), isMetaRoot: value("meta") == "1")
    }
}
