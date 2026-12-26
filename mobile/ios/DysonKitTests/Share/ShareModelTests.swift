import Foundation
import Testing
@testable import DysonKit

@MainActor
struct ShareModelTests {
    private let dirs: JSONValue = .array([
        .object(["id": .string("w1"), "name": .string("Old"), "path": .string("/a"), "lastOpenedUtc": .string("2026-12-01T10:00:00Z")]),
        .object(["id": .string("w2"), "name": .string("Recent"), "path": .string("/b"), "lastOpenedUtc": .string("2026-12-05T10:00:00Z")]),
    ])
    private let session: JSONValue = .object([
        "id": .string("meta-w2"), "agentMode": .string("MetaAgent"), "status": .string("Idle"), "isMetaAgent": .bool(true),
    ])
    private let accepted: JSONValue = .object(["turnId": .string("t1"), "queued": .bool(false)])

    private func host(_ id: String) -> KnownHost {
        KnownHost(id: id, name: "PC \(id)", address: "10.0.0.2", port: 47100, fingerprint: "aa", api: 1, pairedUtc: "2026-12-01T00:00:00Z")
    }

    private func defaults() throws -> UserDefaults {
        try #require(UserDefaults(suiteName: "test.share.\(UUID().uuidString)"))
    }

    private func workDir() -> URL { FileManager.default.temporaryDirectory.appendingPathComponent("share-model-\(UUID().uuidString)") }

    private func file(_ dir: URL, _ name: String) throws -> URL {
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let url = dir.appendingPathComponent(name)
        try Data("x".utf8).write(to: url)
        return url
    }

    /// A model over a connected fake supervisor; `reply` answers the hub calls (ListWorkDirectories is answered by default).
    private func make(
        hosts: [KnownHost]? = nil, defaults d: UserDefaults? = nil, workDir w: URL? = nil,
        reply: @escaping @Sendable (String, [JSONValue]) throws -> JSONValue? = { _, _ in nil },
        upload: @escaping ShareUpload = { _, name in .ok(UploadDto(uploadId: "u-\(name)", fileName: name, size: 1)) }
    ) throws -> (ShareModel, Box<Call>) {
        let dirs = self.dirs
        let (repo, calls) = makeRepo { t, a in t == "ListWorkDirectories" ? dirs : try reply(t, a) }
        let supervisor = ConnectionSupervisor.fake(hostId: "h1", repository: repo)
        let model = ShareModel(
            hosts: hosts ?? [host("h1")], supervisor: supervisor, defaults: try d ?? defaults(), workDir: w ?? workDir(),
            newId: { "msg" }, makeUploader: { _ in upload })
        return (model, calls)
    }

    @Test func notPairedWithoutHosts() throws {
        let (m, _) = try make(hosts: [])
        #expect(m.phase == .notPaired && !m.canSend && !m.showHostPicker)
    }

    @Test func hostPickerOnlyWithTwoHostsAndDefaultsToLastUsed() throws {
        let d = try defaults()
        #expect(try make(defaults: d).0.showHostPicker == false)
        d.set("h2", forKey: ShareModel.lastHostKey)
        let (m, _) = try make(hosts: [host("h1"), host("h2")], defaults: d)
        #expect(m.showHostPicker && m.hostId == "h2")
    }

    @Test func workDirsMostRecentFirstAndPreselected() async throws {
        let (m, _) = try make()
        await m.loadDirs()
        #expect(m.dirs.map(\.id) == ["w2", "w1"] && m.dirId == "w2" && !m.dirsLoading)
    }

    @Test func textIsCappedAt20000Utf16Units() throws {
        let (m, _) = try make()
        m.load(ShareInput(text: String(repeating: "a", count: 20_005), items: []))
        #expect(m.text.utf16.count == ComposerModel.maxMessageChars)
    }

    @Test func blockingItemsDisableSendUntilRemoved() async throws {
        let (m, _) = try make()
        await m.loadDirs()
        for issue in [ShareIssue.tooLarge, .overCount, .unreadable, .empty] {
            m.load(ShareInput(text: "hi", items: [ShareItem(id: "x", file: nil, name: "f", size: 0, issue: issue)]))
            #expect(!m.canSend, "\(issue) must block Send")
            m.remove("x")
            #expect(m.canSend)
        }
    }

    @Test func textOnlyUsesSendPrompt() async throws {
        let session = self.session, accepted = self.accepted
        let (m, calls) = try make(reply: { t, _ in t == "OpenMetaSession" ? session : accepted })
        await m.loadDirs()
        m.load(ShareInput(text: "  hello  ", items: []))
        await m.send()?.value
        #expect(m.phase == .sent(hostId: "h1", workDirId: "w2", sessionId: "meta-w2"))
        let send = try #require(calls.all.last)
        #expect(send == Call(target: "SendPrompt", args: [.string("meta-w2"), .string("hello"), .string("msg")]))
    }

    @Test func filesGoUpThenSendPromptWithUploadsAndCopiesAreDeleted() async throws {
        let session = self.session, accepted = self.accepted
        let w = workDir()
        let (m, calls) = try make(workDir: w, reply: { t, _ in t == "OpenMetaSession" ? session : accepted })
        await m.loadDirs()
        m.load(ShareInput(text: "", items: [
            ShareItem(id: "1", file: try file(w, "1"), name: "a.pdf", size: 1),
            ShareItem(id: "2", file: try file(w, "2"), name: "b.png", size: 1),
        ]))
        await m.send()?.value
        let send = try #require(calls.all.last)
        #expect(send.target == "SendPromptWithUploads")
        #expect(send.args == [.string("meta-w2"), .null, .string("msg"), .array([.string("u-a.pdf"), .string("u-b.png")])])
        #expect(!FileManager.default.fileExists(atPath: w.path))
    }

    @Test func oldDesktop404AsksToUpdateTheDesktopAndKeepsTheShare() async throws {
        let session = self.session
        let w = workDir()
        defer { try? FileManager.default.removeItem(at: w) }
        let (m, _) = try make(workDir: w, reply: { t, _ in t == "OpenMetaSession" ? session : nil }, upload: { _, _ in .notFound })
        await m.loadDirs()
        m.load(ShareInput(text: "keep me", items: [ShareItem(id: "1", file: try file(w, "1"), name: "a.pdf", size: 1)]))
        await m.send()?.value
        #expect(m.phase == .error(L("share_error_update_desktop")))
        #expect(m.text == "keep me" && m.items.count == 1 && m.canSend)
    }

    @Test func missingHubMethodAsksToUpdateTheDesktop() async throws {
        let (m, _) = try make(reply: { _, _ in throw HubError.server("Method does not exist.") })
        await m.loadDirs()
        m.load(ShareInput(text: "hi", items: []))
        await m.send()?.value
        #expect(m.phase == .error(L("share_error_update_desktop")))
    }

    @Test func retryDoesNotUploadAgainUnlessUploadNotFound() async throws {
        let session = self.session, accepted = self.accepted
        let w = workDir()
        defer { try? FileManager.default.removeItem(at: w) }
        let uploads = Box<String>()
        let sendReplies = Box<Int>()
        let (m, _) = try make(workDir: w, reply: { t, _ in
            if t == "OpenMetaSession" { return session }
            sendReplies.append(1)
            switch sendReplies.all.count {
            case 1: throw HubError.closed
            case 2: throw HubError.server("HubException: upload_not_found")
            default: return accepted
            }
        }, upload: { _, name in
            uploads.append(name)
            return .ok(UploadDto(uploadId: "u-\(name)-\(uploads.all.count)", fileName: name, size: 1))
        })
        await m.loadDirs()
        m.load(ShareInput(text: "t", items: [ShareItem(id: "1", file: try file(w, "1"), name: "a.pdf", size: 1)]))

        await m.send()?.value // uploads, then the send fails offline
        #expect(m.phase == .error(L("share_error_offline")) && uploads.all.count == 1 && m.items[0].uploadId != nil)

        await m.retry()?.value // the upload is kept; the desktop says upload_not_found
        #expect(uploads.all.count == 1 && m.items[0].uploadId == nil)

        await m.send()?.value // uploads again and succeeds
        #expect(uploads.all.count == 2)
        if case .sent = m.phase {} else { Issue.record("expected sent, got \(m.phase)") }
    }

    @Test func cancelDeletesTheLocalCopies() throws {
        let w = workDir()
        let (m, _) = try make(workDir: w)
        m.load(ShareInput(text: "", items: [ShareItem(id: "1", file: try file(w, "1"), name: "a", size: 1)]))
        m.cancel()
        #expect(!FileManager.default.fileExists(atPath: w.path))
    }

    @Test func blockedConnectionStatesMapToShareErrors() {
        #expect(ShareModel.blockedMessage(.unauthorized) == L("share_error_unpaired"))
        #expect(ShareModel.blockedMessage(.identityChanged) == L("share_error_identity"))
        #expect(ShareModel.blockedMessage(.incompatible(serverApi: 0)) == L("share_error_update_desktop"))
        #expect(ShareModel.blockedMessage(.incompatible(serverApi: 99)) == L("share_error_update_app"))
        #expect(ShareModel.blockedMessage(.connected) == nil)
    }
}
