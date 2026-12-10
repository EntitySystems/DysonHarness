import Foundation

/// Port of the engine's `DysonA2uiFormat`: number, currency (en-US "$1,234.50"), percent, compact (1.2k, 3.4M, 5.6B) and date
/// (yyyy-MM-dd). Invariant formatting only (no Locale involved); never throws. Shared fixture: `a2ui-binding-cases.json`.
nonisolated enum A2uiFormat {
    /// Unknown formats and nil fall back to "number". Non-finite values give "".
    static func number(_ value: Double, format: String?, unit: String? = nil) -> String {
        guard value.isFinite else { return "" }
        let text: String
        switch format {
        case "currency": text = currency(value)
        case "percent": text = custom(value, decimals: 2, grouping: false) + "%"
        case "compact": text = compact(value)
        default: text = custom(value, decimals: 2, grouping: true)
        }
        guard let unit, !unit.isEmpty, format != "currency", format != "percent" else { return text }
        return "\(text) \(unit)"
    }

    /// "$1,234.50" / "-$1,234.50" (the absolute value to 2 decimals, exact decimal expansion, half away from zero).
    static func currency(_ value: Double) -> String {
        guard value.isFinite else { return "" }
        var d = Decimal10(abs(value))
        d.round(keep: d.point + 2)
        let (int, frac) = d.isZero ? ("0", "00") : d.parts()
        let cents = String((frac + "00").prefix(2))
        return (value < 0 ? "-$" : "$") + group(int) + "." + cents
    }

    /// 1234 -> 1.2k, 3400000 -> 3.4M. Below 1000 the number is kept (up to 2 decimals).
    static func compact(_ value: Double) -> String {
        guard value.isFinite else { return "" }
        let magnitude = abs(value)
        let sign = value < 0 ? "-" : ""
        for (divisor, suffix) in steps where magnitude >= divisor {
            return sign + custom(magnitude / divisor, decimals: 1, grouping: false) + suffix
        }
        return custom(value, decimals: 2, grouping: false)
    }

    /// ISO 8601 date or date-time -> yyyy-MM-dd (the date as written, no time-zone shift); anything unparsable is returned as given.
    /// ponytail: ISO forms only (the engine's DateTimeOffset.TryParse also takes culture-style dates); upgrade path: more patterns.
    static func date(_ iso: String?) -> String {
        guard let iso, !iso.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return "" }
        let s = iso.trimmingCharacters(in: .whitespacesAndNewlines)
        let pattern = #/([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:[.,][0-9]+)?)?(?:Z|[+-][0-9]{2}(?::?[0-9]{2})?)?)?/#
        guard let m = s.wholeMatch(of: pattern),
              let y = Int(m.output.1), let mo = Int(m.output.2), let d = Int(m.output.3),
              (1...12).contains(mo), d >= 1, d <= daysIn(month: mo, year: y) else { return iso }
        if let h = m.output.4 { guard let hh = Int(h), hh < 24 else { return iso } }
        if let mi = m.output.5 { guard let mm = Int(mi), mm < 60 else { return iso } }
        if let sec = m.output.6 { guard let ss = Int(sec), ss < 60 else { return iso } }
        return "\(m.output.1)-\(m.output.2)-\(m.output.3)"
    }

    private static let steps: [(Double, String)] = [(1e12, "T"), (1e9, "B"), (1e6, "M"), (1e3, "k")]

    private static func daysIn(month: Int, year: Int) -> Int {
        switch month {
        case 2: (year % 4 == 0 && year % 100 != 0) || year % 400 == 0 ? 29 : 28
        case 4, 6, 9, 11: 30
        default: 31
        }
    }

    /// .NET custom format "0.##" / "#,##0.##" / "0.#": the double is cut to 15 significant digits first, then rounded half away from
    /// zero at `decimals`; trailing zeros drop; a value that rounds to zero prints without a sign.
    private static func custom(_ value: Double, decimals: Int, grouping: Bool) -> String {
        guard value.isFinite else { return "" }
        var d = Decimal10(abs(value))
        d.round(keep: 15)
        d.round(keep: d.point + decimals)
        if d.isZero { return "0" }
        let (int, fraction) = d.parts()
        var frac = fraction
        while frac.last == "0" { frac.removeLast() }
        return (value < 0 ? "-" : "") + (grouping ? group(int) : int) + (frac.isEmpty ? "" : "." + frac)
    }

    private static func group(_ int: String) -> String {
        var out = ""
        let chars = Array(int)
        for (i, c) in chars.enumerated() {
            if i > 0, (chars.count - i) % 3 == 0 { out.append(",") }
            out.append(c)
        }
        return out
    }
}

/// Exact-ish decimal digits of a non-negative double: value = 0.d1d2d3... x 10^point (41 significant digits from printf, which is
/// exact for the binary value far beyond the 15 digits .NET keeps). Rounding is half up on the digit string.
nonisolated private struct Decimal10 {
    var digits: [UInt8]
    var point: Int

    init(_ value: Double) {
        let s = String(format: "%.40e", value) // d.dddd...e+XX, POSIX decimal point
        let halves = s.split(separator: "e")
        let mantissa = halves.first.map { $0.filter { $0 != "." } } ?? "0"
        digits = mantissa.compactMap { $0.wholeNumberValue.map(UInt8.init) }
        point = (halves.count > 1 ? Int(halves[1]) : nil).map { $0 + 1 } ?? 0
    }

    var isZero: Bool { digits.allSatisfy { $0 == 0 } }

    /// Keep the first `keep` digits, rounding half up; negative `keep` rounds to zero.
    mutating func round(keep: Int) {
        if keep >= digits.count { return }
        if keep < 0 { digits = []; return }
        let up = digits[keep] >= 5
        digits = Array(digits[0..<keep])
        guard up else { return }
        var i = keep - 1
        while i >= 0 {
            if digits[i] == 9 { digits[i] = 0; i -= 1 } else { digits[i] += 1; break }
        }
        if i < 0 { digits.insert(1, at: 0); point += 1 }
    }

    /// Integer and fraction digit strings (the integer part is "0" when the value is below 1).
    func parts() -> (String, String) {
        func text(_ ds: ArraySlice<UInt8>) -> String { String(ds.map { Character(String($0)) }) }
        let intCount = max(0, point)
        let int = point > 0 ? text(digits.prefix(intCount)) + String(repeating: "0", count: max(0, intCount - digits.count)) : "0"
        let frac = String(repeating: "0", count: max(0, -point)) + text(digits.dropFirst(intCount))
        return (int, frac)
    }
}
