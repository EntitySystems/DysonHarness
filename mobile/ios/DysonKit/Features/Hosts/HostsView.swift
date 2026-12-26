import SwiftUI
import UIKit

/// S1 Hosts. Navigation is the caller's: `onOpen` pushes a route.
struct HostsView: View {
    let model: HostsModel
    let onOpen: (Route) -> Void
    let onEnterAddress: () -> Void
    let onAbout: () -> Void
    /// Opens the S12 sheet (F34).
    let onSettings: () -> Void

    @State private var forgetting: KnownHost?
    @Environment(\.openURL) private var openURL

    var body: some View {
        Group {
            if model.isEmpty && !model.failed && model.status != .denied {
                EmptyStateView(id: "S1.d", systemImage: "desktopcomputer", title: L("hosts_empty_title"), message: L("hosts_empty_body")) {
                    Button(L("hosts_enter_address"), action: onEnterAddress)
                        .buttonStyle(.borderedProminent)
                        .accessibilityIdentifier("S1.d.enter")
                }
            } else {
                list
            }
        }
        .navigationTitle(L("hosts_title"))
        .navigationBarTitleDisplayMode(.large)
        .toolbar {
            ToolbarItem(placement: .topBarLeading) {
                Image(decorative: "DysonLogo", bundle: DysonKitBundle.bundle)
                    .resizable()
                    .scaledToFit()
                    .frame(width: DysonTheme.logoSize, height: DysonTheme.logoSize)
            }
            ToolbarItemGroup(placement: .topBarTrailing) {
                Button(action: onEnterAddress) {
                    Label(L("hosts_enter_address"), systemImage: "plus")
                }
                .accessibilityIdentifier("S1.a.enter")
                Menu {
                    Button(L("hosts_settings"), systemImage: "gearshape", action: onSettings)
                        .accessibilityIdentifier("S1.a.settings")
                    Button(L("hosts_about"), systemImage: "info.circle", action: onAbout)
                        .accessibilityIdentifier("S1.a.about")
                } label: {
                    Image(systemName: "ellipsis.circle")
                }
                .accessibilityIdentifier("S1.a.overflow")
            }
        }
        .confirmationDialog(
            L("hosts_forget_confirm_title"),
            isPresented: Binding(get: { forgetting != nil }, set: { if !$0 { forgetting = nil } }),
            titleVisibility: .visible,
            presenting: forgetting
        ) { host in
            Button(L("hosts_forget"), role: .destructive) { Task { await model.forget(host.id) } }
                .accessibilityIdentifier("S1.b.forget_confirm")
            Button(L("common_cancel"), role: .cancel) {}
        } message: { _ in
            Text(L("hosts_forget_confirm_body"))
        }
        .task(id: model.scan) { await model.run() }
        .region("S1")
    }

    private var list: some View {
        List {
            if model.failed {
                Section { InlineErrorRow(message: L("hosts_discovery_failed"), onRetry: model.retryDiscovery) }
            }
            if model.status == .denied {
                Section { deniedCard }
            }
            if let name = model.unreachable {
                Section { InlineErrorRow(message: L("hosts_resolve_failed", name), onRetry: model.retryDiscovery) }
            }
            if !model.paired.isEmpty {
                Section {
                    ForEach(model.paired) { pairedRow($0) }
                } header: {
                    Text(L("hosts_paired")).accessibilityIdentifier("S1.b")
                }
            }
            Section {
                ForEach(model.onNetwork) { discoveredRow($0) }
            } header: {
                HStack(spacing: 8) {
                    Text(L("hosts_on_network"))
                    if !model.failed && model.status != .denied { ProgressView().controlSize(.mini) }
                }
                .region("S1.c")
            }
        }
        .listStyle(.insetGrouped)
    }

    /// Local network permission denied (physical device only): open the app's Settings page or enter the address.
    private var deniedCard: some View {
        VStack(alignment: .leading, spacing: 12) {
            Label(L("hosts_local_network_denied"), systemImage: "wifi.slash")
                .fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 12) {
                Button(L("hosts_settings")) {
                    if let url = URL(string: UIApplication.openSettingsURLString) { openURL(url) }
                }
                .buttonStyle(.borderedProminent)
                Button(L("hosts_enter_address"), action: onEnterAddress)
                    .buttonStyle(.bordered)
            }
        }
        .padding(.vertical, 4)
    }

    private func pairedRow(_ row: PairedRow) -> some View {
        Button {
            Task { onOpen(await model.open(row)) }
        } label: {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(row.host.name).foregroundStyle(.primary)
                    HStack(spacing: 6) {
                        Circle()
                            .fill(row.online ? Color.green : Color.secondary)
                            .frame(width: 8, height: 8)
                            .accessibilityHidden(true)
                        Text(statusLine(row))
                    }
                    .font(.subheadline)
                    .foregroundStyle(.secondary)
                }
                Spacer(minLength: 8)
                trailing(busy: model.busyId == row.id)
            }
            .contentShape(Rectangle())
        }
        .tint(.primary) // row text keeps the label colours; the accent is for actions
        .disabled(model.busyId != nil)
        .accessibilityIdentifier("S1.b.row")
        .swipeActions(edge: .trailing) {
            Button(L("hosts_forget")) { forgetting = row.host }
                .tint(.red)
                .accessibilityIdentifier("S1.b.forget")
        }
        .contextMenu {
            Button(L("hosts_forget"), systemImage: "trash", role: .destructive) { forgetting = row.host }
        }
    }

    private func discoveredRow(_ host: DiscoveredHost) -> some View {
        Button {
            Task { if let route = await model.open(host) { onOpen(route) } }
        } label: {
            HStack(spacing: 12) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(host.name).foregroundStyle(host.compatible ? .primary : .secondary)
                    if let ver = host.ver {
                        Text(ver).font(.subheadline).foregroundStyle(.secondary)
                    }
                }
                Spacer(minLength: 8)
                if !host.compatible {
                    Text(L("hosts_incompatible"))
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(.quaternary, in: Capsule())
                }
                trailing(busy: model.busyId == host.id)
            }
            .contentShape(Rectangle())
        }
        .tint(.primary)
        .disabled(model.busyId != nil)
        .accessibilityIdentifier("S1.c.row")
    }

    @ViewBuilder private func trailing(busy: Bool) -> some View {
        if busy {
            ProgressView()
        } else {
            Image(systemName: "chevron.forward")
                .font(.footnote.weight(.semibold))
                .foregroundStyle(.tertiary)
                .accessibilityHidden(true)
        }
    }

    private func statusLine(_ row: PairedRow) -> String {
        if row.needsPairing { return L("hosts_needs_pairing") }
        let status = L(row.online ? "hosts_online" : "hosts_offline")
        guard let s = row.host.pairedUtc, let date = try? Date(s, strategy: .iso8601) else { return status }
        return "\(status) · \(date.formatted(.relative(presentation: .named)))"
    }
}
