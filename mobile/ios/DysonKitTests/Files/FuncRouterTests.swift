import Foundation
import Testing
@testable import DysonKit

struct FuncRouterTests {
    @Test func routesEveryKind() {
        #expect(FuncRouter.route("open_plan:464") == .openPlan(464))
        #expect(FuncRouter.route("open_scratch:12") == .openScratch(12))
        #expect(FuncRouter.route("open_file:docs/remote/README.md") == .openFile("docs/remote/README.md"))
        #expect(FuncRouter.route("open_folder:docs") == .openFolder("docs"))
        #expect(FuncRouter.route("open_url:https://example.com/docs") == .openUrl(URL(string: "https://example.com/docs")!))
        #expect(FuncRouter.route("open_url:http://example.com") == .openUrl(URL(string: "http://example.com")!))
    }

    @Test func trimsAndNormalises() {
        #expect(FuncRouter.route("  open_plan: 5 ") == .openPlan(5))
        #expect(FuncRouter.route("open_file:a\\b.txt") == .openFile("a/b.txt"))
        #expect(FuncRouter.route("open_file:./a.txt") == .openFile("a.txt"))
        #expect(FuncRouter.route("open_folder:docs/") == .openFolder("docs"))
        #expect(FuncRouter.route("open_folder:.") == .openFolder(""))
    }

    @Test(arguments: [
        "javascript:alert(1)", "open_url:javascript:alert(1)", "open_url:ftp://x", "open_url:https://", "open_url:",
        "open_url:example.com", "open_url:file:///etc/passwd",
    ])
    func rejectsBadUrls(_ fn: String) { #expect(FuncRouter.route(fn) == nil) }

    @Test(arguments: [
        "open_file:../x", "open_file:a/../../x", "open_file:/etc/passwd", "open_file:C:\\x", "open_file:\\\\srv\\share", "open_file:",
        "open_file:.", "open_folder:../x", "open_folder:/", "open_folder:C:/",
    ])
    func rejectsBadPaths(_ fn: String) { #expect(FuncRouter.route(fn) == nil) }

    @Test(arguments: [
        "open_plan:12a", "open_plan:0", "open_plan:", "open_plan:-1", "open_scratch:-1", "open_scratch:1.5", "open_plan:99999999999999999999",
    ])
    func rejectsBadIds(_ fn: String) { #expect(FuncRouter.route(fn) == nil) }

    @Test func unknownIsNil() {
        for fn: String? in ["rebuild_index", "OPEN_PLAN:1", "", "   ", nil] { #expect(FuncRouter.route(fn) == nil) }
    }

    @Test func liveNeedsPhone() {
        #expect(FuncRouter.live(ActionDto(label: "a", fn: "open_plan:1", runsOn: "pc")) == nil)
        #expect(FuncRouter.live(ActionDto(label: "a", fn: "open_plan:1", runsOn: "watch")) == nil)
        #expect(FuncRouter.live(ActionDto(label: "a", fn: "open_plan:1", runsOn: "phone")) == .openPlan(1))
    }

    @Test func actionsFixture() throws {
        let v = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-event-turn-upserted-actions"))
        let turn = try #require(v.array?[1]).decoded(TurnDto.self)
        #expect(turn.actions.count == 8)
        let live = turn.actions.map(FuncRouter.live)
        #expect(live[0...4].allSatisfy { $0 != nil })
        #expect(live[5...7].allSatisfy { $0 == nil })
        #expect(live[3] == .openFolder(""))
    }
}
