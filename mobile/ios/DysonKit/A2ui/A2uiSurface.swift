import SwiftUI

/// A parsed C34 surface (`TurnDto.a2ui`): components by id, the initial local data model, the embedded questions.
nonisolated struct A2uiSurfaceData: Equatable, Sendable {
    var surfaceId = ""
    var questionId: String?
    var revision = 0
    var components: [String: [String: JSONValue]] = [:]
    var dataModel: JSONValue = .object([:])
    var lastError: String?
    var embedded: [String: A2uiEmbeddedQuestion] = [:]
    /// A question-bound surface with a single-select `ChoicePicker` at `/selected` and a `TextField` at `/custom` (the derived card,
    /// C34c): local writes get the single-select coupling.
    var singleSelectQuestion = false

    /// The local data model resets when this changes (new surface or new revision).
    var stateKey: String { "\(surfaceId)#\(revision)" }

    /// Never throws: malformed parts are skipped (a surface without "root" renders nothing).
    static func parse(_ dto: JSONValue) -> A2uiSurfaceData {
        var d = A2uiSurfaceData()
        for c in dto["components"]?.array ?? [] {
            if let o = c.object, let id = A2uiBinding.asString(o["id"]) { d.components[id] = o }
        }
        for e in dto["embeddedQuestions"]?.array ?? [] {
            guard let id = A2uiBinding.asString(e["id"]) else { continue }
            if e["withdrawn"]?.bool == true {
                d.embedded[id] = .withdrawn
            } else if let q = try? e.decoded(QuestionDto.self) {
                d.embedded[id] = .present(q, card: e["card"]?.object != nil ? e["card"] : nil)
            }
        }
        d.surfaceId = A2uiBinding.asString(dto["surfaceId"]) ?? ""
        d.questionId = A2uiBinding.asString(dto["questionId"])
        d.revision = dto["revision"]?.int ?? 0
        if let m = dto["dataModel"], m.object != nil { d.dataModel = m }
        d.lastError = A2uiBinding.asString(dto["lastError"]).flatMap { $0.isBlank ? nil : $0 }
        func bound(_ c: [String: JSONValue], _ name: String, _ path: String) -> Bool {
            A2uiBinding.asString(c["component"]) == name && A2uiBinding.asString(c["value"]?["@path"]) == path
        }
        d.singleSelectQuestion = d.questionId != nil
            && d.components.values.contains { bound($0, "ChoicePicker", "/selected") && A2uiBinding.asString($0["variant"]) == "mutuallyExclusive" }
            && d.components.values.contains { bound($0, "TextField", "/custom") }
        return d
    }

    /// L4: the feed re-evaluates every surface row on each streamed update; an unchanged `TurnDto.a2ui` reuses its last parse (the
    /// equality check is one pass, the parse also decodes embedded questions). Main actor only.
    /// ponytail: one entry per turn and surface id (a QuestionSlot card nests in its turn's surface), at most 64 (the feed window is
    /// 50); upgrade path: parse once in the store on apply.
    @MainActor private static var parsed: [String: (dto: JSONValue, data: A2uiSurfaceData)] = [:]

    @MainActor static func cached(_ dto: JSONValue, turnId: String) -> A2uiSurfaceData {
        let key = turnId + "|" + (A2uiBinding.asString(dto["surfaceId"]) ?? "")
        if let hit = parsed[key], hit.dto == dto { return hit.data }
        let data = parse(dto)
        if parsed.count >= 64 { parsed.removeAll() }
        parsed[key] = (dto, data)
        return data
    }

    /// S6.k2 text: the surface's `lastError`, else the host's action error; nil = no strip.
    static func errorText(lastError: String?, hostError: String?) -> String? {
        guard let e = lastError ?? hostError.flatMap({ $0.isBlank ? nil : $0 }) else { return nil }
        return L("a2ui_error") + ": " + e
    }

    /// Entrance schedule of a live surface (desktop `A2uiEnter`): ids depth-first from "root", 350 ms apart, at most 40 staggered.
    /// Button/Pressable/Tabs/Accordion/Carousel/Modal/Popover content is not walked; table sections, rows and cells take no slot.
    static func enterDelays(_ components: [String: [String: JSONValue]]) -> [String: Int] {
        var delays: [String: Int] = [:]
        var visited: Set<String> = []
        var slots = 0
        func visit(_ id: String) {
            guard let c = components[id], visited.insert(id).inserted else { return }
            let name = A2uiBinding.asString(c["component"]) ?? ""
            if !["TableSection", "TableRow", "TableCell"].contains(name) {
                delays[id] = min(slots, 39) * 350
                slots += 1
            }
            if ["Button", "Pressable", "Tabs", "Accordion", "Carousel", "Modal", "Popover"].contains(name) { return }
            childIds(c).forEach(visit)
        }
        visit("root")
        return delays
    }

    /// Every component id `c` references (desktop `DysonA2uiSurfaces.Children`): child, children, tabs, items, Modal parts, Table cells.
    static func childIds(_ c: [String: JSONValue]) -> [String] {
        var ids: [String] = []
        func add(_ v: JSONValue?) { if let s = A2uiBinding.asString(v) { ids.append(s) } }
        switch A2uiBinding.asString(c["component"]) {
        case "Tabs": c["tabs"]?.array?.forEach { add($0["child"]) }
        case "Accordion": c["items"]?.array?.forEach { add($0["child"]) }
        case "Modal": add(c["trigger"]); add(c["content"])
        case "Table":
            c["cellComponents"]?.array?.forEach(add)
            c["columns"]?.array?.forEach { add($0["componentId"]) }
            c["rows"]?.array?.forEach { $0.array?.forEach { add($0["componentId"]) } }
        default: break
        }
        add(c["child"])
        switch c["children"] {
        case .array(let a)?: a.forEach(add)
        case .object(let o)?: add(o["componentId"])
        default: break
        }
        return ids
    }
}

/// S6.k: one agent-built surface (C34): root component "root", the local data model (reset on a new surface id or revision), the
/// S6.k2 error strip. `renderers` defaults to the full registry; tests pass a small map. The feed supplies `ctx` per surface.
struct A2uiSurface: View {
    let dto: JSONValue
    let turnId: String
    let ctx: A2uiContext
    var renderers: [String: A2uiRenderer] = A2uiRegistry.renderers

    init(dto: JSONValue, turnId: String, ctx: A2uiContext, renderers: [String: A2uiRenderer] = A2uiRegistry.renderers) {
        self.dto = dto
        self.turnId = turnId
        self.ctx = ctx
        self.renderers = renderers
    }

    var body: some View {
        let data = A2uiSurfaceData.cached(dto, turnId: turnId)
        A2uiSurfaceBody(data: data, turnId: turnId, ctx: ctx, renderers: renderers)
            .id(data.stateKey)
    }
}

private struct A2uiSurfaceBody: View {
    let data: A2uiSurfaceData
    let turnId: String
    let ctx: A2uiContext
    let renderers: [String: A2uiRenderer]
    /// Kept per identity; the parent's `.id(stateKey)` makes a new surface id or revision start from the new data model.
    @State private var state: A2uiSurfaceState

    init(data: A2uiSurfaceData, turnId: String, ctx: A2uiContext, renderers: [String: A2uiRenderer]) {
        self.data = data
        self.turnId = turnId
        self.ctx = ctx
        self.renderers = renderers
        _state = State(initialValue: A2uiSurfaceState(model: data.dataModel))
    }

    var body: some View {
        let host = A2uiHost(data: data, state: state, turnId: turnId, ctx: ctx, renderers: renderers)
        VStack(alignment: .leading, spacing: 8) {
            if let error = A2uiSurfaceData.errorText(lastError: data.lastError, hostError: ctx.error) {
                Text(verbatim: error)
                    .font(.footnote)
                    .foregroundStyle(.red)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .accessibilityIdentifier("S6.k2")
            }
            if let root = data.components["root"] {
                A2uiNodeFrame(node: A2uiNode(id: "root", props: root, scope: "", depth: 1, inline: false, host: host))
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .region("S6.k")
    }
}
