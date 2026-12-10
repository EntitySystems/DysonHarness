import Foundation
import Testing
@testable import DysonKit

struct CommentFormatterTests {
    private struct Cases: Decodable {
        struct Comment: Decodable { var selection: String; var comment: String; var turnId: String?; var fromAgent: Bool? }
        struct Case: Decodable { var name: String; var planId: Int?; var sessionId: String?; var title: String?; var comments: [Comment]; var message: String }
        var cases: [Case]
    }

    private func items(_ c: Cases.Case) -> [CommentItem] {
        c.comments.enumerated().map { i, k in
            CommentItem(id: "\(i)", excerpt: CommentFormatter.excerpt(k.selection), text: k.comment.trimmingCharacters(in: .whitespacesAndNewlines),
                        turnId: k.turnId, fromAgent: k.fromAgent ?? false)
        }
    }

    @Test func planMessagesMatchTheSharedFixture() throws {
        let f: Cases = try TestFixtures.decode("plan-comment-message")
        #expect(f.cases.count >= 6)
        for c in f.cases {
            let id = try #require(c.planId)
            #expect(CommentFormatter.planMessage(planId: id, title: c.title, items: items(c)) == c.message, "\(c.name)")
        }
    }

    @Test func sessionMessagesMatchTheSharedFixture() throws {
        let f: Cases = try TestFixtures.decode("session-comment-message")
        #expect(f.cases.count >= 5)
        for c in f.cases {
            let id = try #require(c.sessionId)
            #expect(CommentFormatter.sessionMessage(sessionId: id, items: items(c)) == c.message, "\(c.name)")
        }
    }

    @Test func slugRules() {
        #expect(CommentFormatter.slug(nil) == "plan")
        #expect(CommentFormatter.slug("   ") == "plan")
        #expect(CommentFormatter.slug("!!!") == "plan")
        #expect(CommentFormatter.slug("Hello World") == "hello-world")
        #expect(CommentFormatter.slug("a__b..c  d") == "a-b-c-d")
        #expect(CommentFormatter.slug("-lead and trail-") == "lead-and-trail")
    }

    @Test func batchReplacesTheEditedItemInPlace() {
        let a = CommentItem(id: "1", excerpt: "x", text: "one"), b = CommentItem(id: "2", excerpt: "y", text: "two")
        let edit = CommentEditor(quote: "x", text: "  changed ", editingId: "1")
        #expect(CommentBatch.with([a, b], editor: edit).map(\.text) == ["changed", "two"])
        let add = CommentEditor(quote: "z", text: "three")
        #expect(CommentBatch.with([a, b], editor: add, newId: "3").map(\.id) == ["1", "2", "3"])
    }

    @Test func tooLongUsesTheSendLimit() {
        let short = CommentEditor(quote: "q", text: "short")
        #expect(!CommentBatch.tooLong(.plan(1), planTitle: "T", sessionId: "s", items: [], editor: short))
        let long = CommentEditor(quote: "q", text: String(repeating: "x", count: ComposerModel.maxMessageChars))
        #expect(CommentBatch.tooLong(.plan(1), planTitle: "T", sessionId: "s", items: [], editor: long))
        #expect(CommentBatch.tooLong(.session, planTitle: nil, sessionId: "s", items: [], editor: long))
    }
}
