import SwiftUI

/// "5 minutes ago" for a server timestamp; nil when absent or malformed (S4 trailing time, S5 supporting line).
func relativeTime(_ utc: String?) -> String? {
    // A desktop clock slightly ahead of the phone must not read "in 2 minutes": clamp to now.
    DysonDate.parse(utc).map { min($0, Date()).formatted(.relative(presentation: .named)) }
}

/// S4 Work directories (F15, F31). Navigation is the caller's: `onOpenMeta` resets the stack to the directory's Meta root,
/// `onUnsupported` (a desktop without `OpenMetaSession`) pushes S5, `onSwitchHost` goes back to S1.
struct WorkDirsView: View {
    let host: KnownHost
    let supervisor: ConnectionSupervisor
    let onOpenMeta: (WorkDirectoryDto, SessionDto) -> Void
    let onUnsupported: (WorkDirectoryDto) -> Void
    let onSwitchHost: () -> Void

    @State private var model: WorkDirsModel
    /// The running open; cancelled when S4 goes away so a late result cannot navigate on a host the user already left.
    @State private var openTask: Task<Void, Never>?
    @Environment(\.dynamicTypeSize) private var typeSize

    init(
        host: KnownHost, supervisor: ConnectionSupervisor, onOpenMeta: @escaping (WorkDirectoryDto, SessionDto) -> Void,
        onUnsupported: @escaping (WorkDirectoryDto) -> Void, onSwitchHost: @escaping () -> Void
    ) {
        self.host = host
        self.supervisor = supervisor
        self.onOpenMeta = onOpenMeta
        self.onUnsupported = onUnsupported
        self.onSwitchHost = onSwitchHost
        _model = State(initialValue: WorkDirsModel(supervisor: supervisor))
    }

    var body: some View {
        // Two children so "S4" becomes its own container: with a single child the identifier is forwarded onto the List and
        // replaces its "S4.c".
        ZStack {
            Color.clear.accessibilityHidden(true)
            if model.loading && !model.error {
                ProgressView(L("common_loading")).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else if model.isEmpty {
                EmptyStateView(id: "S0.c", systemImage: "folder", title: L("workdirs_empty_title"), message: L("workdirs_empty_body")) {
                    EmptyView()
                }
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
                    Text(host.name).font(.headline).lineLimit(1)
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
        .onDisappear {
            openTask?.cancel()
            openTask = nil
        }
        .task(id: supervisor.repository == nil ? -1 : supervisor.epoch) { await model.run() }
        .onChange(of: supervisor.state) { _, state in
            // No visible header (parity with Android): VoiceOver hears that the host is reachable again.
            if state == .connected { AccessibilityNotification.Announcement(L("workdirs_connected", host.name)).post() }
        }
        .region("S4")
    }

    private var list: some View {
        List {
            if let failed = model.openFailed {
                Section { InlineErrorRow(message: L("common_server_error")) { open(failed) } }
            }
            if model.error && model.items.isEmpty {
                Section { InlineErrorRow(message: L("common_server_error")) { Task { await model.refresh() } } }
            }
            if !model.items.isEmpty {
                Section { ForEach(model.items) { row($0) } }
            }
        }
        .listStyle(.insetGrouped)
        .refreshable { await model.refresh() }
        .region("S4.c")
    }

    private func row(_ dir: WorkDirectoryDto) -> some View {
        let opening = model.opening == dir.id
        // Accessibility text sizes stack the trailing time under the name instead of squeezing the path.
        let layout = typeSize.isAccessibilitySize
            ? AnyLayout(VStackLayout(alignment: .leading, spacing: 4)) : AnyLayout(HStackLayout(spacing: 12))
        return Button {
            open(dir)
        } label: {
            layout {
                VStack(alignment: .leading, spacing: 2) {
                    Text(dir.name).foregroundStyle(.primary)
                    Text(dir.path)
                        .font(.subheadline)
                        .foregroundStyle(.secondary)
                        .lineLimit(1)
                        .truncationMode(.middle)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                if opening {
                    ProgressView().accessibilityIdentifier("S4.c.opening")
                } else if let time = relativeTime(dir.lastOpenedUtc) {
                    Text(time).font(.subheadline).foregroundStyle(.secondary).fixedSize()
                }
            }
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .tint(.primary) // row text keeps the label colours; the accent is for actions
        .accessibilityValue(opening ? L("common_loading") : "")
        .accessibilityIdentifier("S4.c.row")
    }

    /// Row tap and the S0.b Retry. Taps while another directory opens are ignored by the model.
    private func open(_ dir: WorkDirectoryDto) {
        guard model.opening == nil else { return } // keep the running open's handle
        let hostId = host.id
        openTask = Task {
            let meta = await model.open(dir)
            // Back / Switch desktop while it ran: drop the result.
            guard !Task.isCancelled, supervisor.hostId == hostId else { return }
            if let meta {
                onOpenMeta(dir, meta)
            } else if model.opener.unsupported == dir {
                onUnsupported(dir)
            }
        }
    }
}
