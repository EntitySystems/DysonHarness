import SwiftUI

// Inputs group, part 2: Select, SegmentedControl, Slider, DateTimeInput and the pure input math.

/// Pure helpers of the Inputs group (unit-tested in A2uiTextInputsTests).
nonisolated enum A2uiInputMath {
    /// ChoicePicker pick: single choice -> `[value]`; multi toggles `value` in `selected` (order kept).
    static func toggled(_ selected: [String], _ value: String, multi: Bool) -> [String] {
        guard multi else { return [value] }
        return selected.contains(value) ? selected.filter { $0 != value } : selected + [value]
    }

    /// Slider range as the desktop: min default 0, max default 100 (max <= min -> min + 1), step default 1 (<= 0 -> 1).
    static func sliderRange(min lo: Double?, max hi: Double?, step st: Double?) -> (min: Double, max: Double, step: Double) {
        let a = lo ?? 0
        let b = hi ?? 100
        let s = st ?? 1
        return (a, b <= a ? a + 1 : b, s <= 0 ? 1 : s)
    }

    /// `value` snapped to `min + k * step`, clamped to the range.
    static func snap(_ value: Double, min lo: Double, max hi: Double, step: Double) -> Double {
        let k = ((value - lo) / step).rounded()
        return Swift.min(Swift.max(lo + k * step, lo), hi)
    }

    /// A whole number is written as a JSON integer, anything else as a double.
    static func jsonNumber(_ d: Double) -> JSONValue {
        if d == d.rounded(), abs(d) < 1e15 { return .int(Int64(d)) }
        return .double(d)
    }

    /// Desktop `0.######` invariant text.
    static func numberText(_ d: Double) -> String {
        if d == d.rounded(), abs(d) < 1e15 { return String(Int64(d)) }
        var s = String(format: "%.6f", locale: Locale(identifier: "en_US_POSIX"), d)
        while s.hasSuffix("0") { s.removeLast() }
        if s.hasSuffix(".") { s.removeLast() }
        return s
    }

    /// Lenient ISO read of `yyyy-MM-dd`, `yyyy-MM-ddTHH:mm[:ss]` or `HH:mm[:ss]` (the desktop's accepted formats); nil otherwise.
    /// A time-only value has no year/month/day; a date-only one no hour/minute.
    static func parseIso(_ iso: String) -> DateComponents? {
        let s = iso.trimmingCharacters(in: .whitespaces)
        let parts = s.split(separator: "T", omittingEmptySubsequences: false)
        func ints(_ p: Substring, _ sep: Character) -> [Int]? {
            let f = p.split(separator: sep, omittingEmptySubsequences: false)
            guard f.allSatisfy({ !$0.isEmpty && $0.allSatisfy(\.isASCII) && $0.allSatisfy(\.isNumber) }) else { return nil }
            return f.compactMap { Int($0) }
        }
        func date(_ p: Substring) -> DateComponents? {
            guard p.count == 10, let v = ints(p, "-"), v.count == 3, (1...12).contains(v[1]) else { return nil }
            let leap = v[0] % 4 == 0 && (v[0] % 100 != 0 || v[0] % 400 == 0)
            let days = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][v[1] - 1]
            return (1...days).contains(v[2]) ? DateComponents(year: v[0], month: v[1], day: v[2]) : nil
        }
        func time(_ p: Substring) -> (Int, Int)? {
            guard p.count == 5 || p.count == 8, let v = ints(p, ":"), v.count >= 2, v.count <= 3,
                  (0...23).contains(v[0]), (0...59).contains(v[1]), v.count == 2 || (0...59).contains(v[2]) else { return nil }
            return (v[0], v[1])
        }
        if parts.count == 2 {
            guard var d = date(parts[0]), let t = time(parts[1]) else { return nil }
            d.hour = t.0
            d.minute = t.1
            return d
        }
        if s.contains(":") { return time(Substring(s)).map { DateComponents(hour: $0.0, minute: $0.1) } }
        return date(Substring(s))
    }

    /// The ISO text the desktop's native input of the same kind writes: `yyyy-MM-dd`, `yyyy-MM-ddTHH:mm` or `HH:mm`.
    static func formatIso(_ c: DateComponents, date: Bool, time: Bool) -> String {
        let d = String(format: "%04ld-%02ld-%02ld", c.year ?? 2000, c.month ?? 1, c.day ?? 1)
        let t = String(format: "%02ld:%02ld", c.hour ?? 0, c.minute ?? 0)
        if date && time { return d + "T" + t }
        return time ? t : d
    }

    /// The `Date` of `c` in `calendar` (missing date parts -> 2000-01-01, missing time -> 00:00).
    static func toDate(_ c: DateComponents, _ calendar: Calendar) -> Date? {
        calendar.date(from: DateComponents(year: c.year ?? 2000, month: c.month ?? 1, day: c.day ?? 1, hour: c.hour ?? 0, minute: c.minute ?? 0))
    }

    /// The picker range from min / max; nil bounds are open, an inverted pair is ignored.
    static func range(min lo: Date?, max hi: Date?) -> (Date?, Date?) {
        if let lo, let hi, lo > hi { return (nil, nil) }
        return (lo, hi)
    }

    /// `d` clamped into [lo, hi].
    static func clamp(_ d: Date, _ lo: Date?, _ hi: Date?) -> Date {
        var out = d
        if let lo, out < lo { out = lo }
        if let hi, out > hi { out = hi }
        return out
    }
}

/// Select: a menu of the options; the field shows the selected label, else the placeholder.
struct A2uiSelect: View {
    let node: A2uiNode

    var body: some View {
        let options = node.options()
        let current = node.string("value")
        let shown = options.first { $0.value == current }?.label
        A2uiFieldGroup(node: node) {
            Menu {
                ForEach(Array(options.enumerated()), id: \.offset) { _, o in
                    Button { _ = node.write("value", .string(o.value)) } label: {
                        if o.value == current { Label { Text(verbatim: o.menuText) } icon: { Image(systemName: "checkmark") } }
                        else { Text(verbatim: o.menuText) }
                    }
                }
            } label: {
                HStack {
                    Text(verbatim: shown ?? node.string("placeholder")).foregroundStyle(shown == nil ? Color.secondary : Color.primary).lineLimit(1)
                    Spacer(minLength: 8)
                    Image(systemName: "chevron.up.chevron.down").font(.footnote).foregroundStyle(.secondary).accessibilityHidden(true)
                }
                .padding(.horizontal, 10)
                .padding(.vertical, 8)
                .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            }
            .disabled(node.readOnly)
            .accessibilityIdentifier("a2ui:Select.input")
        }
    }
}

/// Up to 4 options: a segmented picker; more become horizontally scrolling chips.
struct A2uiSegmented: View {
    let node: A2uiNode

    var body: some View {
        let options = node.options()
        let current = node.string("value")
        let enabled = !node.readOnly
        A2uiFieldGroup(node: node) {
            if options.count <= 4 {
                // Tags are indices: option values never reach the view tree.
                Picker(selection: Binding<Int?>(get: { options.firstIndex { $0.value == current } },
                                                set: { i in if let i, options.indices.contains(i) { _ = node.write("value", .string(options[i].value)) } })) {
                    ForEach(Array(options.enumerated()), id: \.offset) { i, o in Text(verbatim: o.label).tag(Optional(i)) }
                } label: { Text(verbatim: node.string("label")) }
                    .pickerStyle(.segmented)
                    .disabled(!enabled)
            } else {
                ScrollView(.horizontal, showsIndicators: false) {
                    HStack(spacing: 8) {
                        ForEach(Array(options.enumerated()), id: \.offset) { _, o in
                            A2uiChip(label: o.label, selected: o.value == current, enabled: enabled) { _ = node.write("value", .string(o.value)) }
                        }
                    }
                }
            }
        }
    }
}

/// Slider: label + value/unit header, the track (snapped to `step`), mark captions, check.
struct A2uiSlider: View {
    let node: A2uiNode

    var body: some View {
        let r = A2uiInputMath.sliderRange(min: node.number("min"), max: node.number("max"), step: node.number("step"))
        let value = min(max(node.number("value") ?? r.min, r.min), r.max)
        let marks: [String] = (node.value("marks")?.array ?? []).prefix(12).compactMap { (m: JSONValue) -> String? in
            guard let o = m.object else { return nil }
            let label = node.str(o["label"])
            if !label.isEmpty { return label }
            return node.num(o["value"]).map(A2uiInputMath.numberText)
        }
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(verbatim: node.string("label")).font(.subheadline.weight(.medium))
                Spacer()
                Text(verbatim: A2uiInputMath.numberText(value) + node.string("unit"))
                    .font(.subheadline.monospacedDigit())
                    .accessibilityIdentifier("a2ui:Slider.value")
            }
            Slider(value: Binding(get: { value }, set: { v in
                _ = node.write("value", A2uiInputMath.jsonNumber(A2uiInputMath.snap(v, min: r.min, max: r.max, step: r.step)))
            }), in: r.min...r.max)
            .disabled(node.readOnly)
            .accessibilityLabel(Text(verbatim: node.string("label")))
            .accessibilityValue(Text(verbatim: A2uiInputMath.numberText(value) + node.string("unit")))
            .accessibilityIdentifier("a2ui:Slider.input")
            if !marks.isEmpty {
                HStack {
                    ForEach(Array(marks.enumerated()), id: \.offset) { i, m in
                        if i > 0 { Spacer(minLength: 4) }
                        Text(verbatim: m).font(.caption).foregroundStyle(.secondary)
                    }
                }
            }
            A2uiCheckMessage(node: node)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// DateTimeInput: the native compact DatePicker (date, time, or both: enableDate default on, enableTime off), limited to min/max,
/// writing the desktop's ISO text. An empty value shows today (clamped) with an OK button that writes it.
struct A2uiDateTimeInput: View {
    let node: A2uiNode
    @Environment(\.calendar) private var calendar

    var body: some View {
        let date = !node.has("enableDate") || node.bool("enableDate")
        let time = node.has("enableTime") && node.bool("enableTime")
        let showDate = date || !time
        let parse = { (s: String) in A2uiInputMath.parseIso(s).flatMap { A2uiInputMath.toDate(Self.align($0, date: showDate), calendar) } }
        let bounds = A2uiInputMath.range(min: parse(node.string("min")), max: parse(node.string("max")))
        let current = parse(node.string("value"))
        let shown = A2uiInputMath.clamp(current ?? Self.today(calendar, date: showDate), bounds.0, bounds.1)
        let write = { (d: Date) in
            var c = calendar.dateComponents([.year, .month, .day, .hour, .minute], from: d)
            c.calendar = nil
            _ = node.write("value", .string(A2uiInputMath.formatIso(c, date: showDate, time: time)))
        }
        let selection = Binding(get: { shown }, set: { write($0) })
        let parts: DatePickerComponents = showDate && time ? [.date, .hourAndMinute] : time ? .hourAndMinute : .date
        A2uiFieldGroup(node: node) {
            HStack(spacing: 8) {
                picker(selection, bounds.0, bounds.1, parts).labelsHidden().accessibilityIdentifier("a2ui:DateTimeInput.input")
                if current == nil && !node.readOnly {
                    Button(L("a2ui_input_ok")) { write(shown) }.buttonStyle(.bordered).accessibilityIdentifier("a2ui:DateTimeInput.set")
                }
            }
            .disabled(node.readOnly)
        }
    }

    @ViewBuilder private func picker(_ sel: Binding<Date>, _ lo: Date?, _ hi: Date?, _ parts: DatePickerComponents) -> some View {
        let label = Text(verbatim: node.string("label"))
        switch (lo, hi) {
        case let (lo?, hi?): DatePicker(selection: sel, in: lo...hi, displayedComponents: parts) { label }
        case let (lo?, nil): DatePicker(selection: sel, in: lo..., displayedComponents: parts) { label }
        case let (nil, hi?): DatePicker(selection: sel, in: ...hi, displayedComponents: parts) { label }
        default: DatePicker(selection: sel, displayedComponents: parts) { label }
        }
    }

    /// A time-only input compares times on one reference day: the date parts are dropped.
    private static func align(_ c: DateComponents, date: Bool) -> DateComponents {
        date ? c : DateComponents(hour: c.hour, minute: c.minute)
    }

    private static func today(_ calendar: Calendar, date: Bool) -> Date {
        var c = calendar.dateComponents([.year, .month, .day, .hour, .minute], from: Date())
        if !date { c = DateComponents(hour: c.hour, minute: c.minute) }
        return A2uiInputMath.toDate(c, calendar) ?? Date()
    }
}
