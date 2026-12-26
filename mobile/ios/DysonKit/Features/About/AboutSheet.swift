import SwiftUI

/// S9 About (sheet from S1): version and api, licenses, close.
struct AboutSheet: View {
    let appVersion: String
    @Environment(\.dismiss) private var dismiss

    /// The app ships no third-party code; it is built only on Apple SDK frameworks (proper nouns, not copy).
    static let components = ["SwiftUI", "Foundation", "Network", "CryptoKit", "Security"]

    var body: some View {
        NavigationStack {
            List {
                Section {
                    HStack(spacing: 14) {
                        Image(decorative: "DysonLogo", bundle: DysonKitBundle.bundle)
                            .resizable()
                            .scaledToFit()
                            .frame(width: 44, height: 44)
                        VStack(alignment: .leading, spacing: 2) {
                            Text(L("app_name")).font(.headline)
                            Text(L("about_version", appVersion, String(Contract.apiMajor)))
                                .font(.subheadline)
                                .foregroundStyle(.secondary)
                                .accessibilityIdentifier("S9.version")
                        }
                    }
                    .padding(.vertical, 4)
                }
                Section {
                    NavigationLink(L("about_licenses")) { licenses }
                        .accessibilityIdentifier("S9.licenses")
                }
            }
            .navigationTitle(L("about_title"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button(L("common_close")) { dismiss() }
                        .accessibilityIdentifier("S9.close")
                }
            }
            .region("S9")
        }
        .presentationDetents([.medium, .large])
    }

    private var licenses: some View {
        List(Self.components, id: \.self) { Text("\($0) · Apple") }
            .navigationTitle(L("about_licenses"))
            .navigationBarTitleDisplayMode(.inline)
            .region("S9.list")
    }
}
