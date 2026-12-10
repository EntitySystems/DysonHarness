import Foundation

/// What a phone-runnable message action (C28) opens. Paths are work-relative; "" is the work root.
nonisolated enum FuncRoute: Hashable, Sendable {
    case openPlan(Int)
    case openScratch(Int)
    case openFile(String)
    case openFolder(String)
    case openUrl(URL)
}

/// Lexical re-validation of a `runsOn: phone` func (defence in depth; the server is authoritative). Mirrors
/// `DysonBuiltInConversationActions` on the desktop: ordinal prefixes on the trimmed key, digits-only positive ids, no rooted
/// path or `..` segment, http(s) URLs with a host. nil = not runnable here, so the button renders PC-only.
nonisolated enum FuncRouter {
    static func route(_ fn: String?) -> FuncRoute? {
        let key = (fn ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        func payload(_ prefix: String) -> String { String(key.dropFirst(prefix.count)).trimmingCharacters(in: .whitespacesAndNewlines) }
        if key.hasPrefix("open_plan:") { return id(payload("open_plan:")).map(FuncRoute.openPlan) }
        if key.hasPrefix("open_scratch:") { return id(payload("open_scratch:")).map(FuncRoute.openScratch) }
        if key.hasPrefix("open_file:") { return path(payload("open_file:"), folder: false).map(FuncRoute.openFile) }
        if key.hasPrefix("open_folder:") { return path(payload("open_folder:"), folder: true).map(FuncRoute.openFolder) }
        if key.hasPrefix("open_url:") { return url(payload("open_url:")).map(FuncRoute.openUrl) }
        return nil
    }

    /// The route of a live S6.d10 button: `runsOn == "phone"` (anything else, unknown values included, is PC) and a func the
    /// router accepts.
    static func live(_ action: ActionDto) -> FuncRoute? { action.isPhone ? route(action.fn) : nil }

    private static func id(_ s: String) -> Int? {
        guard !s.isEmpty, s.allSatisfy({ $0 >= "0" && $0 <= "9" }), let v = Int(s), v > 0 else { return nil }
        return v
    }

    private static func path(_ s: String, folder: Bool) -> String? {
        if s.isEmpty || s.contains("\u{0}") { return nil }
        let chars = Array(s)
        let rooted = s.hasPrefix("/") || s.hasPrefix("\\") || (chars.count >= 2 && chars[1] == ":")
        if rooted || s.split(omittingEmptySubsequences: false, whereSeparator: { $0 == "/" || $0 == "\\" }).contains("..") { return nil }
        var norm = s.replacingOccurrences(of: "\\", with: "/")
        while norm.hasSuffix("/") { norm.removeLast() }
        if norm.hasPrefix("./") { norm.removeFirst(2) }
        if folder && (norm == "." || norm.isEmpty) { return "" }
        if norm.isEmpty || norm == "." { return nil }
        return norm
    }

    private static func url(_ s: String) -> URL? {
        guard let u = URL(string: s), let scheme = u.scheme?.lowercased(), scheme == "http" || scheme == "https",
              let host = u.host, !host.isBlank else { return nil }
        return u
    }
}
