import SwiftUI

/// Root of the app. Skeleton placeholder; the hosts flow replaces it.
public struct AppRootView: View {
    public init() {}

    public var body: some View {
        VStack(spacing: 16) {
            Image("DysonLogo", bundle: DysonKitBundle.bundle)
                .resizable()
                .frame(width: 56, height: 56)
                .accessibilityHidden(true)
            Text(L("app_name"))
                .font(.title2)
        }
        .accessibilityIdentifier("S1")
    }
}
