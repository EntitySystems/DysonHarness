import Foundation
import UniformTypeIdentifiers

/// Why a shared file blocks Send (S14.f).
nonisolated enum ShareIssue: Equatable, Sendable {
    case tooLarge, overCount, unreadable, empty

    var label: String {
        switch self {
        case .tooLarge: L("share_too_large")
        case .overCount: L("share_over_count")
        case .unreadable: L("share_unreadable")
        case .empty: L("share_issue_empty")
        }
    }
}

/// One shared file, already copied into the share's temp directory (`file` is nil when `issue` is set). `uploadId` is set once
/// it is staged on the desktop (C33), so a retry does not upload it again.
nonisolated struct ShareItem: Identifiable, Equatable, Sendable {
    var id: String
    var file: URL?
    var name: String
    var size: Int
    var issue: ShareIssue?
    var uploadId: String?
}

/// The merged text plus the copied files.
nonisolated struct ShareInput: Equatable, Sendable {
    var text: String
    var items: [ShareItem]
}

/// Reads what the share sheet hands the extension (`NSExtensionItem`s): text, web URLs and files. Files are copied into the
/// share's temp directory straight away (the provider's file is only valid inside its callback) and never loaded into memory:
/// the extension has a ~120 MB limit.
enum ShareItemReader {
    /// C33 limits (the desktop composer limits).
    nonisolated static let maxFiles = 8
    nonisolated static let maxFileBytes = 25 * 1024 * 1024

    /// The text, with the subject on its own line first when present and different.
    nonisolated static func mergeText(_ text: String?, subject: String?) -> String {
        let t = (text ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        let s = (subject ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        if s.isEmpty || s == t { return t }
        return t.isEmpty ? s : "\(s)\n\(t)"
    }

    /// Only the leaf of a name; a path never survives.
    nonisolated static func leafName(_ raw: String?) -> String {
        let leaf = (raw ?? "").split(whereSeparator: { $0 == "/" || $0 == "\\" }).last.map(String.init)?
            .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return leaf.isEmpty || leaf == "." || leaf == ".." ? "file" : leaf
    }

    /// The desktop tells an image from a file by extension: a name without one gets the type's.
    nonisolated static func withExtension(_ name: String, type: UTType?) -> String {
        guard (name as NSString).pathExtension.isEmpty, let ext = type?.preferredFilenameExtension, !ext.isEmpty else { return name }
        return "\(name).\(ext)"
    }

    /// Copies `source` to `dir/<id>` unless it is unreadable, empty or over `maxBytes` (checked on the file size first, so an
    /// oversized file is never copied).
    nonisolated static func copy(_ source: URL?, name: String, into dir: URL, id: String, maxBytes: Int = maxFileBytes) -> ShareItem {
        var item = ShareItem(id: id, file: nil, name: name, size: 0)
        guard let source, let size = try? source.resourceValues(forKeys: [.fileSizeKey]).fileSize else {
            item.issue = .unreadable
            return item
        }
        item.size = size
        if size > maxBytes { item.issue = .tooLarge; return item }
        if size == 0 { item.issue = .empty; return item }
        let dest = dir.appendingPathComponent(id, isDirectory: false)
        do {
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            try FileManager.default.copyItem(at: source, to: dest)
        } catch {
            item.issue = .unreadable
            return item
        }
        item.file = dest
        return item
    }

    private enum Kind { case webURL, text, file(String) }

    /// ponytail: plain text is put in the message (a `.txt` from Files lands there too); any other data type is a file.
    private static func kind(_ p: NSItemProvider) -> Kind? {
        let types = p.registeredTypeIdentifiers.compactMap { UTType($0) }
        // Text flavours (RTF, HTML, attributed string) conform to .data too: they are text, not a file.
        if let data = types.first(where: { $0.conforms(to: .data) && !$0.conforms(to: .url) && !$0.conforms(to: .text) }) {
            return .file(data.identifier)
        }
        if types.contains(where: { $0.conforms(to: .fileURL) }) { return .file(UTType.data.identifier) }
        if types.contains(where: { $0.conforms(to: .url) }) { return .webURL }
        if types.contains(where: { $0.conforms(to: .plainText) }) { return .text }
        return nil
    }

    /// Text (subject first), web URLs appended as lines, the first `maxFiles` files copied; the rest are listed as over 8.
    static func read(_ extensionItems: [NSExtensionItem], into dir: URL, newId: () -> String = { UUID().uuidString }) async -> ShareInput {
        var subject: String?
        var lines: [String] = []
        var files: [(provider: NSItemProvider, type: String)] = []
        for item in extensionItems {
            if subject == nil { subject = item.attributedTitle?.string }
            if let t = item.attributedContentText?.string { lines.append(t) }
            for p in item.attachments ?? [] {
                switch kind(p) {
                case .webURL?: if let u = await loadURL(p) { lines.append(u.absoluteString) }
                case .text?: if let s = await loadText(p) { lines.append(s) }
                case .file(let type)?: files.append((p, type))
                case nil: break
                }
            }
        }
        var seen = Set<String>()
        let text = lines.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty && seen.insert($0).inserted }
        var items: [ShareItem] = []
        for (i, f) in files.enumerated() {
            let id = newId()
            if i >= maxFiles {
                let name = withExtension(leafName(f.provider.suggestedName), type: UTType(f.type))
                items.append(ShareItem(id: id, file: nil, name: name, size: 0, issue: .overCount))
            } else {
                items.append(await loadFile(f.provider, type: f.type, into: dir, id: id))
            }
        }
        return ShareInput(text: mergeText(text.joined(separator: "\n"), subject: subject), items: items)
    }

    private static func loadFile(_ p: NSItemProvider, type: String, into dir: URL, id: String) async -> ShareItem {
        let suggested = p.suggestedName
        let utType = UTType(type)
        return await withCheckedContinuation { (c: CheckedContinuation<ShareItem, Never>) in
            _ = p.loadFileRepresentation(forTypeIdentifier: type) { @Sendable url, _ in
                // The temporary `url` is deleted when this callback returns: copy now.
                let name = withExtension(leafName(suggested ?? url?.lastPathComponent), type: utType)
                c.resume(returning: copy(url, name: name, into: dir, id: id))
            }
        }
    }

    private static func loadURL(_ p: NSItemProvider) async -> URL? {
        await withCheckedContinuation { (c: CheckedContinuation<URL?, Never>) in
            _ = p.loadObject(ofClass: URL.self) { @Sendable url, _ in c.resume(returning: url) }
        }
    }

    /// `loadItem` on the provider's own text type: `loadObject(ofClass: String.self)` misses providers registered as plain
    /// `public.plain-text` (not a UTF-8/16 variant). The item may arrive as a string, data or a text file URL.
    private static func loadText(_ p: NSItemProvider) async -> String? {
        let type = p.registeredTypeIdentifiers.first { UTType($0)?.conforms(to: .plainText) == true } ?? UTType.plainText.identifier
        return await withCheckedContinuation { (c: CheckedContinuation<String?, Never>) in
            p.loadItem(forTypeIdentifier: type, options: nil) { @Sendable item, _ in
                let text: String? = switch item {
                case let s as String: s
                case let s as NSAttributedString: s.string
                case let d as Data: String(data: d, encoding: .utf8)
                case let u as URL: try? String(contentsOf: u, encoding: .utf8)
                default: nil
                }
                c.resume(returning: text)
            }
        }
    }
}
