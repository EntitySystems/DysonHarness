import Foundation
import Observation

/// What the composer needs from the conversation it sends into (`ConversationModel`).
@MainActor
protocol ComposerHost: AnyObject {
    var isBusy: Bool { get }
    func addPending(_ p: PendingSend)
    func sendAccepted(_ clientMessageId: String, _ result: SendPromptResult)
    func sendFailed(_ clientMessageId: String)
    func removePending(_ clientMessageId: String)
    func pendingSend(_ clientMessageId: String) -> PendingSend?
}

/// S6.f composer: draft, image strip, Send / Stop rules and the send pipeline (C23).
@Observable @MainActor
final class ComposerModel {
    /// UTF-16 units, as the server (`MaxPromptLength`) and Android count them.
    nonisolated static let maxMessageChars = 20_000
    static let charCountFrom = 19_000

    /// Capped at `maxMessageChars` UTF-16 units.
    private(set) var draft = ""

    /// The text field's setter (bind with `Binding(get: { m.draft }, set: m.setDraft)`).
    func setDraft(_ text: String) { draft = text.prefixUTF16(Self.maxMessageChars) }
    private(set) var attachments: [PreparedImage] = []
    /// An image could not be read, or more than 4 (or too many bytes) were picked.
    private(set) var attachError = false
    /// The last send failed (S6.d6 has the bubble; this is the composer-side flag).
    private(set) var sendError = false
    /// True while an unanswered question card is the primary action: Send is shown secondary.
    var sendDemoted = false
    /// The last Stop (`CancelPrompt`) failed; cleared by the next send or Stop, or when the session goes idle.
    private(set) var stopError = false

    @ObservationIgnored private let sessionId: String
    @ObservationIgnored private let repository: @MainActor () -> RemoteRepository?
    @ObservationIgnored private let newId: () -> String
    @ObservationIgnored weak var host: ComposerHost?

    init(sessionId: String, repository: @escaping @MainActor () -> RemoteRepository?, newId: @escaping () -> String = { UUID().uuidString }) {
        self.sessionId = sessionId
        self.repository = repository
        self.newId = newId
    }

    // MARK: Button rules (LAYOUT S6.f)

    /// Send needs text or at least one image.
    var canSend: Bool { !draft.isBlank || !attachments.isEmpty }
    /// Stop replaces Send while the session is busy and there is nothing to send.
    var showStop: Bool { (host?.isBusy ?? false) && draft.isBlank && attachments.isEmpty }
    var sendIsPrimary: Bool { !sendDemoted }
    var showCharCount: Bool { draft.utf16.count >= Self.charCountFrom }
    var charCountText: String { L("conv_char_count", String(draft.utf16.count), String(Self.maxMessageChars)) }

    // MARK: Images

    /// Adds a prepared pick to the strip, up to 4 in all and within the message size budget.
    func addImages(_ batch: PreparedBatch) {
        let next = ImageDownscaler.fit(current: attachments, picked: batch.images)
        attachError = batch.failed > 0 || next.count - attachments.count < batch.images.count
        attachments = next
    }

    func removeImage(_ id: String) {
        attachments.removeAll { $0.id == id }
        attachError = false
    }

    // MARK: Sending

    /// Clears the composer and sends it. The returned task ends when the hub answered (tests await it).
    @discardableResult
    func send() -> Task<Void, Never>? {
        let text = draft, images = attachments
        if text.isBlank && images.isEmpty { return nil }
        setDraft("")
        attachments = []
        attachError = false
        sendError = false
        stopError = false
        return deliver(text, images)
    }

    /// Re-sends a failed bubble's text under a fresh id and drops the failed bubble.
    @discardableResult
    func retry(_ clientMessageId: String) -> Task<Void, Never>? {
        guard let p = host?.pendingSend(clientMessageId) else { return nil }
        host?.removePending(clientMessageId)
        sendError = false
        if draft == p.text { setDraft("") }
        if attachments == p.images { attachments = [] }
        return deliver(p.text, p.images)
    }

    /// Plan comments and similar: sends `text` without touching the composer. True when the hub accepted it.
    func sendMessage(_ text: String) async -> Bool { await deliverTask(text, [], fromComposer: false) }

    private func deliver(_ text: String, _ images: [PreparedImage]) -> Task<Void, Never> {
        Task { _ = await deliverTask(text, images, fromComposer: true) }
    }

    private func deliverTask(_ text: String, _ images: [PreparedImage], fromComposer: Bool) async -> Bool {
        let id = newId()
        host?.addPending(PendingSend(clientMessageId: id, text: text, images: images))
        do {
            guard let repo = repository() else { throw HubError.closed }
            let r = images.isEmpty
                ? try await repo.sendPrompt(sessionId, text: text, clientMessageId: id)
                : try await repo.sendPromptWithImages(
                    sessionId, text: text.isBlank ? nil : text, clientMessageId: id,
                    images: images.map { ImageUploadDto(fileName: $0.fileName, dataBase64: $0.dataBase64) })
            host?.sendAccepted(id, r)
            return true
        } catch {
            if fromComposer {
                host?.sendFailed(id)
                // The text and images are kept for another try.
                if draft.isBlank { setDraft(text) }
                if attachments.isEmpty { attachments = images }
                sendError = true
            } else {
                host?.removePending(id)
            }
            return false
        }
    }

    /// The session is no longer busy: a failed Stop no longer matters.
    func sessionBecameIdle() { stopError = false }

    /// Cancels the running prompt (the server keeps queued turns queued). A failure sets `stopError`.
    @discardableResult
    func stop() -> Task<Void, Never>? {
        stopError = false
        guard let repo = repository() else { stopError = true; return nil }
        let id = sessionId
        return Task {
            do { try await repo.cancelPrompt(id) } catch { self.stopError = true }
        }
    }
}

nonisolated extension String {
    /// At most `maxUnits` UTF-16 units, cut on a unicode-scalar boundary (never inside a surrogate pair).
    func prefixUTF16(_ maxUnits: Int) -> String {
        if utf16.count <= maxUnits { return self }
        var out = String.UnicodeScalarView()
        var used = 0
        for s in unicodeScalars {
            let n = s.utf16.count
            if used + n > maxUnits { break }
            out.append(s)
            used += n
        }
        return String(out)
    }
}
