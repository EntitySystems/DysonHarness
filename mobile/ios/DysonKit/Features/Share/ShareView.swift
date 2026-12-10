import SwiftUI

/// S14 Share to Dyson, hosted by the share extension's `UIHostingController`. `open` hands a `dysonremote://` URL to the
/// extension (it opens the app when the system allows it, then closes); `close` ends the extension request.
public struct ShareView: View {
    @State private var model: ShareModel
    private let open: (URL) -> Void
    private let close: () -> Void

    /// The extension entry point: reads `extensionItems` into `workDir` (a fresh temp folder).
    public init(extensionItems: [NSExtensionItem], workDir: URL, open: @escaping (URL) -> Void, close: @escaping () -> Void) {
        self.init(model: .live(extensionItems: extensionItems, workDir: workDir), open: open, close: close)
    }

    init(model: ShareModel, open: @escaping (URL) -> Void, close: @escaping () -> Void) {
        _model = State(initialValue: model)
        self.open = open
        self.close = close
    }

    public var body: some View {
        NavigationStack {
            content
                .navigationTitle(L("share_to_dyson"))
                .navigationBarTitleDisplayMode(.inline)
                .toolbar {
                    ToolbarItem(placement: .topBarLeading) {
                        Button(L("common_close")) { model.cancel(); close() }
                            .accessibilityIdentifier("S14.a")
                    }
                }
        }
        .tint(DysonTheme.accent)
        .preferredColorScheme(.dark)
        .region("S14")
        .task { await model.readInput() }
        .task(id: model.reloadKey) { await model.loadDirs() }
    }

    @ViewBuilder private var content: some View {
        switch model.phase {
        case .loading:
            ProgressView(L("common_loading"))
        case .notPaired:
            ContentUnavailableView {
                Label(L("share_not_paired_title"), systemImage: "desktopcomputer")
            } actions: {
                Button(L("share_not_paired_open")) { open(DeepLink.appURL) }
                    .buttonStyle(.borderedProminent)
                    .controlSize(.large)
                    .accessibilityIdentifier("S14.b.open")
            }
            .region("S14.b")
        case .sent(let hostId, let workDirId, let sessionId):
            ContentUnavailableView {
                Label(L("share_sent"), systemImage: "checkmark.circle")
            } actions: {
                Button(L("share_not_paired_open")) {
                    open(DeepLink.url(hostId: hostId, workDirId: workDirId, sessionId: sessionId) ?? DeepLink.appURL)
                }
                .buttonStyle(.borderedProminent)
                .controlSize(.large)
                .accessibilityIdentifier("S14.sent.open")
            }
            .region("S14.sent")
        case .picking, .uploading, .error:
            form
        }
    }

    private var form: some View {
        Form {
            if let message = model.errorMessage {
                Section {
                    InlineErrorRow(message: message) { model.retry() }.region("S14.h")
                }
            }
            Section {
                if model.showHostPicker {
                    Picker(L("share_desktop"), selection: Binding(get: { model.hostId ?? "" }, set: { model.selectHost($0) })) {
                        ForEach(model.hosts) { Text($0.name).tag($0.id) }
                    }
                    .accessibilityIdentifier("S14.c")
                }
                if model.dirsFailed {
                    InlineErrorRow(message: L("common_server_error")) { Task { await model.loadDirs() } }
                } else if model.dirsLoading {
                    LabeledContent(L("share_work_dir")) { ProgressView() }
                } else {
                    Picker(L("share_work_dir"), selection: Binding(get: { model.dirId ?? "" }, set: { model.selectDir($0) })) {
                        ForEach(model.dirs) { Text($0.name).tag($0.id) }
                    }
                    .accessibilityIdentifier("S14.d")
                }
            }
            Section {
                TextField(L("share_message"), text: Binding(get: { model.text }, set: { model.setText($0) }), axis: .vertical)
                    .lineLimit(3...10)
                    .accessibilityIdentifier("S14.e")
            } header: {
                Text(L("share_message"))
            } footer: {
                Text(model.charCountText).monospacedDigit().frame(maxWidth: .infinity, alignment: .trailing)
            }
            .disabled(model.isUploading)
            if !model.items.isEmpty {
                Section(L("share_attachments")) {
                    ForEach(model.items) { attachmentRow($0).region("S14.f") }
                }
            }
            Section { sendRow }
        }
        .safeAreaInset(edge: .top, spacing: 0) {
            ConnectionBanner(state: model.supervisor.state, hostName: model.host?.name ?? "", onRetry: model.retryConnection)
        }
    }

    private func attachmentRow(_ item: ShareItem) -> some View {
        let size = ByteCountFormatter.string(fromByteCount: Int64(item.size), countStyle: .file)
        return HStack(spacing: 12) {
            Image(systemName: "doc").foregroundStyle(.secondary).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(item.name).lineLimit(1).truncationMode(.middle)
                Text(item.issue.map { "\(size) · \($0.label)" } ?? size)
                    .font(.footnote)
                    .foregroundStyle(item.issue == nil ? Color.secondary : Color.red)
            }
            .accessibilityElement(children: .combine)
            Spacer(minLength: 0)
            Button { model.remove(item.id) } label: {
                Image(systemName: "xmark.circle.fill").font(.title3).foregroundStyle(.secondary).frame(width: 44, height: 44)
            }
            .buttonStyle(.plain)
            .disabled(model.isUploading)
            .accessibilityLabel(L("share_attachment_remove", item.name, size))
            .accessibilityIdentifier("S14.f.remove")
        }
    }

    @ViewBuilder private var sendRow: some View {
        if case .uploading(let index, let count) = model.phase {
            let label = count == 0 ? L("share_sending") : L("share_uploading", String(min(index + 1, count)), String(count))
            VStack(alignment: .leading, spacing: 8) {
                Text(label)
                ProgressView(value: count == 0 ? 0 : Double(index) / Double(count))
            }
            .accessibilityElement(children: .combine)
            .accessibilityIdentifier("S14.g.progress")
        }
        Button { model.send() } label: {
            Text(L("conv_send")).frame(maxWidth: .infinity)
        }
        .buttonStyle(.borderedProminent)
        .controlSize(.large)
        .disabled(!model.canSend)
        .accessibilityIdentifier("S14.g")
    }
}
