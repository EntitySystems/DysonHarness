import Foundation

/// One expanded child: component id + absolute pointer of its template item ("" outside a template).
nonisolated struct A2uiChildRef: Hashable, Sendable {
    let id: String
    let scope: String
}

/// Result of `A2uiBinding.write`: the new data model (always `.object`), or the validation message (the model is then unchanged).
nonisolated enum A2uiWriteResult: Equatable, Sendable {
    case ok(JSONValue)
    case error(String)
}

/// Swift port of the engine's `DysonA2uiBinding` (src/Harness/Harness.Engine/A2ui/DysonA2uiBinding.cs). Pure functions; the shared
/// fixture `mobile/contract-fixtures/v1/a2ui-binding-cases.json` pins every implementation to one behaviour.
/// `scope` is the absolute pointer of the current template item ("" at the surface root); relative `@path` values resolve under it.
/// An unresolved path gives "", false, nil or an empty list. JSON null is treated as absent.
nonisolated enum A2uiBinding {
    /// Template expansion cap (the engine's MaxComponentsPerSurface).
    static let maxTemplateItems = 200

    static func resolveString(_ dyn: JSONValue?, _ model: JSONValue, _ scope: String) -> String {
        switch resolveValue(dyn, model, scope) {
        case .string(let s): s
        case .int(let i): String(i)
        case .double(let d): numberText(d)
        case .bool(let b): b ? "true" : "false"
        default: "" // absent, object or array
        }
    }

    /// Number literal or bound number; numeric strings parse invariant. nil when absent or not finite.
    static func resolveNumber(_ dyn: JSONValue?, _ model: JSONValue, _ scope: String) -> Double? {
        let d: Double?
        switch resolveValue(dyn, model, scope) {
        case .int(let i): d = Double(i)
        case .double(let x): d = x
        case .string(let s): d = parseDouble(s)
        default: d = nil
        }
        return d.flatMap { $0.isFinite ? $0 : nil }
    }

    static func resolveBool(_ dyn: JSONValue?, _ model: JSONValue, _ scope: String) -> Bool {
        if case .bool(true) = resolveValue(dyn, model, scope) { return true }
        return false
    }

    static func resolveStringList(_ dyn: JSONValue?, _ model: JSONValue, _ scope: String) -> [String] {
        switch resolveValue(dyn, model, scope) {
        case .array(let a): a.compactMap { asString($0) }
        case .string(let s): [s]
        default: []
        }
    }

    /// Literal -> itself (JSON null -> nil); `{"@path"}` -> the model value (nil when unresolved); `{"@call"}` -> `evaluate`.
    static func resolveValue(_ dyn: JSONValue?, _ model: JSONValue, _ scope: String) -> JSONValue? {
        if case .object(let o)? = dyn {
            if let path = asString(o["@path"]) { return lookup(model, path, scope) }
            if o["@call"] != nil { return evaluate(.object(o), model, scope) }
        }
        if case .null? = dyn { return nil }
        return dyn
    }

    /// Static ids inherit `scope`; a template `{componentId, path}` yields one entry per array item (cap `maxTemplateItems`) or
    /// object key, with the item's absolute pointer as scope.
    static func expandChildren(_ children: JSONValue?, _ model: JSONValue, _ scope: String = "") -> [A2uiChildRef] {
        switch children {
        case .array(let a)?:
            return a.compactMap { asString($0).map { A2uiChildRef(id: $0, scope: scope) } }
        case .object(let o)?:
            guard let componentId = asString(o["componentId"]), let path = asString(o["path"]) else { return [] }
            let base = trimTrailingSlashes(absolute(path, scope))
            switch lookup(model, path, scope) {
            case .array(let items)?:
                return (0..<min(items.count, maxTemplateItems)).map { A2uiChildRef(id: componentId, scope: "\(base)/\($0)") }
            case .object(let m)?:
                // ponytail: JSONValue objects lose key order, so keys iterate sorted (the desktop uses insertion order); upgrade path: an ordered object.
                return m.keys.sorted().map { A2uiChildRef(id: componentId, scope: "\(base)/\(escape($0))") }
            default:
                return []
            }
        default:
            return []
        }
    }

    /// A new model with `value` at `pointer`. Missing intermediate objects are created; nil/null deletes the key; "-" appends to an
    /// array. "" or "/" replaces the whole model (must be an object, null clears it).
    static func write(_ model: JSONValue, pointer: String, value: JSONValue?) -> A2uiWriteResult {
        guard isPointer(pointer) else { return .error("path must be an RFC 6901 JSON pointer.") }
        var v = value
        if case .null? = v { v = nil }
        if pointer.isEmpty || pointer == "/" {
            switch v {
            case nil: return .ok(.object([:]))
            case .object?: return .ok(v!)
            default: return .error("the whole data model must be an object.")
            }
        }
        do {
            let root: JSONValue = if case .object = model { model } else { .object([:]) }
            return .ok(try setIn(root, segments(pointer), 0, v))
        } catch let e as BadIndex {
            return .error("'\(e.key)' is not a valid index into the array.")
        } catch {
            return .error("write failed.")
        }
    }

    /// C34c single-select question coupling (desktop `DysonA2uiQuestionBridge`), applied after the write of `value` at `pointer`:
    /// non-blank text at `/custom` empties `/selected`; a pick at `/selected` (non-empty array or non-blank string) empties `/custom`.
    static func coupleQuestion(_ model: JSONValue, pointer: String, value: JSONValue?) -> JSONValue {
        let target: String, cleared: JSONValue
        switch (pointer, value) {
        case ("/custom", .string(let s)?) where !s.isBlank: (target, cleared) = ("/selected", JSONValue.array([]))
        case ("/selected", .array(let a)?) where !a.isEmpty: (target, cleared) = ("/custom", JSONValue.string(""))
        case ("/selected", .string(let s)?) where !s.isBlank: (target, cleared) = ("/custom", JSONValue.string(""))
        default: return model
        }
        guard case .ok(let m) = write(model, pointer: target, value: cleared) else { return model }
        return m
    }

    /// Messages of the component's `@checks` whose condition is false, in order.
    static func failedChecks(_ component: JSONValue, _ model: JSONValue, _ scope: String) -> [String] {
        guard case .array(let checks)? = component["@checks"] else { return [] }
        var failed: [String] = []
        for check in checks {
            guard case .object(let rule) = check else { continue }
            if resolveBool(rule["condition"], model, scope) { continue }
            if let m = asString(rule["message"]), !m.isEmpty { failed.append(m) } else { failed.append("Check failed.") }
        }
        return failed
    }

    /// Kit function call: formatString gives a string; required, length, email and not give a boolean; unknown gives false.
    static func evaluate(_ call: JSONValue, _ model: JSONValue, _ scope: String) -> JSONValue? {
        guard case .object(let o) = call else { return .bool(false) }
        let args = o["args"]?.object
        let arg = args?["value"]
        switch asString(o["@call"]) {
        case "formatString":
            return .string(format(resolveString(arg, model, scope), model, scope))
        case "required":
            switch resolveValue(arg, model, scope) {
            case nil: return .bool(false)
            case .array(let a)?: return .bool(!a.isEmpty)
            case .object(let m)?: return .bool(!m.isEmpty)
            case .string(let s)?: return .bool(!s.allSatisfy { $0.isWhitespace })
            default: return .bool(true)
            }
        case "length":
            let length = Int64(resolveString(arg, model, scope).utf16.count)
            let lo = longOf(args?["min"]), hi = longOf(args?["max"])
            return .bool((lo == nil || length >= lo!) && (hi == nil || length <= hi!))
        case "email":
            return .bool(isEmail(resolveString(arg, model, scope)))
        case "not":
            return .bool(!resolveBool(arg, model, scope))
        default:
            return .bool(false)
        }
    }

    /// RFC 6901 pointer: empty or starting with "/"; "~" only as ~0 / ~1.
    static func isPointer(_ value: String) -> Bool {
        let u = Array(value.utf8)
        if let first = u.first, first != UInt8(ascii: "/") { return false }
        for (i, c) in u.enumerated() where c == UInt8(ascii: "~") {
            guard i + 1 < u.count, u[i + 1] == UInt8(ascii: "0") || u[i + 1] == UInt8(ascii: "1") else { return false }
        }
        return true
    }

    /// The absolute pointer of a binding path under `scope` (what `write` and template expansion use).
    static func absolute(_ path: String, _ scope: String) -> String {
        if path.hasPrefix("/") { return path }
        if path.isEmpty { return scope }
        return trimTrailingSlashes(scope) + "/" + path
    }

    /// A JSON string value, else nil (the engine's `AsString`).
    static func asString(_ v: JSONValue?) -> String? {
        if case .string(let s)? = v { return s }
        return nil
    }

    // MARK: - private

    private static func format(_ template: String, _ model: JSONValue, _ scope: String) -> String {
        let t = Array(template)
        var out = ""
        var i = 0
        while i < t.count {
            if t[i] == "\\", i + 2 < t.count, t[i + 1] == "$", t[i + 2] == "{" {
                out += "${"
                i += 3
                continue
            }
            if t[i] == "$", i + 1 < t.count, t[i + 1] == "{",
               let end = t[(i + 2)...].firstIndex(of: "}") {
                let path = String(t[(i + 2)..<end]).trimmingCharacters(in: .whitespacesAndNewlines)
                out += resolveString(.object(["@path": .string(path)]), model, scope)
                i = end + 1
                continue
            }
            out.append(t[i])
            i += 1
        }
        return out
    }

    private static func isEmail(_ value: String) -> Bool {
        let c = Array(value)
        guard let at = c.firstIndex(of: "@"), at > 0, at == c.lastIndex(of: "@"), !c.contains(where: { $0.isWhitespace }) else { return false }
        let domain = Array(c[(at + 1)...])
        guard let dot = domain.lastIndex(of: ".") else { return false }
        return dot > 0 && dot < domain.count - 1
    }

    /// JSON-style text of a double: integral values drop the ".0", others use the shortest round-trip text.
    private static func numberText(_ d: Double) -> String {
        if d.isFinite, d == d.rounded(), abs(d) < 1e15 { return String(Int64(d)) }
        return "\(d)"
    }

    /// Invariant `NumberStyles.Float`: no hex, no "f"/"d" suffix, no NaN/Infinity words.
    private static func parseDouble(_ text: String) -> Double? {
        let s = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard s.wholeMatch(of: #/[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?/#) != nil else { return nil }
        return Double(s)
    }

    /// `TryGetValue<long>`: an integral JSON number only (no strings, no 3.0).
    private static func longOf(_ v: JSONValue?) -> Int64? {
        if case .int(let i)? = v { return i }
        return nil
    }

    private static func lookup(_ model: JSONValue, _ path: String, _ scope: String) -> JSONValue? {
        var cur = model
        for key in segments(absolute(path, scope)) {
            switch cur {
            case .object(let o):
                guard let n = o[key] else { return nil }
                cur = n
            case .array(let a):
                guard let i = indexOf(key), i < a.count else { return nil }
                cur = a[i]
            default:
                return nil
            }
            if case .null = cur { return nil }
        }
        return cur
    }

    private static func segments(_ pointer: String) -> [String] {
        if pointer.isEmpty || pointer == "/" { return [] }
        return pointer.dropFirst().split(separator: "/", omittingEmptySubsequences: false)
            .map { $0.replacingOccurrences(of: "~1", with: "/").replacingOccurrences(of: "~0", with: "~") }
    }

    private static func escape(_ key: String) -> String {
        key.replacingOccurrences(of: "~", with: "~0").replacingOccurrences(of: "/", with: "~1")
    }

    private static func trimTrailingSlashes(_ s: String) -> String {
        var r = Substring(s)
        while r.last == "/" { r = r.dropLast() }
        return String(r)
    }

    /// Digits only (`NumberStyles.None`), fits an Int.
    private static func indexOf(_ key: String) -> Int? {
        !key.isEmpty && key.utf8.allSatisfy({ $0 >= 48 && $0 <= 57 }) ? Int(key) : nil
    }

    private struct BadIndex: Error { let key: String }

    private static func isContainer(_ v: JSONValue?) -> Bool {
        switch v {
        case .object?, .array?: true
        default: false
        }
    }

    private static func setIn(_ node: JSONValue, _ keys: [String], _ i: Int, _ value: JSONValue?) throws -> JSONValue {
        let key = keys[i]
        let last = i == keys.count - 1
        switch node {
        case .object(var m):
            if last {
                m[key] = value // nil removes
            } else {
                let child = isContainer(m[key]) ? m[key]! : .object([:])
                m[key] = try setIn(child, keys, i + 1, value)
            }
            return .object(m)
        case .array(var l):
            let at: Int
            if key == "-" { at = l.count } else if let n = indexOf(key), n <= l.count { at = n } else { throw BadIndex(key: key) }
            if last {
                if value == nil { if at < l.count { l.remove(at: at) } }
                else if at == l.count { l.append(value!) }
                else { l[at] = value! }
            } else {
                if at == l.count { l.append(.object([:])) } else if !isContainer(l[at]) { l[at] = .object([:]) }
                l[at] = try setIn(l[at], keys, i + 1, value)
            }
            return .array(l)
        default:
            return node
        }
    }
}
