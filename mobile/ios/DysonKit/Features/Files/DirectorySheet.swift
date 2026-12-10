import SwiftUI

/// S13.dir (C31): breadcrumb, a parent row, then the entries in server order (folders first) with size and date. A folder row
/// navigates in place, a file row opens S13 over the sheet. Footer: the PC-only Open in Explorer.
struct DirectorySheet: View {
    let model: FilesModel

    var body: some View {
        NavigationStack {
            VStack(spacing: 0) {
                if let state = model.directory {
                    Breadcrumb(path: state.path) { model.navigate($0) }
                    Divider()
                    content(state)
                } else {
                    Spacer()
                }
                Divider()
                PcOnlyButton(label: L("open_in_explorer"))
                    .accessibilityIdentifier("S13.dir.explorer")
                    .padding(.horizontal, 16)
                    .padding(.vertical, 8)
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .region("S13.dir")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { SheetCloseButton(id: "S13.dir.close") { model.closeDirectory() } }
        }
        .presentationDetents([.large])
        .presentationDragIndicator(.visible)
        // A file row opens the viewer over this sheet (a cover cannot come from the conversation while the sheet is up).
        .fullScreenCover(isPresented: Binding(get: { model.file != nil }, set: { if !$0 { model.closeFile() } })) {
            FileViewer(model: model)
        }
    }

    @ViewBuilder private func content(_ state: DirectoryState) -> some View {
        switch state.listing {
        case .loading:
            ProgressView().accessibilityLabel(L("common_loading")).frame(maxWidth: .infinity, maxHeight: .infinity)
        case .failed(let e):
            InlineErrorRow(message: e.text) { model.retryDirectory() }
                .padding(16)
                .frame(maxHeight: .infinity, alignment: .top)
        case .ready(let l):
            List {
                if let parent = l.parent {
                    row("..", icon: "arrow.turn.left.up", meta: nil, id: "S13.dir.parent") { model.navigate(parent) }
                }
                ForEach(l.entries, id: \.relativePath) { e in
                    row(e.name, icon: e.isDirectory ? "folder" : "doc", meta: Self.meta(e), id: e.isDirectory ? "S13.dir.folder" : "S13.dir.file") {
                        if e.isDirectory { model.navigate(e.relativePath) } else { model.openFile(e.relativePath) }
                    }
                }
                if l.entries.isEmpty {
                    Text(L("dir_empty")).foregroundStyle(.secondary).accessibilityIdentifier("S13.dir.empty")
                }
                if l.truncated {
                    Text(L("dir_truncated")).font(.footnote).foregroundStyle(.secondary).accessibilityIdentifier("S13.dir.truncated")
                }
            }
            .listStyle(.plain)
        }
    }

    private func row(_ name: String, icon: String, meta: String?, id: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 12) {
                Image(systemName: icon).foregroundStyle(DysonTheme.accent).frame(width: 24).accessibilityHidden(true)
                Text(verbatim: name).lineLimit(1).truncationMode(.middle).frame(maxWidth: .infinity, alignment: .leading)
                if let meta { Text(verbatim: meta).font(.caption).foregroundStyle(.secondary) }
            }
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityIdentifier(id)
    }

    /// "2 KB · 2026-12-06" (no size for folders); nil when there is neither.
    static func meta(_ e: WorkDirectoryEntryDto) -> String? {
        let parts = [e.isDirectory ? nil : e.size.map(FilesModel.size), e.modifiedUtc.map { String($0.prefix(10)) }].compactMap { $0 }
        return parts.isEmpty ? nil : parts.joined(separator: " · ")
    }
}

/// "/" (the work root) then one button per segment; each navigates to that folder.
private struct Breadcrumb: View {
    let path: String
    let onNavigate: (String) -> Void

    var body: some View {
        let parts = path.split(separator: "/").map(String.init)
        ScrollView(.horizontal, showsIndicators: false) {
            HStack(spacing: 2) {
                Button { onNavigate("") } label: { Text(verbatim: "/").frame(minWidth: 44, minHeight: 44) }
                ForEach(parts.indices, id: \.self) { i in
                    if i > 0 { Text(verbatim: "/").foregroundStyle(.secondary).accessibilityHidden(true) }
                    Button { onNavigate(parts[0...i].joined(separator: "/")) } label: {
                        Text(verbatim: parts[i]).lineLimit(1).frame(minHeight: 44)
                    }
                }
            }
            .padding(.horizontal, 12)
        }
        .accessibilityIdentifier("S13.dir.crumbs")
    }
}
