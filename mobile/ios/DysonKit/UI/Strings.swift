import Foundation

/// The DysonKit framework bundle: holds `Localizable.xcstrings` (generated from `mobile/strings/v1/strings.json`
/// by `scripts/gen-xcstrings.py`) and the shared assets (`DysonLogo`).
nonisolated public enum DysonKitBundle {
    private final class Marker {}
    public static let bundle = Bundle(for: Marker.self)
}

/// Localized copy for a shared strings key. `{N}` placeholders are `%N$@`: pass every argument as a String.
nonisolated public func L(_ key: String) -> String {
    DysonKitBundle.bundle.localizedString(forKey: key, value: nil, table: nil)
}

nonisolated public func L(_ key: String, _ args: String...) -> String {
    String(format: L(key), arguments: args)
}
