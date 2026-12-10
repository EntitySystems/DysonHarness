import Foundation
import Testing
@testable import DysonKit

/// XCTest twin of the desktop `A2uiMobileParityTests` (rules/rules_a2ui_mobile_parity.md): every catalog component has a renderer
/// (or is listed for Part 6), every icon is mapped, every built-in func prefix routes.
@MainActor
struct A2uiCatalogTests {
    struct Catalog: Decodable {
        var components: [String]
        var functions: [String]
        var funcPrefixes: [String]
        var icons: [String]
    }

    private func catalog() throws -> Catalog { try TestFixtures.decode("a2ui-catalog") }

    @Test func registryPlusPendingPart6IsTheCatalog() throws {
        let names = Set(try catalog().components)
        let registered = Set(A2uiRegistry.renderers.keys)
        #expect(registered.isDisjoint(with: A2uiRegistry.pendingPart6), "registered and pending: \(registered.intersection(A2uiRegistry.pendingPart6).sorted())")
        #expect(registered.union(A2uiRegistry.pendingPart6).subtracting(names).sorted() == [], "not in the catalog")
        #expect(names.subtracting(registered).subtracting(A2uiRegistry.pendingPart6).sorted() == [], "no renderer")
    }

    @Test func pendingPart6HoldsTheFortyTwoLaterNames() throws {
        #expect(A2uiRegistry.pendingPart6.count == 42)
        #expect(A2uiRegistry.pendingPart6.isSubset(of: Set(try catalog().components)))
    }

    @Test func everyIconHasAnExplicitSymbol() throws {
        let icons = try catalog().icons
        #expect(icons.filter { !A2uiIcons.has($0) } == [])
        #expect(Set(A2uiIcons.map.keys) == Set(icons))
        #expect(A2uiIcons.symbol("help") == A2uiIcons.fallback && A2uiIcons.symbol(nil) == A2uiIcons.fallback)
    }

    @Test func funcPrefixesAreTheFuncRouterPrefixes() throws {
        let samples = [
            "open_plan:": "7", "open_scratch:": "3", "open_file:": "docs/a.md", "open_folder:": "docs", "open_url:": "https://example.com",
        ]
        let prefixes = try catalog().funcPrefixes
        #expect(Set(prefixes) == Set(samples.keys))
        for p in prefixes { #expect(FuncRouter.route(p + (samples[p] ?? "")) != nil, "\(p) does not route") }
        #expect(FuncRouter.route("rebuild_index") == nil)
    }
}
