import Foundation
import Testing
@testable import DysonKit

struct PlanBuildTests {
    private struct Cases: Decodable {
        struct Case: Decodable { var name: String; var planId: Int; var title: String?; var message: String }
        var cases: [Case]
    }

    @Test func matchesSharedFixture() throws {
        let f: Cases = try TestFixtures.decode("plan-build-message")
        #expect(f.cases.count >= 5)
        for c in f.cases { #expect(formatBuildPrompt(planId: c.planId, title: c.title) == c.message, "\(c.name)") }
    }
}
