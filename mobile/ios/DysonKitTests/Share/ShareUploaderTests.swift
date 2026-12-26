import Foundation
import Testing
@testable import DysonKit

struct ShareUploaderTests {
    private func tempFile(_ bytes: String = "hello") throws -> URL {
        let url = FileManager.default.temporaryDirectory.appendingPathComponent("upload-\(UUID().uuidString)")
        try Data(bytes.utf8).write(to: url)
        return url
    }

    @Test func postsTheFileWithBearerAndLeafName() async throws {
        let file = try tempFile()
        defer { try? FileManager.default.removeItem(at: file) }
        let transport = FakeTransport { _ in .json(201, #"{"uploadId":"u1","fileName":"a b+c.pdf","size":5}"#) }
        let http = HttpClient(address: "10.0.0.2", port: 47100, transport: transport)

        let r = await http.upload(fileURL: file, fileName: "a b+c.pdf", token: "dyson1.t")

        #expect(r == .ok(UploadDto(uploadId: "u1", fileName: "a b+c.pdf", size: 5)))
        let req = try #require(transport.requests.first)
        #expect(req.httpMethod == "POST")
        #expect(req.url?.path == "/api/remote/uploads")
        #expect(req.url?.absoluteString.hasSuffix("/api/remote/uploads?fileName=a%20b%2Bc.pdf") == true)
        let fileName = URLComponents(url: try #require(req.url), resolvingAgainstBaseURL: false)?.queryItems?.first { $0.name == "fileName" }?.value
        #expect(fileName == "a b+c.pdf")
        #expect(req.value(forHTTPHeaderField: "Authorization") == "Bearer dyson1.t")
        #expect(req.value(forHTTPHeaderField: "Content-Type") == "application/octet-stream")
        #expect(req.timeoutInterval >= 120)
        #expect(req.httpBody == Data("hello".utf8)) // the fake transport's default upload reads the file
    }

    @Test func mapsOldDesktopTooLargeBadFileAndUnauthorized() async throws {
        let file = try tempFile()
        defer { try? FileManager.default.removeItem(at: file) }
        func run(_ status: Int, _ body: String = "") async -> ApiResult<UploadDto> {
            await HttpClient(address: "h", port: 1, transport: FakeTransport { _ in .json(status, body) })
                .upload(fileURL: file, fileName: "x", token: "t")
        }
        #expect(await run(404) == .notFound)
        if case .httpError(413, _) = await run(413, #"{"title":"too_large"}"#) {} else { Issue.record("413") }
        if case .httpError(400, _) = await run(400, #"{"title":"bad_name"}"#) {} else { Issue.record("400") }
        if case .unauthorized = await run(401) {} else { Issue.record("401") }
        if case .rateLimited = await run(429) {} else { Issue.record("429") }
        #expect(await run(201, "{}") == .serverError) // a 201 without uploadId does not decode
        #expect(ShareModel.uploadMessage(await run(404)) == L("share_error_update_desktop"))
        #expect(ShareModel.uploadMessage(await run(413)) == L("share_error_too_large"))
        #expect(ShareModel.uploadMessage(await run(400)) == L("share_error_bad_file"))
        #expect(ShareModel.uploadMessage(await run(401)) == L("share_error_unpaired"))
        #expect(ShareModel.uploadMessage(await run(429)) == L("share_error_too_many"))
        #expect(ShareModel.uploadMessage(.unreachable) == L("share_error_offline"))
        #expect(ShareModel.uploadMessage(.pinMismatch) == L("share_error_identity"))
    }

    @Test func transportFailureIsUnreachable() async throws {
        let file = try tempFile()
        defer { try? FileManager.default.removeItem(at: file) }
        let http = HttpClient(address: "h", port: 1, transport: FakeTransport { _ in throw URLError(.timedOut) })
        #expect(await http.upload(fileURL: file, fileName: "x", token: "t") == .unreachable)
        let missing = FileManager.default.temporaryDirectory.appendingPathComponent("missing-\(UUID().uuidString)")
        #expect(await HttpClient(address: "h", port: 1, transport: FakeTransport { _ in .json(201, "") })
            .upload(fileURL: missing, fileName: "x", token: "t") == .unreachable)
    }

    @MainActor
    @Test func uploadAllSkipsUploadedItemsAndStopsAtTheFirstFailure() async {
        let names = Box<String>()
        let items = [
            ShareItem(id: "1", file: URL(fileURLWithPath: "/tmp/1"), name: "one", size: 1, uploadId: "done"),
            ShareItem(id: "2", file: URL(fileURLWithPath: "/tmp/2"), name: "two", size: 1),
            ShareItem(id: "3", file: URL(fileURLWithPath: "/tmp/3"), name: "three", size: 1),
            ShareItem(id: "4", file: URL(fileURLWithPath: "/tmp/4"), name: "four", size: 1),
        ]
        var progress: [Int] = []
        var uploaded: [String: String] = [:]
        let failure = await ShareUploader.uploadAll(items, upload: { _, name in
            names.append(name)
            return name == "three" ? .httpError(code: 413, problem: nil) : .ok(UploadDto(uploadId: "u-\(name)", fileName: name, size: 1))
        }, progress: { i, n in progress.append(i); #expect(n == 4) }, uploaded: { uploaded[$0] = $1 })

        #expect(names.all == ["two", "three"])
        #expect(progress == [1, 2])
        #expect(uploaded == ["2": "u-two"])
        if case .httpError(413, _)? = failure {} else { Issue.record("expected the 413") }
    }
}
