import SwiftUI

/// Inputs group (13). Desktop: A2uiNode.razor / A2uiInputNode.razor; Android: A2uiInputs.kt. Every input writes straight into the
/// local data model through `A2uiNode.write` (no round trip), disables on `readOnly` and shows its first failing `@check` under itself
/// once the user edited something (S6.k3). Button / Pressable fire C35 only on a question-bound surface (S6.k4 note otherwise) and
/// disable while checks fail. Option values are never put in accessibility labels or identifiers. Pickers are in InputsPickers.swift.
let inputRenderers: [String: A2uiRenderer] = [
    "Button": { AnyView(A2uiActionButton(node: $0, pressable: false)) },
    "Pressable": { AnyView(A2uiActionButton(node: $0, pressable: true)) },
    "TextField": { n in AnyView(A2uiTextInput(node: n, variant: n.literal("variant"), rows: n.literal("variant") == "longText" ? 2 : nil)) },
    "TextArea": { n in AnyView(A2uiTextInput(node: n, variant: nil, rows: min(max(n.literalInt("rows") ?? 3, 2), 12))) },
    "CheckBox": { AnyView(A2uiCheckBox(node: $0)) },
    "ChoicePicker": { AnyView(A2uiChoicePicker(node: $0)) },
    "RadioGroup": { AnyView(A2uiRadioGroup(node: $0)) },
    "Radio": { AnyView(A2uiRadio(node: $0)) },
    "Select": { AnyView(A2uiSelect(node: $0)) },
    "SegmentedControl": { AnyView(A2uiSegmented(node: $0)) },
    "Slider": { AnyView(A2uiSlider(node: $0)) },
    "DateTimeInput": { AnyView(A2uiDateTimeInput(node: $0)) },
    "Form": { AnyView(A2uiForm(node: $0)) },
]

/// One choice of `options`.
nonisolated struct A2uiOption: Equatable, Sendable {
    let value: String
    let label: String
    let description: String?
    /// Menu text: "label — description".
    var menuText: String { description.map { label + " \u{2014} " + $0 } ?? label }
}

extension A2uiNode {
    /// `options`: strings or `{value, label?, description?}`, literal or bound, at most 50 (desktop `MaxOptions`).
    func options() -> [A2uiOption] {
        guard let array = value("options")?.array else { return [] }
        var out: [A2uiOption] = []
        for item in array where out.count < 50 {
            if let o = item.object {
                let value = str(o["value"])
                let label = o["label"] != nil ? str(o["label"]) : value
                let hint = o["description"] != nil ? str(o["description"]) : ""
                out.append(A2uiOption(value: value, label: label.isEmpty ? value : label, description: hint.isEmpty ? nil : hint))
            } else if let s = item.string {
                out.append(A2uiOption(value: s, label: s, description: nil))
            }
        }
        return out
    }
}

/// The first failing `@check`, once dirty (S6.k3).
struct A2uiCheckMessage: View {
    let node: A2uiNode

    var body: some View {
        if let message = node.visibleChecks().first {
            Text(verbatim: message).font(.footnote).foregroundStyle(.red).accessibilityIdentifier("S6.k3")
        }
    }
}

/// `label` above a group (RadioGroup, SegmentedControl, ChoicePicker, Select, DateTimeInput), the content, its check below.
struct A2uiFieldGroup<Content: View>: View {
    let node: A2uiNode
    @ViewBuilder let content: () -> Content

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            if node.has("label") { Text(verbatim: node.string("label")).font(.subheadline.weight(.medium)) }
            content()
            A2uiCheckMessage(node: node)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Button (variant primary / borderless / default) and Pressable (plain hit area). Label = the `child` drawn inline. Not
/// question-bound: disabled with the "Answer in the desktop" note (S6.k4); else disabled while checks fail or read-only.
struct A2uiActionButton: View {
    let node: A2uiNode
    let pressable: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            styled(Button { node.performAction() } label: { node.render(node.child(), inline: true) })
                .disabled(!node.actionEnabled)
                .accessibilityIdentifier(pressable ? "a2ui:Pressable.hit" : "a2ui:Button.btn")
            // An agent log (no action hook) is read-only: it shows the same "answer in the desktop" note as an unbound surface.
            if node.questionBound && node.ctx.onAction != nil {
                A2uiCheckMessage(node: node)
            } else {
                Text(L("a2ui_not_bound")).font(.footnote).foregroundStyle(.secondary).accessibilityIdentifier("S6.k4")
            }
        }
    }

    @ViewBuilder private func styled(_ b: some View) -> some View {
        if pressable {
            b.buttonStyle(.plain)
        } else {
            switch node.literal("variant") {
            case "primary": b.buttonStyle(.borderedProminent)
            case "borderless": b.buttonStyle(.borderless)
            default: b.buttonStyle(.bordered)
            }
        }
    }
}

/// TextField (variants shortText / longText / number / obscured) and TextArea (`rows`). `rows` nil = single line. number gets the
/// decimal keyboard (the text is still written as typed, as the desktop's input), obscured a SecureField.
struct A2uiTextInput: View {
    let node: A2uiNode
    let variant: String?
    let rows: Int?

    var body: some View {
        let label = node.string("label")
        let text = Binding(get: { node.string("value") }, set: { _ = node.write("value", .string($0)) })
        let prompt = node.has("placeholder") ? Text(verbatim: node.string("placeholder")) : nil
        let failing = !node.visibleChecks().isEmpty
        VStack(alignment: .leading, spacing: 4) {
            if !label.isEmpty { Text(verbatim: label).font(.subheadline.weight(.medium)) }
            field(text, prompt: prompt, label: label)
                .textFieldStyle(.roundedBorder)
                .overlay(RoundedRectangle(cornerRadius: 6).stroke(failing ? Color.red : Color.clear))
                .disabled(node.readOnly)
                .accessibilityIdentifier("a2ui:\(node.name).input")
            A2uiCheckMessage(node: node)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder private func field(_ text: Binding<String>, prompt: Text?, label: String) -> some View {
        if variant == "obscured" {
            SecureField(text: text, prompt: prompt) { Text(verbatim: label) }
        } else if let rows {
            TextField(text: text, prompt: prompt, axis: .vertical) { Text(verbatim: label) }.lineLimit(rows...max(rows, 12))
        } else {
            TextField(text: text, prompt: prompt) { Text(verbatim: label) }
                .keyboardType(variant == "number" ? .decimalPad : .default)
        }
    }
}

/// One radio / checkbox row; the whole row is the touch target.
struct A2uiOptionRow: View {
    let selected: Bool
    let radio: Bool
    let option: A2uiOption
    let enabled: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Image(systemName: radio ? (selected ? "largecircle.fill.circle" : "circle") : (selected ? "checkmark.square.fill" : "square"))
                    .foregroundStyle(selected ? DysonTheme.accent : Color.secondary)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 2) {
                    Text(verbatim: option.label)
                    if let d = option.description { Text(verbatim: d).font(.footnote).foregroundStyle(.secondary) }
                }
                Spacer(minLength: 0)
            }
            .padding(.vertical, 4)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .accessibilityAddTraits(selected ? .isSelected : [])
        .accessibilityAddTraits(radio ? [] : .isToggle)
    }
}

/// A selectable capsule (ChoicePicker chips, SegmentedControl with more than 4 options).
struct A2uiChip: View {
    let label: String
    let selected: Bool
    let enabled: Bool
    let action: () -> Void

    var body: some View {
        Button(action: action) {
            Text(verbatim: label)
                .font(.subheadline)
                .lineLimit(1)
                .padding(.horizontal, 12)
                .padding(.vertical, 6)
                .foregroundStyle(selected ? Color.white : Color.primary)
                .background(Capsule().fill(selected ? DysonTheme.accent : Color(uiColor: .tertiarySystemFill)))
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .accessibilityAddTraits(selected ? .isSelected : [])
    }
}

struct A2uiCheckBox: View {
    let node: A2uiNode

    var body: some View {
        let on = node.bool("value")
        VStack(alignment: .leading, spacing: 2) {
            A2uiOptionRow(selected: on, radio: false, option: A2uiOption(value: "", label: node.string("label"), description: nil),
                          enabled: !node.readOnly) { _ = node.write("value", .bool(!on)) }
            A2uiCheckMessage(node: node)
        }
    }
}

/// `value` is a string list; variant multipleSelection toggles entries, anything else is single choice (a one-entry list).
struct A2uiChoicePicker: View {
    let node: A2uiNode

    var body: some View {
        let multi = node.literal("variant") == "multipleSelection"
        let selected = node.stringList("value")
        let enabled = !node.readOnly
        let pick = { (v: String) in
            _ = node.write("value", .array(A2uiInputMath.toggled(selected, v, multi: multi).map { JSONValue.string($0) }))
        }
        A2uiFieldGroup(node: node) {
            if node.literal("displayStyle") == "chips" {
                A2uiWrapLayout(gap: 8) {
                    ForEach(Array(node.options().enumerated()), id: \.offset) { _, o in
                        A2uiChip(label: o.label, selected: selected.contains(o.value), enabled: enabled) { pick(o.value) }
                    }
                }
            } else {
                ForEach(Array(node.options().enumerated()), id: \.offset) { _, o in
                    A2uiOptionRow(selected: selected.contains(o.value), radio: !multi, option: o, enabled: enabled) { pick(o.value) }
                }
            }
        }
    }
}

struct A2uiRadioGroup: View {
    let node: A2uiNode

    var body: some View {
        let current = node.string("value")
        A2uiFieldGroup(node: node) {
            ForEach(Array(node.options().enumerated()), id: \.offset) { _, o in
                A2uiOptionRow(selected: o.value == current, radio: true, option: o, enabled: !node.readOnly) {
                    _ = node.write("value", .string(o.value))
                }
            }
        }
    }
}

struct A2uiRadio: View {
    let node: A2uiNode

    var body: some View {
        let option = node.literal("option") ?? ""
        VStack(alignment: .leading, spacing: 2) {
            A2uiOptionRow(selected: node.string("value") == option, radio: true,
                          option: A2uiOption(value: option, label: node.string("label"), description: nil),
                          enabled: !node.readOnly) { _ = node.write("value", .string(option)) }
            A2uiCheckMessage(node: node)
        }
    }
}

/// Form: optional title, then the children stacked with `gap` (default 2 = 8 pt).
struct A2uiForm: View {
    let node: A2uiNode

    var body: some View {
        let title = node.string("title")
        VStack(alignment: .leading, spacing: A2uiSpacing.points(node.literalNumber("gap"), default: 8)) {
            if !title.isEmpty { Text(verbatim: title).font(.headline).accessibilityAddTraits(.isHeader) }
            ForEach(Array(node.children().enumerated()), id: \.offset) { _, ref in
                node.render(ref).frame(maxWidth: .infinity, alignment: .leading)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}
