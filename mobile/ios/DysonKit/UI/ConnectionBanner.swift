import SwiftUI

/// S0.a: a strip under the top bar, hidden while connected or idle. Blocking states are not banners (they open S8).
struct ConnectionBanner: View {
    let state: ConnState
    let hostName: String
    let onRetry: () -> Void

    struct Content: Equatable {
        var text: String
        var retry: Bool
        var busy: Bool
    }

    static func content(_ state: ConnState, hostName: String) -> Content? {
        switch state {
        case .connecting: Content(text: L("banner_connecting"), retry: false, busy: true)
        case .reconnecting(_, let s): Content(text: L("banner_reconnecting", String(s)), retry: true, busy: true)
        case .rateLimited(let s): Content(text: L("banner_rate_limited", String(s)), retry: false, busy: false)
        case .offline(let reason?) where reason == ConnectionSupervisor.unreachableReason:
            Content(text: L("banner_unreachable", hostName), retry: true, busy: false)
        case .offline: Content(text: L("banner_offline"), retry: false, busy: false)
        case .idle, .connected, .unauthorized, .identityChanged, .incompatible: nil
        }
    }

    var body: some View {
        if let c = Self.content(state, hostName: hostName) {
            HStack(spacing: 12) {
                if c.busy {
                    ProgressView().controlSize(.small)
                } else {
                    Image(systemName: "wifi.exclamationmark").foregroundStyle(.secondary).accessibilityHidden(true)
                }
                Text(c.text)
                    .font(.subheadline)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .fixedSize(horizontal: false, vertical: true)
                if c.retry {
                    Button(L("banner_retry_now"), action: onRetry)
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                        .accessibilityIdentifier("S0.a.retry")
                }
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 10)
            .frame(maxWidth: .infinity)
            .background(.bar)
            .region("S0.a")
        }
    }
}
