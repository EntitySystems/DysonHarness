import SwiftUI

/// S13.scratch (C29): the scratch file's title (`scratch_title` when blank) and its markdown body.
struct ScratchSheet: View {
    let model: FilesModel

    var body: some View {
        let load = model.scratch?.scratch
        let title = load?.value?.title ?? ""
        NavigationStack {
            Group {
                switch load {
                case .ready(let s)?:
                    ScrollView { MarkdownText(text: s.markdown).textSelection(.enabled).padding(16) }
                case .failed(let e)?:
                    InlineErrorRow(message: e.text) { model.retryScratch() }
                        .padding(16)
                        .frame(maxHeight: .infinity, alignment: .top)
                default:
                    ProgressView().accessibilityLabel(L("common_loading"))
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .region("S13.scratch")
            .navigationTitle(title.isBlank ? L("scratch_title") : title)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { SheetCloseButton(id: "S13.scratch.close") { model.closeScratch() } }
        }
        .presentationDetents([.large])
        .presentationDragIndicator(.visible)
    }
}

/// The trailing close button of the S13 sheets.
struct SheetCloseButton: ToolbarContent {
    let id: String
    let action: () -> Void

    var body: some ToolbarContent {
        ToolbarItem(placement: .topBarTrailing) {
            Button(action: action) { Image(systemName: "xmark").frame(minWidth: 44, minHeight: 44) }
                .accessibilityLabel(L("common_close"))
                .accessibilityIdentifier(id)
        }
    }
}
