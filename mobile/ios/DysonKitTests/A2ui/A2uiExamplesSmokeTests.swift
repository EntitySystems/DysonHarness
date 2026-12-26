import Foundation
import SwiftUI
import Testing
@testable import DysonKit

/// Renders every `a2ui-component-examples.json` entry (all 101; `ImageRenderer`, 390 pt wide): no crash and no S6.k1 unknown card
/// anywhere in the tree.
@MainActor
struct A2uiExamplesSmokeTests {
    private func examples() throws -> [String: JSONValue] {
        try #require(try TestFixtures.decode(JSONValue.self, "a2ui-component-examples").object)
    }

    @Test func everyExampleRenders() throws {
        let all = try examples()
        #expect(all.count == 101)
        for (name, example) in all.sorted(by: { $0.key < $1.key }) {
            #expect(A2uiRegistry.renderers[name] != nil, "\(name) has no renderer")
            let before = A2uiDiagnostics.unknownRenders
            // padding(1): an empty container (children: []) correctly draws 0 pt tall, and ImageRenderer gives nil for an empty image.
            let view = A2uiSurface(dto: example, turnId: "t", ctx: .preview).frame(width: 390).padding(1)
            let renderer = ImageRenderer(content: view)
            renderer.proposedSize = ProposedViewSize(width: 390, height: nil)
            #expect(renderer.uiImage != nil, "\(name) rendered nothing")
            #expect(A2uiDiagnostics.unknownRenders == before, "\(name) drew the unknown card")
        }
    }

    @Test func anUnknownNameDrawsTheUnsupportedCard() throws {
        let dto: JSONValue = .object(["surfaceId": .string("s"), "components": .array([
            .object(["id": .string("root"), "component": .string("NoSuchThing")]),
        ])])
        let before = A2uiDiagnostics.unknownRenders
        let renderer = ImageRenderer(content: A2uiSurface(dto: dto, turnId: "t", ctx: .inert).frame(width: 390))
        #expect(renderer.uiImage != nil)
        #expect(A2uiDiagnostics.unknownRenders == before + 1)
    }

    @Test func aTestRendererMapIsUsedAndDepthIsCapped() throws {
        // A self-nesting Box: the depth cap (16) ends the recursion.
        var count = 0
        let renderers: [String: A2uiRenderer] = ["Box": { n in
            count += 1
            return AnyView(VStack { Text(verbatim: "\(n.depth)"); n.render(n.child()) })
        }]
        let dto: JSONValue = .object(["surfaceId": .string("s"), "components": .array([
            .object(["id": .string("root"), "component": .string("Box"), "child": .string("root")]),
        ])])
        let renderer = ImageRenderer(content: A2uiSurface(dto: dto, turnId: "t", ctx: .inert, renderers: renderers).frame(width: 390))
        #expect(renderer.uiImage != nil)
        #expect(count == A2uiNode.maxDepth)
    }
}
