import AVFoundation
import Foundation

/// `unknown` = try it: `AVAsset.isPlayable` and then the player's runtime error decide.
nonisolated enum MediaVerdict: Equatable, Sendable {
    case playable, unplayable, unknown
}

/// Can the phone play it? (no transcoding.) Step 1 is the lexical `verdict` (extension, else MIME), mirroring Android's
/// `files/MediaSupport.kt` with AVFoundation's container list; step 2 is `isPlayable`; step 3 is the player item's runtime failure.
nonisolated enum MediaSupport {
    static let playableTimeout: Duration = .seconds(5)

    /// Containers AVFoundation plays. Anything else with an extension (avi, wmv, flv, mpg, mpeg, wma, webm, mkv, ogg, oga, opus,
    /// weba, amr, ...) is unplayable on iOS.
    private static let playableExtensions: Set<String> = [
        "mp4", "m4v", "mov", "3gp",
        "mp3", "m4a", "aac", "wav", "aif", "aiff", "caf", "flac",
    ]

    private static let playableMime: Set<String> = [
        "video/mp4", "video/quicktime", "video/x-m4v", "video/3gpp",
        "audio/mpeg", "audio/mp3", "audio/mp4", "audio/x-m4a", "audio/aac", "audio/x-aac",
        "audio/wav", "audio/x-wav", "audio/wave", "audio/flac", "audio/x-flac", "audio/aiff", "audio/x-aiff", "audio/x-caf",
    ]

    /// Allow-list by extension (case-insensitive), falling back to the content type when the name has no extension.
    static func verdict(_ file: WorkFileDto) -> MediaVerdict {
        let path = file.fileName.isEmpty ? file.relativePath : file.fileName
        let name = path.split(separator: "/").last.map(String.init) ?? path
        let ext = name.contains(".") ? (name.split(separator: ".", omittingEmptySubsequences: false).last.map { $0.lowercased() } ?? "") : ""
        if playableExtensions.contains(ext) { return .playable }
        if !ext.isEmpty { return .unplayable }
        let mime = (file.contentType ?? "").split(separator: ";").first.map { $0.trimmingCharacters(in: .whitespaces).lowercased() } ?? ""
        if playableMime.contains(mime) { return .playable }
        if mime.hasPrefix("video/") || mime.hasPrefix("audio/") { return .unplayable }
        return .unknown
    }

    /// `asset.load(.isPlayable)`; a probe that takes longer than `timeout` counts as playable (the runtime error decides then).
    static func isPlayable(_ asset: AVURLAsset, timeout: Duration = playableTimeout) async -> Bool {
        let box = AssetBox(asset)
        return await firstOrTimeout(timeout, onTimeout: true) { (try? await box.asset.load(.isPlayable)) ?? false }
    }

    /// `work`'s answer, or `onTimeout` once `timeout` has passed. Unlike a task group this does not wait for `work` to notice its
    /// cancellation (an AVFoundation load may not), so the caller is released on time.
    static func firstOrTimeout(_ timeout: Duration, onTimeout: Bool, work: @escaping @Sendable () async -> Bool) async -> Bool {
        let gate = Gate()
        return await withCheckedContinuation { (c: CheckedContinuation<Bool, Never>) in
            gate.install(c)
            gate.add(Task { gate.finish(await work()) })
            gate.add(Task {
                guard (try? await Task.sleep(for: timeout)) != nil else { return }
                gate.finish(onTimeout)
            })
        }
    }

    private nonisolated struct AssetBox: @unchecked Sendable {
        let asset: AVURLAsset
        init(_ asset: AVURLAsset) { self.asset = asset }
    }

    /// Resumes the continuation once (the first `finish`) and cancels the other task.
    private nonisolated final class Gate: @unchecked Sendable {
        private let lock = NSLock()
        private var continuation: CheckedContinuation<Bool, Never>?
        private var tasks: [Task<Void, Never>] = []
        private var done = false

        func install(_ c: CheckedContinuation<Bool, Never>) { lock.withLock { continuation = c } }

        func add(_ t: Task<Void, Never>) {
            let cancelNow = lock.withLock { () -> Bool in
                if !done { tasks.append(t) }
                return done
            }
            if cancelNow { t.cancel() }
        }

        func finish(_ value: Bool) {
            let (c, toCancel) = lock.withLock { () -> (CheckedContinuation<Bool, Never>?, [Task<Void, Never>]) in
                if done { return (nil, []) }
                done = true
                defer { continuation = nil; tasks = [] }
                return (continuation, tasks)
            }
            toCancel.forEach { $0.cancel() }
            c?.resume(returning: value)
        }
    }
}
