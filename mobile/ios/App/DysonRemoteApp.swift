import SwiftUI
import DysonKit

@main
struct DysonRemoteApp: App {
    /// The notification delegate must be set before launch finishes, or the tap that cold-started the app is lost.
    init() { AppRootView.prepare() }

    var body: some Scene {
        WindowGroup {
            AppRootView()
        }
    }
}
