import Foundation
import Testing
@testable import DysonKit

struct Call: Sendable, Equatable {
    var target: String
    var args: [JSONValue]
}

/// A repository over a recording `invoke`; `reply` answers per target (nil = a void completion).
@MainActor
func makeRepo(
    bus: AppEventBus = AppEventBus(), calls: Box<Call> = Box<Call>(),
    reply: @escaping @Sendable (String, [JSONValue]) throws -> JSONValue? = { _, _ in nil }
) -> (RemoteRepository, Box<Call>) {
    let repo = RemoteRepository(hostId: "h", bus: bus, invoke: { t, a in
        calls.append(Call(target: t, args: a))
        return try reply(t, a)
    })
    return (repo, calls)
}

@MainActor
struct RepositoryCallTests {
    @Test func positionalArgumentsWithExplicitNulls() async throws {
        let (repo, calls) = makeRepo { t, _ in
            t == "GetConversation" ? .object(["turns": .array([]), "hasMore": .bool(false)]) : nil
        }
        _ = try await repo.getConversation("s1", beforeTurnId: nil, sinceTurnId: "t9", limit: nil)
        _ = try await repo.getConversation("s1", beforeTurnId: "t1", sinceTurnId: nil, limit: 50)
        try await repo.cancelPrompt("s1")
        try await repo.answerQuestion("s1", questionId: "q", selected: ["a"], customText: nil)
        #expect(calls.all[0].args == [.string("s1"), .null, .string("t9"), .null])
        #expect(calls.all[1].args == [.string("s1"), .string("t1"), .null, .int(50)])
        #expect(calls.all[2] == Call(target: "CancelPrompt", args: [.string("s1")]))
        #expect(calls.all[3].args == [.string("s1"), .string("q"), .array([.string("a")]), .null])
    }

    @Test func sendPromptWithImagesMatchesFixtureShape() async throws {
        let fixture = try JSONDecoder().decode(JSONValue.self, from: TestFixtures.data("hub-send-prompt-images-args"))
        let (repo, calls) = makeRepo { _, _ in .object(["turnId": .string("t"), "queued": .bool(false)]) }
        _ = try await repo.sendPromptWithImages(
            "s", text: nil, clientMessageId: "m",
            images: [ImageUploadDto(fileName: "photo-1.jpg", dataBase64: "QUJD"), ImageUploadDto(fileName: nil, dataBase64: "REVG")])
        let args = try #require(calls.all.first?.args)
        #expect(args.count == 4 && args[1] == .null && args[2] == .string("m"))
        let images = try #require(args[3].array)
        #expect(images[0].object?["fileName"] == .string("photo-1.jpg") && images[0].object?["dataBase64"] == .string("QUJD"))
        #expect(images[1].object?.keys.sorted() == ["dataBase64"])
        // Same shape as the shared fixture: [sessionId, text, clientMessageId, [{fileName?, dataBase64}]].
        let shape = try #require(fixture.array)
        #expect(shape.count == 4 && shape[3].array?.first?.object?["dataBase64"] != nil)
    }

    @Test func voidCallsIgnoreTheResult() async throws {
        let (repo, _) = makeRepo { _, _ in .string("whatever") }
        try await repo.subscribe("s")
        try await repo.cancelPrompt("s")
    }

    @Test func subscribeIsRefcountedPerOwner() async throws {
        let (repo, calls) = makeRepo()
        final class Owner {}
        let a = Owner(), b = Owner()
        try await repo.subscribe("s", owner: a)
        try await repo.subscribe("s", owner: b)
        try await repo.unsubscribe("s", owner: a) // b still holds it: nothing sent
        #expect(calls.all.map(\.target) == ["Subscribe", "Subscribe"])
        try await repo.unsubscribe("s", owner: b)
        #expect(calls.all.map(\.target) == ["Subscribe", "Subscribe", "Unsubscribe"])
    }

    @Test func hubErrorHelpers() {
        #expect(HubError.server("Method does not exist").isMissingMethod)
        #expect(HubError.server("An unexpected error: model_switch_unsupported").isModelSwitchUnsupported)
        #expect(HubError.server("HubException: question already answered").isAlreadyAnswered)
        #expect(!HubError.closed.isAlreadyAnswered)
    }

    @Test func fakeHubIsStatefulAndRoutesPushes() async throws {
        let bus = AppEventBus()
        let repo = RemoteRepository.fake(hostId: "h", bus: bus, workDirectories: [])
        let events = bus.subscribe(Topics.session("s-plan"))
        let sessions = try await repo.listSessions("w1")
        #expect(sessions.contains { $0.id == "meta-w1" && $0.isMetaAgent })
        #expect((try await repo.openMetaSession("w2")).id == "meta-w2")
        let r = try await repo.sendPrompt("s-plan", text: "hello", clientMessageId: "m1")
        #expect(!r.queued && r.clientMessageId == "m1")
        var it = events.makeAsyncIterator()
        if case .turnUpserted(_, let t)? = await it.next() { #expect(t.clientMessageId == "m1" && t.instruction == "hello") } else { Issue.record("no TurnUpserted") }
        let second = try await repo.sendPrompt("s-plan", text: "again", clientMessageId: "m2")
        #expect(second.queued)
        await #expect(throws: HubError.server("unknown_turn")) { _ = try await repo.getConversation("s-plan", beforeTurnId: "nope") }
        await #expect(throws: HubError.server("not_in_fake_mode")) { try await repo.callVoid("Nope") }
    }
}
