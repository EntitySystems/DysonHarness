import SwiftUI

/// S4 placeholder (Part 1): proves the connection end to end with the host's work directories. Part 2 replaces it with
/// the real S4 (row taps open the Meta root).
struct WorkDirsPlaceholderView: View {
    let host: KnownHost
    let supervisor: ConnectionSupervisor
    let onSwitchHost: () -> Void

    @State private var dirs: [WorkDirectoryDto]?
    @State private var failed = false

    var body: some View {
        Group {
            if let dirs, dirs.isEmpty {
                EmptyStateView(id: "S4.c", systemImage: "folder", title: L("workdirs_empty_title"), message: L("workdirs_empty_body")) {
                    EmptyView()
                }
            } else if dirs == nil && !failed && supervisor.state == .connected {
                ProgressView(L("common_loading")).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                list
            }
        }
        .safeAreaInset(edge: .top, spacing: 0) {
            ConnectionBanner(state: supervisor.state, hostName: host.name, onRetry: supervisor.retryNow)
        }
        .navigationTitle(host.name)
        .navigationBarTitleDisplayMode(.inline)
        .toolbar {
            ToolbarItem(placement: .principal) {
                VStack(spacing: 0) {
                    Text(host.name).font(.headline)
                    Text(L("workdirs_title")).font(.caption).foregroundStyle(.secondary)
                }
                .accessibilityElement(children: .combine)
                .accessibilityAddTraits(.isHeader)
                .accessibilityIdentifier("S4.a")
            }
            ToolbarItem(placement: .topBarTrailing) {
                Button(L("workdirs_switch_host"), action: onSwitchHost)
                    .accessibilityIdentifier("S4.a.switch")
            }
        }
        .onAppear { supervisor.connect(to: host.endpoint) }
        .task(id: supervisor.repository == nil ? -1 : supervisor.epoch) { await load() }
        .region("S4")
    }

    private var list: some View {
        List {
            if failed {
                InlineErrorRow(message: L("common_server_error")) { Task { await load() } }
            }
            if let dirs, !dirs.isEmpty {
                Section {
                    ForEach(dirs) { dir in
                        VStack(alignment: .leading, spacing: 2) {
                            Text(dir.name)
                            Text(dir.path)
                                .font(.subheadline)
                                .foregroundStyle(.secondary)
                                .lineLimit(1)
                                .truncationMode(.middle)
                        }
                        .accessibilityElement(children: .combine)
                        .accessibilityIdentifier("S4.c.row")
                    }
                } header: {
                    Text(L("notif_connected", host.name))
                }
            }
        }
        .refreshable { await load() }
        .region("S4.c")
    }

    private func load() async {
        guard let repository = supervisor.repository else { return }
        do {
            dirs = try await repository.listWorkDirectories().sorted { ($0.lastOpenedUtc ?? "") > ($1.lastOpenedUtc ?? "") }
            failed = false
        } catch is CancellationError {
            // refresh or task replaced: not a server error
        } catch {
            failed = true
        }
    }
}
