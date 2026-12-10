import Foundation
import Testing
@testable import DysonKit

/// Pure logic of the Media and Dyson groups (Part 6 slice W3): C37 decorations, link funcs, remote-url gate, directory maths,
/// tree layout, pipeline polling and the SubagentTasks card.
struct A2uiMediaDysonTests {
    private func json(_ s: String) throws -> JSONValue { try JSONDecoder().decode(JSONValue.self, from: Data(s.utf8)) }

    @Test func mediaDecorationsParseOrAreNil() throws {
        let props = try #require(try json("""
            {"@media":{"token":"t1","contentType":"image/png","size":2048,"kind":"image","etag":"e"},"@mediaError":"too big"}
            """).object)
        let m = try #require(A2uiMediaMath.media(props))
        #expect(m.token == "t1" && m.size == 2048 && m.etag == "e")
        #expect(A2uiMediaMath.mediaError(props) == "too big")
        #expect(A2uiMediaMath.media(["@media": .string("x")]) == nil)
        #expect(A2uiMediaMath.media(["@media": .object(["size": .int(1)])]) == nil)
        #expect(A2uiMediaMath.media([:]) == nil)

        let gallery = try #require(try json("""
            {"@media":{"a.png":{"token":"ta","contentType":"image/png","size":1,"kind":"image"}},"@mediaError":{"b.png":"gone"}}
            """).object)
        #expect(A2uiMediaMath.media(gallery, key: "a.png")?.token == "ta")
        #expect(A2uiMediaMath.media(gallery, key: "b.png") == nil)
        #expect(A2uiMediaMath.mediaError(gallery, key: "b.png") == "gone")
    }

    @Test func linksOnlyBecomeSafeFuncs() {
        #expect(A2uiMediaMath.linkFunc("open_plan:3") == "open_plan:3")
        #expect(A2uiMediaMath.linkFunc(" https://example.com ") == "open_url:https://example.com")
        #expect(A2uiMediaMath.linkFunc("javascript:alert(1)") == "")
        #expect(A2uiMediaMath.linkFunc("") == "")
        #expect(A2uiMediaMath.host("https://Example.com/x") == "example.com")
        #expect(A2uiMediaMath.host("", domain: "Example.org") == "example.org")
        #expect(A2uiMediaMath.host("javascript:x") == nil)
        #expect(A2uiMediaMath.initial("  ?bob") == "B")
        #expect(A2uiMediaMath.initial(nil) == "?")
        #expect(A2uiMediaMath.size(512) == "512 B")
        #expect(A2uiMediaMath.size(1536) == "1.5 KB")
        #expect(A2uiMediaMath.size(2048) == "2.0 KB")
    }

    @Test func imageHeightAndStars() {
        #expect(A2uiMediaMath.imageHeight(50, variant: "") == 120)
        #expect(A2uiMediaMath.imageHeight(5000, variant: "") == 800)
        #expect(A2uiMediaMath.imageHeight(nil, variant: "avatar") == 48)
        #expect(A2uiMediaMath.imageHeight(nil, variant: "zzz") == 240)
        #expect(A2uiMediaMath.stars(4.3) == 4.5)
        #expect(A2uiMediaMath.stars(9) == 5)
        #expect(A2uiMediaMath.stars(nil) == nil)
        #expect(A2uiMediaMath.starsText(4) == "4")
        #expect(A2uiMediaMath.starsText(4.5) == "4.5")
    }

    @Test func entityActionsAreCappedAtThreeObjects() throws {
        let v = try json(#"[{"label":"a"},{"label":"b"},"x",{"label":"c"},{"label":"d"}]"#)
        let actions = A2uiMediaMath.entityActions(v)
        #expect(actions.count == 3)
        #expect(actions.last?["label"] == .string("c"))
        #expect(A2uiMediaMath.entityActions(nil).isEmpty)
    }

    @Test func playableUrlAcceptsOnlyPublicHttpHosts() {
        #expect(A2uiMediaMath.playableUrl("https://example.com/a.mp3") == "https://example.com/a.mp3")
        #expect(A2uiMediaMath.playableUrl("open_url:https://example.com/a") == "https://example.com/a")
        #expect(A2uiMediaMath.playableUrl("http://8.8.8.8/a") == "http://8.8.8.8/a")
        let rejected = [
            "http://localhost/a", "http://127.0.0.1/a", "http://192.168.1.2/a", "http://10.0.0.1/a", "http://172.16.0.1/a",
            "http://169.254.1.1/a", "http://100.64.0.1/a", "http://127.1/a", "http://0177.0.0.1/a", "http://010.0.0.1/a",
            "http://0x7f.0.0.1/a", "http://printer.local/a", "http://intranet/a", "http://nas.home.arpa/a", "http://[::1]/a",
            "https://user:pw@example.com/a", "ftp://example.com/a", "file:///etc/passwd", "javascript:alert(1)", "", "not a url",
        ]
        for url in rejected { #expect(A2uiMediaMath.playableUrl(url) == nil, "\(url)") }
        #expect(!A2uiMediaMath.isLoadableUrl("http://example.com/a.png"))
        #expect(A2uiMediaMath.isLoadableUrl("https://example.com/a.png"))
        #expect(!A2uiMediaMath.isLoadableUrl("https://192.168.0.1/a.png"))
    }

    @Test func remoteHostsAreDistinctLoadableHosts() {
        let items = ["https://a.com/1.png", "https://a.com/2.png", "http://b.com/3.png", "img/local.png", "https://c.org/4.png"]
            .map { A2uiTextMath.galleryItem(string: $0, fields: [:]) }
        #expect(A2uiMediaMath.remoteHosts(items) == ["a.com", "c.org"])
    }

    @Test func directoryMaths() {
        #expect(A2uiMediaMath.dirKey(".") == "")
        #expect(A2uiMediaMath.dirKey("/a/b/") == "a/b")
        #expect(A2uiMediaMath.dirRows(nil) == 6)
        #expect(A2uiMediaMath.dirRows(0) == 2)
        #expect(A2uiMediaMath.dirRows(5000) == 26)
        #expect(A2uiMediaMath.dirBack(parent: "docs", root: "docs/sub") == "docs/sub")
        #expect(A2uiMediaMath.dirBack(parent: "docs/sub", root: "docs/sub") == "docs/sub")
        #expect(A2uiMediaMath.dirBack(parent: "docs/sub/x", root: "docs/sub") == "docs/sub/x")
        #expect(A2uiMediaMath.dirBack(parent: "docs/subway", root: "docs/sub") == "docs/sub")
        #expect(A2uiMediaMath.dirBack(parent: nil, root: "") == "")
        let file = WorkDirectoryEntryDto(name: "a.txt", relativePath: "a.txt", isDirectory: false, size: 1536, modifiedUtc: "2026-01-02T03:04:05Z")
        #expect(A2uiMediaMath.entryMeta(file) == "1.5 KB · 2026-01-02 03:04")
    }

    // MARK: TreeDiagram

    private let tree = #"[{"id":"a","title":"A","children":[{"id":"b","title":"B"},{"id":"c","title":"C","tags":[{"label":"x","color":"red"},{"label":"y","color":"odd"}]}]}]"#

    @Test func treeLayoutVertical() throws {
        let l = TreeLayoutBuilder.build(try json(tree), horizontal: false)
        #expect(l.message == nil)
        let byId = Dictionary(uniqueKeysWithValues: l.cards.map { ($0.id, $0) })
        #expect(byId["b"]?.x == 0 && byId["c"]?.x == 216 && byId["a"]?.x == 108)
        #expect(byId["b"]?.y == 152 && byId["a"]?.y == 0)
        #expect(l.width == 416 && l.height == 264)
        #expect(l.links.count == 2)
        #expect(byId["c"]?.tags.map(\.color) == ["red", "accent"])
    }

    @Test func treeLayoutHorizontalAndEmpty() throws {
        let l = TreeLayoutBuilder.build(try json(tree), horizontal: true)
        let byId = Dictionary(uniqueKeysWithValues: l.cards.map { ($0.id, $0) })
        #expect(byId["b"]?.x == 240 && byId["a"]?.y == 64)
        #expect(TreeLayoutBuilder.build(nil, horizontal: false).message == "Empty tree.")
        #expect(TreeLayoutBuilder.build(try json("[]"), horizontal: true).cards.isEmpty)
    }

    // MARK: PipelineRun

    @Test func pipelineFixtureDecodes() throws {
        let card = try TestFixtures.decode(PipelineCardDto.self, "hub-pipeline-card")
        #expect(card.isActive && card.groups.count == 2)
        let run = try #require(card.groups[0].run)
        #expect(run.header == "CI #345 · attempt 2" && run.openFunc == "open_url:https://github.com/example/repo/actions/runs/12")
        #expect(card.groups[0].jobs.count == 2 && card.groups[0].hiddenJobs == 3)
        #expect(card.groups[1].run == nil && card.groups[1].jobs.first?.message == "Job 999 not found")
    }

    private struct Boom: Error {}

    @Test func pollingStopsOnlyOnAnInactiveSnapshot() {
        #expect(PipelineCardModel.shouldPoll(after: .success(PipelineCardDto(message: nil, groups: [], isActive: true))))
        #expect(!PipelineCardModel.shouldPoll(after: .success(PipelineCardDto(message: nil, groups: [], isActive: false))))
        #expect(PipelineCardModel.shouldPoll(after: .failure(Boom())))
    }

    @MainActor @Test func pollFetchesUntilInactive() async {
        let model = PipelineCardModel()
        var fetches = 0
        var sleeps: [Duration] = []
        await model.poll(
            fetch: {
                fetches += 1
                return PipelineCardDto(message: "\(fetches)", groups: [], isActive: fetches < 3)
            },
            sleep: { sleeps.append($0) })
        #expect(fetches == 3)
        #expect(sleeps == [.seconds(10), .seconds(10)])
        #expect(model.card?.message == "3" && model.card?.isActive == false)
    }

    @MainActor @Test func failedFetchKeepsThePreviousCard() async {
        let model = PipelineCardModel()
        var fetches = 0
        await model.poll(
            fetch: {
                fetches += 1
                switch fetches {
                case 1: return PipelineCardDto(message: "first", groups: [], isActive: true)
                case 2: throw Boom()
                default: return PipelineCardDto(message: "last", groups: [], isActive: false)
                }
            },
            sleep: { _ in
                #expect(fetches != 2 || model.card?.message == "first")
            })
        #expect(fetches == 3)
        #expect(model.card?.message == "last")
    }

    // MARK: SubagentTasks

    private let agents = [
        AgentNodeDto(
            id: "a-1", subagentId: 3, agentMode: "Drone", title: "  ", status: "Active", isRunning: true, modelLabel: nil,
            activity: nil, todoDone: 1, todoTotal: 4,
            children: [AgentNodeDto(
                id: "a-2", subagentId: 4, agentMode: "Explore", title: "Kid", status: "Stopped", isRunning: false, modelLabel: nil,
                activity: nil, todoDone: nil, todoTotal: nil, children: [])]),
    ]

    @Test func subagentCardRowsAndNotes() throws {
        guard case .row(let row) = SubagentCard.build(agents, 3) else { Issue.record("expected a row"); return }
        #expect(row.title == "Agent" && row.pill == "1/4" && row.isRunning && row.openId == "a-1" && row.children.count == 1)
        #expect(SubagentCard.build(agents, 4) == .note(agentId: 4, stopped: true))
        #expect(SubagentCard.build(agents, 9) == .note(agentId: 9, stopped: false))
        #expect(SubagentCard.find(agents, 4)?.title == "Kid")
        #expect(SubagentCard.find([], 1) == nil)
    }

    /// Bug review: gallery urls keep their query in the image cache key (different images), chat urls drop it (presigned).
    @Test func galleryAndChatCacheKeys() throws {
        let u = try #require(URL(string: "https://x.com/img?id=1"))
        #expect(ChatImageLoader.cacheKey(u) == "https://x.com/img")
        #expect(A2uiMediaMath.isLoadableUrl("https://x.com/img?id=1"))
        #expect(!A2uiMediaMath.isLoadableUrl("https://192.168.1.2/a.png"))
        #expect(!A2uiMediaMath.isLoadableUrl("http://x.com/a.mp3"))
    }
}
