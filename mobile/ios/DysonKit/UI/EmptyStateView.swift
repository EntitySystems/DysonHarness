import SwiftUI

/// S0.c: icon, title, body and at most one action (also the layout of S3.c outcomes and S8).
struct EmptyStateView<Actions: View>: View {
    let id: String
    let systemImage: String
    let title: String
    let message: String
    @ViewBuilder var actions: Actions

    var body: some View {
        ContentUnavailableView {
            Label(title, systemImage: systemImage)
        } description: {
            Text(message)
        } actions: {
            actions
        }
        .region(id)
    }
}
