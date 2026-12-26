import SwiftUI
import Observation

/// The surface's mutable local data model, reset when the agent publishes a new surface or revision (desktop: `remember(revision)`).
@Observable @MainActor
final class A2uiSurfaceState {
    /// The local data model (always `.object`). Reading it in a view body observes every later write.
    private(set) var model: JSONValue
    /// True after a local edit since the last agent revision: `@checks` messages show only then (S6.k3).
    private(set) var dirty = false

    init(model: JSONValue) { self.model = model.object != nil ? model : .object([:]) }

    /// Writes `value` at the absolute JSON `pointer` (`A2uiBinding.write` rules). False when the write was rejected. `couple`: a
    /// single-select question card, so the C34c coupling (`A2uiBinding.coupleQuestion`) follows the write.
    func write(_ pointer: String, _ value: JSONValue?, couple: Bool = false) -> Bool {
        guard case .ok(let m) = A2uiBinding.write(model, pointer: pointer, value: value) else { return false }
        model = couple ? A2uiBinding.coupleQuestion(m, pointer: pointer, value: value) : m
        dirty = true
        return true
    }
}

/// Per-surface data every node shares. Not for renderers; they use `A2uiNode`.
@MainActor
final class A2uiHost {
    let data: A2uiSurfaceData
    let state: A2uiSurfaceState
    let turnId: String
    let ctx: A2uiContext
    let renderers: [String: A2uiRenderer]
    let enterDelays: [String: Int]

    init(data: A2uiSurfaceData, state: A2uiSurfaceState, turnId: String, ctx: A2uiContext, renderers: [String: A2uiRenderer]) {
        self.data = data
        self.state = state
        self.turnId = turnId
        self.ctx = ctx
        self.renderers = renderers
        enterDelays = ctx.live ? A2uiSurfaceData.enterDelays(data.components) : [:]
    }
}

/// One rendered component and the whole API a group renderer needs (port of Android `A2uiNode`). A renderer is
/// `(A2uiNode) -> AnyView` (`A2uiRenderer`); it reads props through the helpers below (which resolve `@path` bindings and functions
/// against this node's template scope and observe the local data model), renders children with `render` / `renderChildren`, and
/// writes input values with `write`. The frame (identifier `a2ui:<Component>`, `@accessibility`, entrance fade, unknown card) is the
/// host's, never the renderer's.
///
/// Security: prop values are agent strings. Draw them with `Text(verbatim:)` only; route funcs through `openFunc`; never build a URL
/// or a file path from them.
@MainActor
final class A2uiNode {
    /// Desktop `DysonA2uiProtocol.MaxTreeDepth`.
    static let maxDepth = 16
    /// Containers and cards that stretch to the width their parent gives them (desktop: block children stretch).
    static let fillBlocks: Set<String> = [
        "Stat", "StatGroup", "Card", "Section", "Column", "Tabs", "Accordion", "Grid", "Flow", "GridItem", "FlowItem", "CarouselItem",
        "Table", "DataTable", "ComparisonTable", "KeyValueList",
    ]

    /// The component id, unique per surface (template items share it; tell them apart by `scope`).
    let id: String
    /// The raw component JSON: `{ id, component, ...props }`.
    let props: [String: JSONValue]
    /// Absolute JSON pointer of the current template item, "" outside a template.
    let scope: String
    /// Rendered inside a Button/Pressable label: a Text draws inline (no block margins).
    let inline: Bool
    let depth: Int
    let host: A2uiHost

    init(id: String, props: [String: JSONValue], scope: String, depth: Int, inline: Bool, host: A2uiHost) {
        self.id = id
        self.props = props
        self.scope = scope
        self.depth = depth
        self.inline = inline
        self.host = host
    }

    /// The catalog name, e.g. "Row".
    var name: String { A2uiBinding.asString(props["component"]) ?? "" }
    var ctx: A2uiContext { host.ctx }
    var turnId: String { host.turnId }
    var surfaceId: String { host.data.surfaceId }
    /// The local data model (reading it observes the state). Do not mutate; use `write`.
    var model: JSONValue { host.state.model }
    var dirty: Bool { host.state.dirty }
    /// Inputs and Buttons are disabled: the bound question was answered (here or on the desktop) or an action is in flight.
    var readOnly: Bool { ctx.answered || ctx.busy }

    // MARK: Props (bindings resolved against this node's scope)

    func has(_ prop: String) -> Bool { props[prop] != nil }
    /// Literal or bound string; "" when absent or unresolved.
    func string(_ prop: String) -> String { str(props[prop]) }
    func number(_ prop: String) -> Double? { num(props[prop]) }
    func bool(_ prop: String) -> Bool { flag(props[prop]) }
    func stringList(_ prop: String) -> [String] { list(props[prop]) }
    func value(_ prop: String) -> JSONValue? { valueOf(props[prop]) }

    /// The same for a nested value (an option's `label`, a tab title), resolved against this node's scope.
    func str(_ dyn: JSONValue?) -> String { A2uiBinding.resolveString(dyn, model, scope) }
    func num(_ dyn: JSONValue?) -> Double? { A2uiBinding.resolveNumber(dyn, model, scope) }
    func flag(_ dyn: JSONValue?) -> Bool { A2uiBinding.resolveBool(dyn, model, scope) }
    func list(_ dyn: JSONValue?) -> [String] { A2uiBinding.resolveStringList(dyn, model, scope) }
    func valueOf(_ dyn: JSONValue?) -> JSONValue? { A2uiBinding.resolveValue(dyn, model, scope) }

    /// A plain string literal (enum props such as `variant`, `axis`, `tone`); nil when absent or a binding.
    func literal(_ prop: String) -> String? { A2uiBinding.asString(props[prop]) }

    /// A literal finite number prop (`gap`, `padding`, `columns`), or nil.
    func literalNumber(_ prop: String) -> Double? {
        switch props[prop] {
        case .int(let i)?: Double(i)
        case .double(let d)? where d.isFinite: d
        default: nil
        }
    }

    /// A literal integral number prop in Int range, or nil.
    func literalInt(_ prop: String) -> Int? { literalNumber(prop).flatMap { Int(exactly: $0) } }
    func literalBool(_ prop: String) -> Bool? { props[prop]?.bool }

    // MARK: Children

    /// The expanded children under `key`: a static id list inherits this scope; a template `{componentId, path}` gives one entry per
    /// item (max 200), each with the item's pointer as scope.
    func children(_ key: String = "children") -> [A2uiChildRef] { A2uiBinding.expandChildren(props[key], model, scope) }

    /// The single child under `key` (Card, Button, Modal ...) in this scope; nil when absent.
    func child(_ key: String = "child") -> A2uiChildRef? { literal(key).map { A2uiChildRef(id: $0, scope: scope) } }

    func componentOf(_ childId: String) -> [String: JSONValue]? { host.data.components[childId] }

    /// A direct Row/Column child's validated `weight` (> 0, max 1000), or nil.
    func weightOf(_ childId: String) -> CGFloat? {
        let w: Double? = switch componentOf(childId)?["weight"] {
        case .int(let i)?: Double(i)
        case .double(let d)?: d
        default: nil
        }
        guard let w, w.isFinite, w > 0 else { return nil }
        return CGFloat(min(w, 1000))
    }

    /// Renders component `id` under `scope` (default: this node's). A missing id, or a tree deeper than 16, draws nothing. A name
    /// without a renderer shows the S6.k1 card. The node frame is applied inside.
    func render(id: String?, scope: String? = nil, inline: Bool = false) -> AnyView {
        guard let id, depth < Self.maxDepth, let c = host.data.components[id] else { return AnyView(EmptyView()) }
        return AnyView(A2uiNodeFrame(node: A2uiNode(id: id, props: c, scope: scope ?? self.scope, depth: depth + 1, inline: inline, host: host)))
    }

    func render(_ ref: A2uiChildRef?, inline: Bool = false) -> AnyView { render(id: ref?.id, scope: ref?.scope, inline: inline) }

    /// Every child of `key` in order, without a layout of its own: put it inside your VStack/HStack.
    func renderChildren(_ key: String = "children") -> AnyView {
        // ponytail: identity by position; a reordered template list re-creates its rows' local view state.
        AnyView(ForEach(Array(children(key).enumerated()), id: \.offset) { _, ref in self.render(ref) })
    }

    // MARK: Writes and checks

    /// Two-way binding: writes `value` at the `@path` of `prop` (relative under `scope`) and sets `dirty`. No round trip. A literal
    /// prop is not written; `readOnly` blocks the write. True when written.
    func write(_ prop: String, _ value: JSONValue?) -> Bool { writeBinding(props[prop], value) }

    /// `write` for a nested binding (e.g. a per-option binding).
    func writeBinding(_ binding: JSONValue?, _ value: JSONValue?) -> Bool {
        guard let value, !readOnly, let path = A2uiBinding.asString(binding?["@path"]) else { return false }
        return host.state.write(A2uiBinding.absolute(path, scope), value, couple: host.data.singleSelectQuestion)
    }

    /// Messages of this component's failing `@checks`, in order. Buttons disable on a non-empty list.
    func checks() -> [String] { A2uiBinding.failedChecks(.object(props), model, scope) }

    /// `checks()` only once the user edited something (S6.k3).
    func visibleChecks() -> [String] { dirty ? checks() : [] }

    // MARK: Actions and context

    /// The surface answers a question the phone may still answer (C35). False: a Button shows `a2ui_not_bound` (S6.k4).
    var questionBound: Bool { ctx.questionBound }

    /// A Button/Pressable may fire now: bound, open, idle, hub wired, no failing `@check` on this component.
    var actionEnabled: Bool { ctx.onAction != nil && ctx.questionBound && !readOnly && checks().isEmpty }

    /// Sends C35 for this component (id + a copy of the local data model). No-op when `actionEnabled` is false.
    func performAction() {
        if actionEnabled { ctx.onAction?(id, model) }
    }

    /// Routes a built-in func key (`open_plan:7`, `open_url:...`) through the host's FuncRouter. Agent strings go nowhere else.
    func openFunc(_ fn: String) { ctx.onFunc(fn) }

    /// QuestionSlot target: the surface's `embeddedQuestions` entry (C34); nil = unknown.
    func embeddedQuestion(_ questionId: String) -> A2uiEmbeddedQuestion? { host.data.embedded[questionId] }
}

/// Test hook: how many S6.k1 unknown cards were drawn (the examples smoke test checks none was).
@MainActor
enum A2uiDiagnostics {
    static var unknownRenders = 0
}

/// The shared frame: `a2ui:<Component>` identifier, `@accessibility`, entrance fade, then the renderer or the S6.k1 card.
struct A2uiNodeFrame: View {
    let node: A2uiNode
    @State private var shown = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let delay = reduceMotion ? nil : node.host.enterDelays[node.id]
        content()
            .frame(maxWidth: A2uiNode.fillBlocks.contains(node.name) ? .infinity : nil, alignment: .leading)
            .accessibilityElement(children: .contain)
            .modifier(A2uiAccessibility(node: node))
            .accessibilityIdentifier("a2ui:" + node.name)
            .opacity(delay == nil || shown ? 1 : 0)
            .task {
                guard let delay, !shown else { return }
                try? await Task.sleep(for: .milliseconds(delay))
                withAnimation(.easeOut(duration: 0.25)) { shown = true }
            }
    }

    private func content() -> AnyView {
        if let render = node.host.renderers[node.name] { return render(node) }
        A2uiDiagnostics.unknownRenders += 1
        return AnyView(A2uiUnknownCard(name: node.name))
    }
}

/// `@accessibility` {label, description, hidden, live}: label / value on the node's container, hidden removes it, live marks it.
private struct A2uiAccessibility: ViewModifier {
    let node: A2uiNode

    func body(content: Content) -> some View {
        guard let a = node.props["@accessibility"]?.object else { return AnyView(content) }
        if node.flag(a["hidden"]) { return AnyView(content.accessibilityHidden(true)) }
        var v = AnyView(content)
        if a["label"] != nil { v = AnyView(v.accessibilityLabel(Text(verbatim: node.str(a["label"])))) }
        if a["description"] != nil { v = AnyView(v.accessibilityValue(Text(verbatim: node.str(a["description"])))) }
        // ponytail: no live-region API in SwiftUI; `updatesFrequently` is the closest hint. Upgrade: post announcements on change.
        if let live = A2uiBinding.asString(a["live"]), live == "polite" || live == "assertive" {
            v = AnyView(v.accessibilityAddTraits(.updatesFrequently))
        }
        return v
    }
}

/// S6.k1: a name this build does not draw (yet): a quiet card; the name is agent text, drawn verbatim; children are not drawn.
struct A2uiUnknownCard: View {
    let name: String

    var body: some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(verbatim: name).font(.subheadline.weight(.medium))
            Text(L("a2ui_unsupported")).font(.footnote).foregroundStyle(.secondary)
        }
        .padding(8)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Color.secondary.opacity(0.12), in: RoundedRectangle(cornerRadius: 8))
        .accessibilityElement(children: .combine)
        .accessibilityIdentifier("S6.k1")
    }
}
