import Foundation
import Testing
@testable import DysonKit

/// Runs every case of the shared `a2ui-chart-cases.json` (the same file the C# engine and Android test) against `ChartGeometry`,
/// `A2uiChart` and `MapPlot`.
struct A2uiChartCasesTests {
    @Test func allFixtureCases() throws {
        let doc: JSONValue = try TestFixtures.decode(JSONValue.self, "a2ui-chart-cases")
        let cases = try #require(doc["cases"]?.array)
        #expect(cases.count >= 40)
        var perOp: [String: Int] = [:]
        for c in cases {
            let name = c["name"]?.string ?? "?"
            let op = c["op"]?.string ?? ""
            guard let actual = Self.run(op: op, input: c["input"] ?? .null) else {
                Issue.record("unknown op '\(op)' in case \(name)")
                continue
            }
            perOp[op, default: 0] += 1
            if let problem = Self.diff(name, c["expected"] ?? .null, actual) {
                Issue.record("\(name) [\(op)]: \(problem)")
            }
        }
        #expect(perOp["niceTicks"] == 10)
        #expect(perOp["clampHeight"] == 4)
        #expect(perOp["capViolation"] == 4)
        #expect(perOp["normalize"] == 8)
        #expect(perOp["geometry"] == 13)
        #expect(perOp["mapPlot"] == 4)
    }

    @Test func malformedPropsDoNotCrash() {
        let model = JSONValue.object([:])
        let inputs: [[String: JSONValue]] = [
            [:],
            ["component": .string("Chart"), "data": .string("nope")],
            ["component": .string("PieChart"), "data": .array([.int(1), .null, .object([:])])],
            ["component": .string("LineChart"), "height": .double(.nan), "data": .array([.object(["x": .string("a"), "y": .double(.infinity)])])],
            ["component": .string("Gauge"), "value": .string("x")],
            ["component": .string("Sparkline"), "data": .array([.object(["x": .string("a"), "y": .string("b")])])],
        ]
        for props in inputs {
            _ = ChartGeometry.fromComponent(props, model: model, scope: "")
        }
        #expect(ChartGeometry.fromComponent(["component": .string("Gauge"), "value": .string("x")], model: model, scope: "").isEmpty)
    }

    // MARK: ops

    static func run(op: String, input: JSONValue) -> JSONValue? {
        switch op {
        case "niceTicks":
            guard let lo = dbl(input["min"]), let hi = dbl(input["max"]) else { return .null }
            let a = ChartGeometry.niceTicks(lo, hi, maxTicks: input["maxTicks"]?.int ?? 5)
            return .object(["min": .double(a.min), "max": .double(a.max), "step": .double(a.step), "ticks": .array(a.ticks.map(JSONValue.double))])
        case "clampHeight":
            return .double(Double(ChartGeometry.clampHeight(Int(dbl(input) ?? 0))))
        case "capViolation":
            let at = A2uiChart.capViolation(input["data"]?.array ?? [], xKey: input["xKey"]?.string, series: A2uiChart.parseSeries(input["series"]))
            return at.map { .double(Double($0)) } ?? .null
        case "normalize":
            let d = A2uiChart.normalize(input["data"], xKey: input["xKey"]?.string, series: A2uiChart.parseSeries(input["series"]), pie: input["pie"]?.bool ?? false)
            return .object([
                "categories": .array(d.categories.map(JSONValue.string)),
                "series": .array(d.series.map { s in
                    .object(["key": .string(s.key), "label": .string(s.label), "values": .array(s.values.map { v in v.map(JSONValue.double) ?? .null })])
                }),
                "dropped": .double(Double(d.dropped)), "truncated": .bool(d.truncated), "rowsCut": .bool(d.rowsCut),
                "seriesCut": .bool(d.seriesCut), "isEmpty": .bool(d.isEmpty),
            ])
        case "geometry":
            let component = input["component"]?.object ?? [:]
            return summary(ChartGeometry.fromComponent(component, model: input["dataModel"] ?? .object([:]), scope: ""))
        case "mapPlot":
            let markers: [(lat: Double, lng: Double)] = (input.array ?? []).compactMap { p in
                guard let pair = p.array, pair.count >= 2, let lat = dbl(pair[0]), let lng = dbl(pair[1]) else { return nil }
                return (lat: lat, lng: lng)
            }
            let plot = MapPlot.build(markers)
            return .object([
                "points": .array(plot.points.map { .object(["x": .string(ChartGeometry.f($0.x)), "y": .string(ChartGeometry.f($0.y))]) }),
                "routePoints": .string(plot.routePoints),
            ])
        default:
            return nil
        }
    }

    static func summary(_ g: ChartGeometry) -> JSONValue {
        func s(_ v: String?) -> JSONValue { v.map(JSONValue.string) ?? .null }
        func strings(_ v: [String]) -> JSONValue { .array(v.map(JSONValue.string)) }
        func n(_ v: Int) -> JSONValue { .double(Double(v)) }
        return .object([
            "kind": .string(g.kind.rawValue), "isEmpty": .bool(g.isEmpty), "height": n(g.height),
            "title": s(g.title), "subtitle": s(g.subtitle), "caption": s(g.caption), "message": s(g.message),
            "truncated": .bool(g.truncated), "truncationNote": s(g.truncationNote), "dropped": n(g.dropped),
            "ignoredNote": s(g.ignoredNote), "showLegend": .bool(g.showLegend), "description": s(g.description),
            "centerText": s(g.centerText), "labels": strings(g.labels.map(\.text)), "legend": strings(g.legend.map(\.label)),
            "tableHeader": strings(g.tableHeader), "tableRows": .array(g.tableRows.map(strings)),
            "paths": n(g.paths.count), "dots": n(g.dots.count), "rects": n(g.rects.count),
            "arcs": n(g.arcs.count), "arcDegrees": .array(g.arcs.map { .double(($0.degrees * 100).rounded(.toNearestOrAwayFromZero) / 100) }),
        ])
    }

    static func dbl(_ v: JSONValue?) -> Double? {
        switch v {
        case .int(let i)?: Double(i)
        case .double(let d)?: d
        default: nil
        }
    }

    /// Structural comparison with numbers compared by value (1 == 1.0, tolerance 1e-9); nil when equal, else a description.
    static func diff(_ path: String, _ expected: JSONValue, _ actual: JSONValue) -> String? {
        switch expected {
        case .object(let e):
            guard case .object(let a) = actual else { return "\(path): object expected, got \(actual)" }
            if Set(e.keys) != Set(a.keys) { return "\(path) keys: expected \(e.keys.sorted()), got \(a.keys.sorted())" }
            for k in e.keys.sorted() {
                if let p = diff("\(path).\(k)", e[k] ?? .null, a[k] ?? .null) { return p }
            }
            return nil
        case .array(let e):
            guard case .array(let a) = actual else { return "\(path): array expected, got \(actual)" }
            if e.count != a.count { return "\(path) size: expected \(e.count), got \(a.count)" }
            for (i, v) in e.enumerated() {
                if let p = diff("\(path)[\(i)]", v, a[i]) { return p }
            }
            return nil
        case .null:
            if case .null = actual { return nil }
            return "\(path): null expected, got \(actual)"
        default:
            if let en = dbl(expected), let an = dbl(actual) {
                return abs(en - an) < 1e-9 ? nil : "\(path): expected \(en), got \(an)"
            }
            return expected == actual ? nil : "\(path): expected \(expected), got \(actual)"
        }
    }
}
