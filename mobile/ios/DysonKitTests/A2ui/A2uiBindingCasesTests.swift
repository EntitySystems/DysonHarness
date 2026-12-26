import Foundation
import Testing
@testable import DysonKit

/// Runs every case of the shared `a2ui-binding-cases.json` fixture against `A2uiBinding` / `A2uiFormat`.
struct A2uiBindingCasesTests {
    @Test func allFixtureCases() throws {
        let doc: JSONValue = try TestFixtures.decode(JSONValue.self, "a2ui-binding-cases")
        let cases = try #require(doc["cases"]?.array)
        #expect(cases.count >= 99)
        for c in cases {
            let name = c["name"]?.string ?? "?"
            let op = c["op"]?.string ?? ""
            let model = c["model"] ?? .object([:])
            let scope = c["scope"]?.string ?? ""
            let input = c["input"]
            let expected = Self.norm(c["expected"] ?? .null)
            guard let actual = Self.run(op: op, model: model, scope: scope, input: input) else {
                Issue.record("unknown op '\(op)' in case \(name)")
                continue
            }
            #expect(Self.norm(actual) == expected, "\(name) [\(op)]: got \(actual), expected \(expected)")
        }
    }

    static func run(op: String, model: JSONValue, scope: String, input: JSONValue?) -> JSONValue? {
        switch op {
        case "resolveString": return .string(A2uiBinding.resolveString(input, model, scope))
        case "resolveNumber": return A2uiBinding.resolveNumber(input, model, scope).map(JSONValue.double) ?? .null
        case "resolveBool": return .bool(A2uiBinding.resolveBool(input, model, scope))
        case "resolveStringList": return .array(A2uiBinding.resolveStringList(input, model, scope).map(JSONValue.string))
        case "evaluate": return A2uiBinding.evaluate(input ?? .null, model, scope) ?? .null
        case "failedChecks": return .array(A2uiBinding.failedChecks(input ?? .null, model, scope).map(JSONValue.string))
        case "expandChildren":
            return .array(A2uiBinding.expandChildren(input, model, scope).map {
                .object(["componentId": .string($0.id), "scope": .string($0.scope)])
            })
        case "write":
            let pointer = input?["pointer"]?.string ?? ""
            switch A2uiBinding.write(model, pointer: pointer, value: input?["value"]) {
            case .ok(let m): return .object(["ok": .bool(true), "model": m])
            case .error: return .object(["ok": .bool(false)])
            }
        case "questionCoupling":
            // The local-write path of a derived question card (C34c): the write, then the coupling on a single-select card.
            // (`A2uiSurfaceState.write(couple:)`; the card detection is in A2uiSurfaceTests.)
            let pointer = input?["pointer"]?.string ?? ""
            let couple = input?["multiSelect"]?.bool == false && input?["hasCustom"]?.bool == true
            guard case .ok(let written) = A2uiBinding.write(model, pointer: pointer, value: input?["value"]) else { return model }
            return couple ? A2uiBinding.coupleQuestion(written, pointer: pointer, value: input?["value"]) : written
        case "formatNumber":
            let v = input?["value"]
            let value: Double
            switch v {
            case .int(let i)?: value = Double(i)
            case .double(let d)?: value = d
            default: value = .nan
            }
            return .string(A2uiFormat.number(value, format: input?["format"]?.string, unit: input?["unit"]?.string))
        case "formatDate": return .string(A2uiFormat.date(input?.string))
        default: return nil
        }
    }

    /// `.int(1)` and `.double(1.0)` are the same JSON number.
    static func norm(_ v: JSONValue) -> JSONValue {
        switch v {
        case .int(let i): .double(Double(i))
        case .array(let a): .array(a.map(norm))
        case .object(let o): .object(o.mapValues(norm))
        default: v
        }
    }
}
