import CoreGraphics
import Foundation

/// Pure helpers of the Media and Dyson groups (port of Android `A2uiMedia.kt` helpers, `A2uiDto.kt` `a2uiMedia` / `a2uiMediaError`,
/// `A2uiGallery.kt` and the `A2uiDyson.kt` directory maths). Nothing here loads anything; renderers pass agent strings through
/// `linkFunc(_:)` and `FuncRouter` only.
nonisolated enum A2uiMediaMath {
    // MARK: C37 decorations

    /// The component's `@media` decoration (C37), or nil when absent or malformed.
    static func media(_ props: [String: JSONValue]) -> A2uiMediaDto? { decode(props["@media"]) }

    /// The component's `@mediaError` card text (the server could not mint a token), or nil.
    static func mediaError(_ props: [String: JSONValue]) -> String? { props["@mediaError"]?.string }

    /// ImageGallery: the component-level `@media` map entry for the item path `key`.
    static func media(_ props: [String: JSONValue], key: String) -> A2uiMediaDto? { decode(props["@media"]?[key]) }

    /// ImageGallery: the component-level `@mediaError` map entry for the item path `key`.
    static func mediaError(_ props: [String: JSONValue], key: String) -> String? { props["@mediaError"]?[key]?.string }

    private static func decode(_ v: JSONValue?) -> A2uiMediaDto? {
        guard let v, v.object != nil else { return nil }
        return try? v.decoded(A2uiMediaDto.self)
    }

    // MARK: Links

    static let builtinFuncs = ["open_url:", "open_plan:", "open_scratch:", "open_file:", "open_folder:"]

    /// A link prop as a func key: a built-in func passes, an http(s) URL becomes `open_url:`, anything else is "" (no button).
    /// The host's FuncRouter re-validates; renderers also disable a func `FuncRouter.route` rejects (`live`).
    static func linkFunc(_ raw: String) -> String {
        let s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if builtinFuncs.contains(where: { s.hasPrefix($0) }) { return s }
        return A2uiTextMath.isHttpUrl(s) ? "open_url:" + s : ""
    }

    /// `fn` when the host router would run it, else nil (the button renders disabled).
    static func live(_ fn: String) -> String? { FuncRouter.route(fn) == nil ? nil : fn }

    /// Lower-case host of an http(s) `url` (`open_url:` prefix allowed), else the lower-cased `domain`, else nil.
    static func host(_ url: String, domain: String = "") -> String? {
        var u = url.trimmingCharacters(in: .whitespacesAndNewlines)
        if u.hasPrefix("open_url:") { u = String(u.dropFirst("open_url:".count)) }
        var h: String?
        if A2uiTextMath.isHttpUrl(u), case .openUrl(let parsed)? = FuncRouter.route("open_url:" + u) { h = parsed.host() }
        let d = domain.trimmingCharacters(in: .whitespacesAndNewlines)
        let r = (h ?? (d.isEmpty ? nil : d))?.lowercased()
        return r?.isEmpty == false ? r : nil
    }

    /// First letter or digit, upper-cased; "?" when there is none.
    static func initial(_ text: String?) -> String {
        (text?.first { $0.isLetter || $0.isNumber }).map { String($0).uppercased() } ?? "?"
    }

    /// "1.5 MB" style size, locale independent (Android `a2uiMediaSize`).
    static func size(_ bytes: Int) -> String {
        if bytes < 1024 { return "\(bytes) B" }
        let units = ["KB", "MB", "GB", "TB"]
        var v = Double(bytes) / 1024
        var i = 0
        while v >= 1024 && i < units.count - 1 { v /= 1024; i += 1 }
        return String(format: "%.1f %@", locale: Locale(identifier: "en_US_POSIX"), v, units[i])
    }

    static func firstNotBlank(_ s: String?...) -> String { s.compactMap { $0 }.first { !$0.isBlank } ?? "" }

    static func fileName(_ path: String) -> String { A2uiTextMath.fileName(path) }

    // MARK: Image, EntityCard

    /// Image height: `height` clamped 120...800, else by `variant` (icon 32, avatar 48, small 120, header 200, large 400, 240).
    static func imageHeight(_ height: Double?, variant: String) -> CGFloat {
        if let height, height.isFinite { return CGFloat(min(max(height.rounded(), 120), 800)) }
        switch variant {
        case "icon": return 32
        case "avatar": return 48
        case "small": return 120
        case "header": return 200
        case "large": return 400
        default: return 240
        }
    }

    /// Rating in 0...5, rounded to half stars.
    static func stars(_ rating: Double?) -> Double? {
        guard let rating, rating.isFinite else { return nil }
        return (min(max(rating, 0), 5) * 2).rounded() / 2
    }

    /// "4.5" / "4" for the rating label.
    static func starsText(_ s: Double) -> String {
        s == s.rounded() ? String(Int(s)) : String(format: "%.1f", locale: Locale(identifier: "en_US_POSIX"), s)
    }

    /// EntityCard: at most 3 literal action objects.
    static let maxEntityActions = 3
    static func entityActions(_ v: JSONValue?) -> [[String: JSONValue]] {
        Array((v?.array ?? []).compactMap(\.object).prefix(maxEntityActions))
    }

    // MARK: Remote audio / gallery images

    private static let blockedSuffixes = [".localhost", ".local", ".internal", ".lan", ".home.arpa"]

    /// Port of the desktop `DysonA2uiAudio.PlayableUrl`: only a public http(s) host may be played from a URL; nil = show the link
    /// card. IPv6 literals and numeric-ish hosts (127.1, 0x7f...) are never accepted.
    /// ponytail: no DNS check; a public name that resolves to a LAN address passes (the desktop has the same ceiling).
    static func playableUrl(_ raw: String) -> String? {
        var s = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        if s.hasPrefix("open_url:") { s = String(s.dropFirst("open_url:".count)) }
        guard let c = URLComponents(string: s), let scheme = c.scheme?.lowercased(), scheme == "http" || scheme == "https",
              c.user == nil, c.password == nil, var host = c.host?.lowercased() else { return nil }
        while host.hasSuffix(".") { host.removeLast() }
        if host.isEmpty || host.unicodeScalars.contains(where: { $0.value > 127 }) || host.contains("[") || host.contains(":")
            || !host.contains(".") { return nil }
        if host == "localhost" || blockedSuffixes.contains(where: { host.hasSuffix($0) }) { return nil }
        let last = host.split(separator: ".").last.map(String.init) ?? ""
        if last.allSatisfy(\.isNumber) || last.hasPrefix("0x") {
            // An IP literal: strict dotted quad, public only. A leading zero may be read as octal (0177 = 127): rejected.
            var p: [Int] = []
            for o in host.split(separator: ".", omittingEmptySubsequences: false) {
                guard !(o.count > 1 && o.hasPrefix("0")), o.allSatisfy({ $0.isASCII && $0.isNumber }), let v = Int(o) else { return nil }
                p.append(v)
            }
            guard p.count == 4, p.allSatisfy({ (0...255).contains($0) }), publicV4(p) else { return nil }
        }
        return s
    }

    private static func publicV4(_ p: [Int]) -> Bool {
        let a = p[0], b = p[1]
        return !(a == 0 || a == 10 || a == 127 || a >= 224 || (a == 169 && b == 254) || (a == 172 && (16...31).contains(b))
            || (a == 192 && b == 168) || (a == 100 && (64...127).contains(b)) || (a == 198 && (18...19).contains(b)))
    }

    /// A gallery url the phone may fetch after the consent tap: https and a public host (`playableUrl`).
    static func isLoadableUrl(_ raw: String) -> Bool {
        raw.lowercased().hasPrefix("https://") && playableUrl(raw) != nil
    }

    /// Distinct hosts, in order, of the slides that may load after consent (desktop `RemoteHosts`).
    static func remoteHosts(_ items: [A2uiGalleryItem]) -> [String] {
        var seen = Set<String>()
        return items.filter { isLoadableUrl($0.raw) }.map { A2uiTextMath.host($0.raw) }.filter { !$0.isEmpty && seen.insert($0).inserted }
    }

    /// "Load 2 remote images (a.com, +1 host)".
    static func remoteLabel(count: Int, hosts: [String]) -> String {
        let base = count == 1 ? L("a2ui_gallery_load_remote_one") : L("a2ui_gallery_load_remote", String(count))
        guard let first = hosts.first else { return base }
        let n = hosts.count - 1
        let more = n == 0 ? "" : n == 1 ? L("a2ui_gallery_more_hosts_one") : L("a2ui_gallery_more_hosts", String(n))
        return base + " (" + first + more + ")"
    }

    // MARK: DirectoryView

    /// "." and "/"-wrapped paths are the work root (""); that is how the listing hook names it.
    static func dirKey(_ path: String) -> String {
        let t = path.trimmingCharacters(in: .whitespacesAndNewlines).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        return t == "." ? "" : t
    }

    /// Rows that fit a card of `height` pt: `max(1, (clamp(height, 120...800) - 52) / 28)` (desktop).
    static func dirRows(_ height: Double?) -> Int {
        let h = height.flatMap { $0.isFinite ? Int($0.rounded()) : nil } ?? 240
        return max(1, (min(max(h, 120), 800) - 52) / 28)
    }

    /// A row's meta: size (files only) and "yyyy-MM-dd HH:mm" of `modifiedUtc`.
    static func entryMeta(_ e: WorkDirectoryEntryDto) -> String {
        [e.isDirectory ? nil : e.size.map(size), e.modifiedUtc.map { String($0.prefix(16)).replacingOccurrences(of: "T", with: " ") }]
            .compactMap { $0 }.joined(separator: " · ")
    }

    /// Back from `current` stays inside `root`: the listing's parent when it is under the root, else the root.
    static func dirBack(parent: String?, root: String) -> String {
        guard let p = parent.map(dirKey), root.isEmpty || p == root || p.hasPrefix(root + "/") else { return root }
        return p
    }
}
