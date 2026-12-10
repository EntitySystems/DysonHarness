import SwiftUI
import UIKit

/// Chat picture loader (S6.d2b / S6.d2c): https only, plain `URLSession.shared` (the URLs are presigned storage links, not the
/// paired desktop, so not the pinned session), kept decoded in memory.
enum ChatImageLoader {
    private static let cache = NSCache<NSString, UIImage>()

    static func load(_ url: String?) async -> UIImage? {
        guard let url else { return nil }
        if let hit = cache.object(forKey: url as NSString) { return hit }
        guard url.lowercased().hasPrefix("https://"), let u = URL(string: url),
              let r = try? await URLSession.shared.data(from: u),
              (r.1 as? HTTPURLResponse).map({ (200..<300).contains($0.statusCode) }) ?? false,
              let img = UIImage(data: r.0) else { return nil }
        cache.setObject(img, forKey: url as NSString)
        return img
    }
}

enum ChatImageLoad: Equatable {
    case loading, failed
    case done(UIImage)
}

private func chatImageLabel(_ image: TurnImageDto) -> String { image.fileName.isBlank ? L("conv_image_one") : image.fileName }

/// S6.d2b: the attached pictures of a user message as 96 pt tiles, up to three per row; a tap opens the viewer on that picture.
/// A tile without a URL, or whose load failed, shows the "1 image" caption and is not tappable.
struct ChatImageGrid: View {
    let images: [TurnImageDto]

    private struct Start: Identifiable { let id: Int }
    @State private var viewing: Start?

    var body: some View {
        LazyVGrid(columns: Array(repeating: GridItem(.fixed(96), spacing: 4), count: max(1, min(3, images.count))), spacing: 4) {
            ForEach(images.indices, id: \.self) { i in
                ChatImageTile(image: images[i]) { viewing = Start(id: i) }
            }
        }
        .region("S6.d2b")
        .fullScreenCover(item: $viewing) { start in
            ChatImageViewer(images: images, page: start.id) { viewing = nil }
        }
    }
}

private struct ChatImageTile: View {
    let image: TurnImageDto
    let onOpen: () -> Void
    @State private var load = ChatImageLoad.loading

    private var loaded: Bool { if case .done = load { true } else { false } }

    var body: some View {
        Button(action: onOpen) {
            ZStack {
                Color(.tertiarySystemFill)
                switch load {
                case .loading:
                    ProgressView().accessibilityHidden(true)
                case .failed:
                    Text(L("conv_image_one"))
                        .font(.caption.weight(.medium))
                        .foregroundStyle(.secondary)
                        .multilineTextAlignment(.center)
                        .padding(4)
                        .accessibilityIdentifier("S6.d2b.failed")
                case .done(let img):
                    Image(uiImage: img).resizable().scaledToFill()
                }
            }
            .frame(width: 96, height: 96)
            .clipShape(RoundedRectangle(cornerRadius: 12))
        }
        .buttonStyle(.plain)
        .disabled(!loaded)
        .accessibilityLabel(chatImageLabel(image))
        .accessibilityIdentifier("S6.d2b.thumb")
        .task(id: image.url) { load = await ChatImageLoader.load(image.url).map(ChatImageLoad.done) ?? .failed }
    }
}

/// S6.d2c: full-screen viewer. Pages between the pictures; pinch zooms (1-5x), double-tap toggles 2.5x / 1x, drag pans only while
/// zoomed; the close button, a tap at 1x or the VoiceOver escape gesture dismisses. ponytail: no swipe-down dismiss.
struct ChatImageViewer: View {
    let images: [TurnImageDto]
    @State var page: Int
    let onClose: () -> Void

    var body: some View {
        ZStack(alignment: .top) {
            Color.black.ignoresSafeArea()
            TabView(selection: $page) {
                ForEach(images.indices, id: \.self) { i in
                    ZoomableChatImage(image: images[i], onTap: onClose).tag(i)
                }
            }
            .tabViewStyle(.page(indexDisplayMode: .never))
            .ignoresSafeArea()
            HStack {
                if images.count > 1 {
                    Text("\(page + 1) / \(images.count)")
                        .font(.headline)
                        .foregroundStyle(.white)
                        .accessibilityIdentifier("S6.d2c.page")
                }
                Spacer()
                Button(action: onClose) {
                    Image(systemName: "xmark")
                        .font(.title3.weight(.semibold))
                        .foregroundStyle(.white)
                        .frame(width: 44, height: 44)
                }
                .accessibilityLabel(L("common_close"))
                .accessibilityIdentifier("S6.d2c.close")
            }
            .padding(.horizontal, 12)
        }
        .accessibilityAction(.escape, onClose)
        .region("S6.d2c")
        .preferredColorScheme(.dark)
    }
}

private struct ZoomableChatImage: View {
    static let maxScale: CGFloat = 5

    let image: TurnImageDto
    let onTap: () -> Void
    @State private var load = ChatImageLoad.loading
    @State private var scale: CGFloat = 1
    @State private var offset: CGSize = .zero
    @GestureState private var pinch: CGFloat = 1
    @GestureState private var drag: CGSize = .zero
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var shownScale: CGFloat { min(Self.maxScale, max(1, scale * pinch)) }

    var body: some View {
        ZStack {
            switch load {
            case .loading:
                ProgressView().tint(.white)
            case .failed:
                Text(L("conv_image_one")).foregroundStyle(.white)
            case .done(let img):
                Image(uiImage: img)
                    .resizable()
                    .scaledToFit()
                    .scaleEffect(shownScale)
                    .offset(x: offset.width + drag.width, y: offset.height + drag.height)
                    .accessibilityLabel(chatImageLabel(image))
                    .accessibilityIdentifier("S6.d2c.image")
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .contentShape(Rectangle())
        .gesture(zoom)
        // Panning only while zoomed: at 1x the drag belongs to the pager.
        .simultaneousGesture(pan, including: scale > 1 ? .all : .subviews)
        .onTapGesture(count: 2) {
            withAnimation(reduceMotion ? nil : .easeOut(duration: 0.2)) {
                if scale > 1 { scale = 1; offset = .zero } else { scale = 2.5 }
            }
        }
        .onTapGesture { if scale <= 1 { onTap() } }
        .task(id: image.url) { load = await ChatImageLoader.load(image.url).map(ChatImageLoad.done) ?? .failed }
    }

    private var zoom: some Gesture {
        MagnifyGesture()
            .updating($pinch) { v, s, _ in s = v.magnification }
            .onEnded { v in
                scale = min(Self.maxScale, max(1, scale * v.magnification))
                if scale <= 1 { offset = .zero }
            }
    }

    private var pan: some Gesture {
        DragGesture()
            .updating($drag) { v, s, _ in s = v.translation }
            .onEnded { v in
                offset.width += v.translation.width
                offset.height += v.translation.height
            }
    }
}
