import SwiftUI

/// S0.b: icon, message, Retry. The message is the caller's (`common_server_error` for a 500).
struct InlineErrorRow: View {
    let message: String
    let onRetry: () -> Void

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 12) {
            Image(systemName: "exclamationmark.triangle.fill")
                .foregroundStyle(.yellow)
                .accessibilityHidden(true)
            Text(message)
                .frame(maxWidth: .infinity, alignment: .leading)
                .fixedSize(horizontal: false, vertical: true)
            Button(L("common_retry"), action: onRetry)
                .buttonStyle(.bordered)
                .accessibilityIdentifier("S0.b.retry")
        }
        .region("S0.b")
    }
}
