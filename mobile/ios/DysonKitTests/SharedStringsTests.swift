import Foundation
import Testing
@testable import DysonKit

/// Localizable.xcstrings must hold exactly the keys of mobile/strings/v1/strings.json with the same English copy
/// (`{N}` there is `%N$@` here). Regenerate with `python3 scripts/gen-xcstrings.py`.
struct SharedStringsTests {
    private final class Marker {}

    private func sharedStrings() throws -> [String: String] {
        let url = try #require(Bundle(for: Marker.self).url(forResource: "strings", withExtension: "json", subdirectory: "strings/v1"))
        return try JSONDecoder().decode([String: String].self, from: Data(contentsOf: url))
    }

    private func compiledStrings() throws -> [String: String] {
        let url = try #require(DysonKitBundle.bundle.url(forResource: "Localizable", withExtension: "strings"))
        return try #require(NSDictionary(contentsOf: url) as? [String: String])
    }

    @Test func keySetsMatchBothWays() throws {
        let shared = try sharedStrings()
        let compiled = try compiledStrings()
        #expect(Set(shared.keys).subtracting(compiled.keys).sorted() == [])
        #expect(Set(compiled.keys).subtracting(shared.keys).sorted() == [])
    }

    @Test func englishValuesMatch() throws {
        let compiled = try compiledStrings()
        for (key, value) in try sharedStrings() {
            let back = (compiled[key] ?? "")
                .replacing(/%(\d)\$@/) { "{\($0.1)}" }
                .replacingOccurrences(of: "%%", with: "%")
            #expect(back == value, "\(key)")
        }
    }

    @Test func formatsPositionalArguments() {
        #expect(L("a2ui_more", "3") == "+3 more")
    }
}
