import Foundation
import Testing
@testable import DysonKit

@MainActor
struct FilesModelTests {
    private func fixture(_ name: String) throws -> JSONValue {
        try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data(name))
    }

    private func model(_ repo: RemoteRepository?) -> FilesModel {
        FilesModel(workDirectoryId: "w1", hostId: { "h" }, repository: { repo }, mediaClient: { nil })
    }

    @Test(arguments: ["hub-work-file-text", "hub-work-file-image", "hub-work-file-video", "hub-work-file-binary", "hub-work-file-unplayable"])
    func openFileLoadsEveryKind(_ name: String) async throws {
        let reply = try fixture(name)
        let expected = try reply.decoded(WorkFileDto.self)
        let (repo, calls) = makeRepo { _, _ in reply }
        let m = model(repo)
        m.openFile(expected.relativePath)
        #expect(m.isLoading(.openFile(expected.relativePath)))
        #expect(await eventually { m.file?.file.value != nil })
        let f = try #require(m.file?.file.value)
        #expect(f == expected && f.kind == expected.kind && f.mediaToken == expected.mediaToken && f.textTruncated == expected.textTruncated)
        #expect(calls.all == [Call(target: "GetWorkFile", args: [.string("w1"), .string(expected.relativePath)])])
        #expect(!m.isLoading(.openFile(expected.relativePath)))
    }

    @Test func folderListsAndNavigates() async throws {
        let docs = try fixture("hub-work-directory-entries")
        let (repo, calls) = makeRepo { _, a in a[1] == .string("docs") ? docs : .object(["relativePath": a[1], "entries": .array([])]) }
        let m = model(repo)
        m.open(.openFolder(""))
        #expect(await eventually { m.directory?.listing.value != nil })
        m.navigate("docs")
        #expect(await eventually { m.directory?.listing.value?.entries.count == 3 })
        #expect(m.directory?.listing.value?.parent == "")
        m.navigate("docs/remote")
        #expect(await eventually { m.directory?.path == "docs/remote" && m.directory?.listing.value != nil })
        #expect(calls.all.map(\.args) == [[.string("w1"), .string("")], [.string("w1"), .string("docs")], [.string("w1"), .string("docs/remote")]])
        #expect(calls.all.allSatisfy { $0.target == "ListWorkDirectoryEntries" })
    }

    @Test func fileOverDirectoryKeepsDirectory() async throws {
        let docs = try fixture("hub-work-directory-entries")
        let text = try fixture("hub-work-file-text")
        let (repo, _) = makeRepo { t, _ in t == "GetWorkFile" ? text : docs }
        let m = model(repo)
        m.openDirectory("docs")
        #expect(await eventually { m.directory?.listing.value != nil })
        m.openFile("docs/README.md")
        #expect(await eventually { m.file?.file.value != nil })
        #expect(m.directory?.path == "docs")
        m.closeFile()
        #expect(m.file == nil && m.directory != nil)
    }

    @Test func scratchFixture() async throws {
        let s = try fixture("hub-scratch-file")
        let (repo, calls) = makeRepo { _, _ in s }
        let m = model(repo)
        m.open(.openScratch(12))
        #expect(await eventually { m.scratch?.scratch.value != nil })
        #expect(m.scratch?.scratch.value?.title == "Build notes")
        #expect(calls.all == [Call(target: "GetScratchFile", args: [.string("w1"), .int(12)])])
    }

    @Test func planLoadsAndRouteIsLoading() async throws {
        let (repo, calls) = makeRepo { _, _ in
            .object(["id": .int(464), "title": .string("Mobile files"), "status": .string("Building"), "updatedUtc": .string("2026-12-07T08:00:00Z"), "markdown": .string("# Plan")])
        }
        let m = model(repo)
        m.open(.openPlan(464))
        #expect(m.isLoading(.openPlan(464)) && !m.isLoading(.openPlan(1)))
        #expect(await eventually { m.plan?.plan.value?.markdown == "# Plan" })
        #expect(calls.all == [Call(target: "GetPlan", args: [.string("w1"), .int(464)])])
    }

    @Test func openUrlMakesNoCall() async throws {
        let (repo, calls) = makeRepo()
        let m = model(repo)
        m.open(.openUrl(URL(string: "https://example.com")!))
        #expect(!m.isLoading(.openUrl(URL(string: "https://example.com")!)))
        try await Task.sleep(for: .milliseconds(20))
        #expect(calls.all.isEmpty && m.file == nil && m.directory == nil && m.scratch == nil && m.plan == nil)
    }

    @Test func missingMethodIsUnavailable() async throws {
        let (repo, _) = makeRepo { _, _ in throw HubError.server("Failed to invoke 'GetWorkFile'. Method does not exist.") }
        let m = model(repo)
        m.openFile("a.txt")
        m.openDirectory("")
        m.openScratch(1)
        m.openPlan(1)
        #expect(await eventually {
            m.file?.file == .failed(.unavailable) && m.directory?.listing == .failed(.unavailable)
                && m.scratch?.scratch == .failed(.unavailable) && m.plan?.plan == .failed(.unavailable)
        })
    }

    @Test func serverErrorKeepsTheDetail() async throws {
        let (repo, _) = makeRepo { _, _ in
            throw HubError.server("An unexpected error occurred invoking 'GetWorkFile' on the server. HubException: file_not_found")
        }
        let m = model(repo)
        m.openFile("gone.txt")
        #expect(await eventually { m.file?.file == .failed(.server("file_not_found")) })
        #expect(FilesError.server("file_not_found").text == "file_not_found")
        #expect(FilesError.detail("HubException: path_outside_work_directory.") == "path_outside_work_directory")
    }

    @Test func offlineWithoutRepositoryOrClosed() async throws {
        let m = model(nil)
        m.openFile("a.txt")
        #expect(await eventually { m.file?.file == .failed(.offline) })
        let (repo, _) = makeRepo { _, _ in throw HubError.closed }
        let m2 = model(repo)
        m2.openScratch(3)
        #expect(await eventually { m2.scratch?.scratch == .failed(.offline) })
    }

    @Test func closeDropsLateResult() async throws {
        let text = try fixture("hub-work-file-text")
        let (repo, _) = makeRepo { _, _ in text }
        let m = model(repo)
        m.openFile("src/Harness/Harness.Engine/Big.cs")
        m.closeFile()
        try await Task.sleep(for: .milliseconds(50))
        #expect(m.file == nil)
    }

    @Test func newerOpenWins() async throws {
        let (repo, _) = makeRepo { _, a in
            .object(["relativePath": a[1], "fileName": .string("x"), "kind": .string("binary"), "size": .int(1)])
        }
        let m = model(repo)
        m.openFile("a.bin")
        m.openFile("b.bin")
        #expect(await eventually { m.file?.file.value != nil })
        #expect(m.file?.path == "b.bin" && m.file?.file.value?.relativePath == "b.bin")
    }

    @Test func refreshTokenUpdatesTheViewer() async throws {
        let image = try fixture("hub-work-file-image")
        let (repo, calls) = makeRepo { _, _ in image }
        let m = model(repo)
        m.openFile("photos/garden.jpg")
        #expect(await eventually { m.file?.file.value != nil })
        let fresh = await m.refreshToken("photos/garden.jpg")
        #expect(fresh?.mediaToken == m.file?.file.value?.mediaToken && fresh?.mediaToken != nil)
        #expect(calls.all.count == 2 && calls.all.allSatisfy { $0.target == "GetWorkFile" })
    }

    @Test func helpers() {
        #expect(FilesModel.leaf("docs/remote/README.md") == "README.md")
        #expect(FilesModel.leaf("a\\b.txt") == "b.txt")
        #expect(FilesModel.leaf("top") == "top")
        #expect(DirectorySheet.meta(WorkDirectoryEntryDto(name: "d", relativePath: "d", isDirectory: true, size: nil, modifiedUtc: "2026-12-07T08:00:00Z")) == "2026-12-07")
        #expect(DirectorySheet.meta(WorkDirectoryEntryDto(name: "e", relativePath: "e", isDirectory: false, size: nil, modifiedUtc: nil)) == nil)
        #expect(MediaPlayerView.clock(0) == "0:00" && MediaPlayerView.clock(75.9) == "1:15" && MediaPlayerView.clock(.nan) == "0:00")
    }
}
