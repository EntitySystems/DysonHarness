import SwiftUI
import UIKit

/// S13 (C30): full-screen file viewer. Header S13.a (name, path, size, copy, markdown toggle, PC-only Open on PC, close), body
/// S13.b by `kind`: text and markdown inline (`file_truncated` banner past 256 KB), images zoomable, audio and video played
/// through the media endpoint, anything else an info card.
struct FileViewer: View {
    let model: FilesModel
    @State private var source = false
    @State private var copied = false

    var body: some View {
        let state = model.file
        let path = state?.path ?? ""
        let f = state?.file.value
        VStack(spacing: 0) {
            header(path: path, file: f)
            Divider()
            Group {
                switch state?.file {
                case .ready(let file)?: content(file)
                case .failed(let e)?:
                    InlineErrorRow(message: e.text) { model.retryFile() }
                        .padding(16)
                        .frame(maxHeight: .infinity, alignment: .top)
                default:
                    ProgressView().accessibilityLabel(L("common_loading"))
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .region("S13.b")
        }
        .background(Color(.systemBackground))
        .accessibilityAction(.escape) { model.closeFile() }
        .region("S13")
        .preferredColorScheme(.dark)
        .onChange(of: path) { source = false; copied = false }
    }

    private func header(path: String, file: WorkFileDto?) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(alignment: .top, spacing: 8) {
                VStack(alignment: .leading, spacing: 2) {
                    Text(verbatim: file.map { $0.fileName.isBlank ? FilesModel.leaf(path) : $0.fileName } ?? FilesModel.leaf(path))
                        .font(.headline)
                        .lineLimit(2)
                        .accessibilityAddTraits(.isHeader)
                    Text(verbatim: path).font(.caption).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                    if let file { Text(verbatim: FilesModel.size(file.size)).font(.caption).foregroundStyle(.secondary) }
                }
                Spacer(minLength: 0)
                Button { model.closeFile() } label: {
                    Image(systemName: "xmark").font(.title3.weight(.semibold)).frame(width: 44, height: 44)
                }
                .accessibilityLabel(L("common_close"))
                .accessibilityIdentifier("S13.close")
            }
            // One line of pills: spread out when they fit, else a sideways scroll (no wrapped labels).
            ViewThatFits(in: .horizontal) {
                HStack(spacing: 8) { actions(file); Spacer(minLength: 0); pc }
                ScrollView(.horizontal, showsIndicators: false) { HStack(spacing: 8) { actions(file); pc } }
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 8)
        .region("S13.a")
    }

    private var pc: some View { PcOnlyButton(label: L("open_on_pc")).accessibilityIdentifier("S13.pc") }

    @ViewBuilder private func actions(_ file: WorkFileDto?) -> some View {
                if let file, file.isTextKind, let text = file.text {
                    Button {
                        UIPasteboard.general.string = text
                        copied = true
                    } label: {
                        Label(copied ? L("file_copied") : L("file_copy"), systemImage: copied ? "checkmark" : "doc.on.doc")
                    }
                    .buttonStyle(.bordered)
                    .fixedSize()
                    .accessibilityIdentifier("S13.copy")
                    .task(id: copied) {
                        guard copied else { return }
                        try? await Task.sleep(for: .seconds(2))
                        if !Task.isCancelled { copied = false }
                    }
                }
                if let file, file.kind == "markdown", file.text != nil {
                    Button(source ? L("file_show_rendered") : L("file_show_source")) { source.toggle() }
                        .buttonStyle(.bordered)
                        .fixedSize()
                        .accessibilityIdentifier("S13.toggle")
                }
    }

    @ViewBuilder private func content(_ f: WorkFileDto) -> some View {
        switch f.kind {
        case "text" where f.text != nil:
            TextFileBody(text: f.text ?? "", lineCount: f.lineCount, truncated: f.textTruncated)
        case "markdown" where f.text != nil:
            if source {
                TextFileBody(text: f.text ?? "", lineCount: f.lineCount, truncated: f.textTruncated)
            } else {
                VStack(spacing: 0) {
                    if f.textTruncated { TruncatedBanner() }
                    ScrollView {
                        MarkdownText(text: f.text ?? "")
                            .textSelection(.enabled)
                            .frame(maxWidth: .infinity, alignment: .leading)
                            .padding(16)
                    }
                }
            }
        case "image" where f.mediaToken != nil && f.etag != nil:
            ZoomableWorkImage(file: f, model: model)
        case "audio", "video":
            MediaPlayerView(file: f, model: model)
        case "tooLarge":
            FileInfoCard(file: f, title: L("file_too_large"))
        default:
            FileInfoCard(file: f, title: nil)
        }
    }
}

/// S13.info: what the phone cannot show; name, size and type, and the PC-only Open on PC.
struct FileInfoCard: View {
    let file: WorkFileDto
    let title: String?

    var body: some View {
        VStack(spacing: 12) {
            Image(systemName: "desktopcomputer").font(.largeTitle).foregroundStyle(.secondary).accessibilityHidden(true)
            if let title { Text(title).font(.headline).multilineTextAlignment(.center) }
            Text(verbatim: file.fileName.isBlank ? FilesModel.leaf(file.relativePath) : file.fileName)
                .font(.body.weight(.medium))
                .multilineTextAlignment(.center)
            Text(L("file_info_size_type", FilesModel.size(file.size), file.contentType ?? file.kind))
                .font(.footnote)
                .foregroundStyle(.secondary)
            PcOnlyButton(label: L("open_on_pc"))
        }
        .padding(24)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .region("S13.info")
    }
}

/// S13.b image: loaded through `FilesModel.loadImage` (phone cache, then the PC; one token refresh). Pinch zooms 1-5x,
/// double-tap toggles 2.5x / 1x, drag pans while zoomed.
private struct ZoomableWorkImage: View {
    static let maxScale: CGFloat = 5

    let file: WorkFileDto
    let model: FilesModel
    @State private var load = ChatImageLoad.loading
    @State private var scale: CGFloat = 1
    @State private var offset: CGSize = .zero
    @State private var size: CGSize = .zero
    @GestureState private var pinch: CGFloat = 1
    @GestureState private var drag: CGSize = .zero
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var shownScale: CGFloat { min(Self.maxScale, max(1, scale * pinch)) }

    var body: some View {
        ZStack {
            switch load {
            case .loading:
                ProgressView().accessibilityLabel(L("common_loading"))
            case .failed:
                Text(L("media_error")).foregroundStyle(.secondary).accessibilityIdentifier("S13.image.failed")
            case .done(let img):
                Image(uiImage: img)
                    .resizable()
                    .scaledToFit()
                    .scaleEffect(shownScale)
                    .offset(x: offset.width + drag.width, y: offset.height + drag.height)
                    .accessibilityLabel(file.fileName.isBlank ? FilesModel.leaf(file.relativePath) : file.fileName)
                    .accessibilityIdentifier("S13.image")
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .onGeometryChange(for: CGSize.self) { $0.size } action: { size = $0 }
        .clipped()
        .contentShape(Rectangle())
        .gesture(zoom)
        .simultaneousGesture(pan, including: scale > 1 ? .all : .subviews)
        .onTapGesture(count: 2) {
            withAnimation(reduceMotion ? nil : .easeOut(duration: 0.2)) {
                if scale > 1 { scale = 1; offset = .zero } else { scale = 2.5 }
            }
        }
        .task(id: file.relativePath + "|" + (file.etag ?? "")) {
            load = .loading
            let img = await model.loadImage(file)
            if Task.isCancelled { return }
            load = img.map(ChatImageLoad.done) ?? .failed
        }
    }

    private var zoom: some Gesture {
        MagnifyGesture()
            .updating($pinch) { v, s, _ in s = v.magnification }
            .onEnded { v in
                scale = min(Self.maxScale, max(1, scale * v.magnification))
                offset = clamped(offset)
            }
    }

    private var pan: some Gesture {
        DragGesture()
            .updating($drag) { v, s, _ in s = v.translation }
            .onEnded { v in
                offset = clamped(CGSize(width: offset.width + v.translation.width, height: offset.height + v.translation.height))
            }
    }

    /// Keeps the zoomed picture over the screen: at most half the extra size each way (zero at 1x).
    private func clamped(_ o: CGSize) -> CGSize {
        let mx = size.width * (scale - 1) / 2, my = size.height * (scale - 1) / 2
        return CGSize(width: min(mx, max(-mx, o.width)), height: min(my, max(-my, o.height)))
    }
}
