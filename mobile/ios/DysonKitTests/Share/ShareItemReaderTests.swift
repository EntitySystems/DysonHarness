import Foundation
import Testing
import UniformTypeIdentifiers
@testable import DysonKit

struct ShareItemReaderTests {
    private func tempDir() -> URL { FileManager.default.temporaryDirectory.appendingPathComponent("share-test-\(UUID().uuidString)") }

    private func write(_ bytes: Int, ext: String = "pdf", in dir: URL) throws -> URL {
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let url = dir.appendingPathComponent("src-\(UUID().uuidString).\(ext)")
        try Data(repeating: 7, count: bytes).write(to: url)
        return url
    }

    @Test func mergeTextPutsADifferentSubjectFirst() {
        #expect(ShareItemReader.mergeText(" body ", subject: "Title") == "Title\nbody")
        #expect(ShareItemReader.mergeText("same", subject: "same") == "same")
        #expect(ShareItemReader.mergeText(nil, subject: "Only") == "Only")
        #expect(ShareItemReader.mergeText("Only", subject: "  ") == "Only")
    }

    @Test func namesKeepOnlyTheLeafAndGetAnExtension() {
        #expect(ShareItemReader.leafName("a/b\\c.txt") == "c.txt")
        #expect(ShareItemReader.leafName("..") == "file" && ShareItemReader.leafName(nil) == "file")
        #expect(ShareItemReader.withExtension("IMG_1", type: .jpeg) == "IMG_1.jpeg")
        #expect(ShareItemReader.withExtension("a.pdf", type: .jpeg) == "a.pdf")
        #expect(ShareItemReader.withExtension("plain", type: nil) == "plain")
    }

    @Test func copyMarksTooLargeEmptyAndUnreadable() throws {
        let src = tempDir(), dest = tempDir()
        defer { try? FileManager.default.removeItem(at: src); try? FileManager.default.removeItem(at: dest) }

        let ok = ShareItemReader.copy(try write(10, in: src), name: "a.pdf", into: dest, id: "1", maxBytes: 10)
        #expect(ok.issue == nil && ok.size == 10 && ok.file == dest.appendingPathComponent("1"))
        #expect(FileManager.default.fileExists(atPath: dest.appendingPathComponent("1").path))

        let big = ShareItemReader.copy(try write(11, in: src), name: "b.pdf", into: dest, id: "2", maxBytes: 10)
        #expect(big.issue == .tooLarge && big.file == nil && big.size == 11)
        #expect(!FileManager.default.fileExists(atPath: dest.appendingPathComponent("2").path)) // never copied

        let empty = ShareItemReader.copy(try write(0, in: src), name: "c.pdf", into: dest, id: "3")
        #expect(empty.issue == .empty && empty.file == nil)

        #expect(ShareItemReader.copy(nil, name: "d", into: dest, id: "4").issue == .unreadable)
        #expect(ShareItemReader.copy(src.appendingPathComponent("missing"), name: "e", into: dest, id: "5").issue == .unreadable)
    }

    @MainActor
    @Test func readsTextUrlAndFilesAndMarksFilesOverEight() async throws {
        let src = tempDir(), dest = tempDir()
        defer { try? FileManager.default.removeItem(at: src); try? FileManager.default.removeItem(at: dest) }
        let item = NSExtensionItem()
        item.attributedTitle = NSAttributedString(string: "Subject")
        var providers = [
            NSItemProvider(item: "hello" as NSString, typeIdentifier: UTType.plainText.identifier),
            NSItemProvider(item: URL(string: "https://example.com/a")! as NSURL, typeIdentifier: UTType.url.identifier),
        ]
        for _ in 0..<9 { providers.append(try #require(NSItemProvider(contentsOf: try write(4, in: src)))) }
        item.attachments = providers
        var n = 0
        let input = await ShareItemReader.read([item], into: dest) { n += 1; return "id\(n)" }

        #expect(input.text == "Subject\nhello\nhttps://example.com/a")
        #expect(input.items.count == 9)
        #expect(input.items.prefix(8).allSatisfy { $0.issue == nil && $0.size == 4 && $0.name.hasSuffix(".pdf") && $0.file != nil })
        #expect(input.items[8].issue == .overCount && input.items[8].file == nil)
        let copied = try FileManager.default.contentsOfDirectory(atPath: dest.path)
        #expect(copied.count == 8)
    }
}
