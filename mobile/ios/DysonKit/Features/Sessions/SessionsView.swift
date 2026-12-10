import SwiftUI

/// S5 Sessions (F16, F18): the Meta Agent section, then the other sessions by last activity. Refreshes on open, on pull and
/// after every reconnect (`supervisor.epoch`). Navigation is the caller's (`onOpen`).
struct SessionsView: View {
    let supervisor: ConnectionSupervisor
    let hostName: String
    let onOpen: (SessionDto) -> Void

    @State private var model: SessionsModel

    init(supervisor: ConnectionSupervisor, bus: AppEventBus, workDir: WorkDirectoryDto, hostName: String, onOpen: @escaping (SessionDto) -> Void) {
        self.supervisor = supervisor
        self.hostName = hostName
        self.onOpen = onOpen
        _model = State(initialValue: SessionsModel(supervisor: supervisor, bus: bus, workDir: workDir))
    }

    var body: some View {
        ZStack { // not a Group: it would forward `.region("S5")` onto the child and replace its identifier
            if model.loading && !model.error {
                ProgressView(L("common_loading")).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if model.isEmpty && !model.error {
                EmptyStateView(id: "S0.c", systemImage: "bubble.left.and.bubble.right", title: L("sessions_empty_title"), message: L("sessions_empty_body")) {
                    EmptyView()
                }
            } else {
                list
            }
        }
        .safeAreaInset(edge: .top, spacing: 0) {
            ConnectionBanner(state: supervisor.state, hostName: hostName, onRetry: supervisor.retryNow)
        }
        .navigationTitle(model.workDir.name)
        .navigationBarTitleDisplayMode(.inline)
        .task(id: supervisor.repository == nil ? -1 : supervisor.epoch) { await model.run() }
        .region("S5")
    }

    private var list: some View {
        List {
            if model.error && model.isEmpty {
                Section { InlineErrorRow(message: L("common_server_error")) { Task { await model.refresh() } } }
            }
            if !model.meta.isEmpty {
                Section {
                    ForEach(model.meta) { row($0) }
                } header: {
                    header("sessions_meta", id: "S5.c")
                }
            }
            if !model.other.isEmpty {
                Section {
                    ForEach(model.other) { row($0) }
                } header: {
                    header("sessions_other", id: "S5.d")
                }
            }
        }
        .listStyle(.insetGrouped)
        .refreshable { await model.refresh() }
    }

    private func header(_ key: String, id: String) -> some View {
        Text(L(key)).accessibilityAddTraits(.isHeader).accessibilityIdentifier(id)
    }

    private func row(_ s: SessionDto) -> some View {
        Button {
            onOpen(s)
        } label: {
            HStack(spacing: 12) {
                // Filled = busy, hollow = idle: the state is never colour alone (and is spoken as the row's value).
                Image(systemName: s.isBusy ? "circle.fill" : "circle")
                    .font(.caption2)
                    .foregroundStyle(s.isBusy ? Color.green : Color.secondary)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 2) {
                    Text(Self.title(s)).foregroundStyle(.primary).lineLimit(2)
                    Text([s.agentMode, relativeTime(s.lastActivityUtc)].compactMap { $0 }.joined(separator: " · "))
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                if s.queuedCount > 0 {
                    Text(L("sessions_queued", String(s.queuedCount)))
                        .font(.caption.weight(.semibold))
                        .foregroundStyle(.secondary)
                        .padding(.horizontal, 8)
                        .padding(.vertical, 3)
                        .background(.quaternary, in: Capsule())
                        .fixedSize()
                }
            }
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .tint(.primary)
        .accessibilityValue(L(s.isBusy ? "sessions_busy" : "sessions_idle"))
        .accessibilityIdentifier("S5.row")
    }

    /// The session title, falling back to its agent mode.
    static func title(_ s: SessionDto) -> String {
        if let t = s.title, !t.trimmingCharacters(in: .whitespaces).isEmpty { return t }
        return s.agentMode
    }
}
