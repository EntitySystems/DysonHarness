import SwiftUI
import UIKit

// Shared views of the Media / Dyson groups and ImageGallery: outlined card, Open button, initial circle, star row, the async image
// slot and the full-screen zoom viewer. Nothing here builds a URL or a path: loads come in as closures from `A2uiContext` hooks.

extension View {
    /// The bordered card every Media / Dyson component sits in (Android `OutlinedCard`).
    func a2uiOutlined(padding: CGFloat = 12) -> some View {
        self.padding(padding)
            .frame(maxWidth: .infinity, alignment: .leading)
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Color.secondary.opacity(0.35)))
    }
}

/// A bordered Open button for a func key; disabled when the key is empty or `FuncRouter` rejects it. Fires through `openFunc` only.
struct A2uiOpenButton: View {
    let node: A2uiNode
    let fn: String
    var label: String = L("a2ui_open")
    var identifier: String? = nil

    var body: some View {
        let live = A2uiMediaMath.live(fn)
        Button { if let live { node.openFunc(live) } } label: {
            Text(verbatim: label).lineLimit(1).frame(minHeight: 32)
        }
        .buttonStyle(.bordered)
        .disabled(live == nil)
        .accessibilityIdentifier(identifier ?? "a2ui:open")
    }
}

/// First letter of `text` in a tinted circle (Favicon, LinkCard): no remote icon is ever fetched.
struct A2uiInitialCircle: View {
    let text: String?
    var size: CGFloat = 24
    var label: String? = nil

    var body: some View {
        Text(verbatim: A2uiMediaMath.initial(text))
            .font(.system(size: size * 0.5, weight: .semibold))
            .foregroundStyle(DysonTheme.accent)
            .frame(width: size, height: size)
            .background(DysonTheme.accent.opacity(0.18), in: Circle())
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(Text(verbatim: label ?? ""))
            .accessibilityHidden(label == nil)
    }
}

/// Five stars (half steps), read as "Rating 4.5 of 5".
struct A2uiStars: View {
    let stars: Double

    var body: some View {
        HStack(spacing: 1) {
            ForEach(1...5, id: \.self) { i in
                let on = stars >= Double(i) - 0.5
                let half = on && stars < Double(i)
                Image(systemName: half ? "star.leadinghalf.filled" : on ? "star.fill" : "star")
                    .font(.caption)
                    .foregroundStyle(on ? DysonTheme.accent : Color.secondary.opacity(0.5))
            }
        }
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(L("a2ui_rating", A2uiMediaMath.starsText(stars)))
    }
}

/// Runs `load` once per `key` (path + etag: each push carries the same token again and must not re-run the load) and hands the
/// state to `content`. A scrolled-away slot cancels its load and loads again on the next appearance.
struct A2uiAsyncImage<Content: View>: View {
    let key: String
    let load: @MainActor () async -> UIImage?
    @ViewBuilder let content: (ChatImageLoad) -> Content
    @State private var state = ChatImageLoad.loading

    var body: some View {
        content(state).task(id: key) {
            state = .loading
            let img = await load()
            if Task.isCancelled { return }
            state = img.map(ChatImageLoad.done) ?? .failed
        }
    }
}

/// One page of the full-screen viewer.
struct A2uiViewerPage {
    enum Content {
        /// `key` identifies the load (path + etag, or the url).
        case picture(key: String, load: @MainActor () async -> UIImage?)
        /// Nothing to fetch: the placeholder tile (title, sub).
        case note(String, String)
        case error(String)
    }

    let content: Content
    let name: String
    var title: String = ""
    var caption: String = ""
}

/// Full-screen viewer (Image zoom, ImageGallery): pages between the slides (Previous / Next wrap), pinch zooms 1-5x, double-tap
/// toggles 2.5x / 1x, drag pans while zoomed; Close, a tap at 1x or the VoiceOver escape closes it and reports the last page.
/// ponytail: own copy of the `ImageViewer.swift` zoom (that one is private to chat images); no thumbnail strip, no swipe-down.
struct A2uiImageViewer: View {
    let pages: [A2uiViewerPage]
    @State var page: Int
    let onClose: (Int) -> Void
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let close = { onClose(page) }
        ZStack {
            Color.black.ignoresSafeArea()
            TabView(selection: $page) {
                ForEach(pages.indices, id: \.self) { i in
                    pageView(pages[i], close: close).tag(i)
                }
            }
            .tabViewStyle(.page(indexDisplayMode: .never))
            .ignoresSafeArea()
            VStack(spacing: 0) {
                HStack {
                    Spacer()
                    Button(action: close) {
                        Image(systemName: "xmark").font(.title3.weight(.semibold)).foregroundStyle(.white).frame(width: 44, height: 44)
                    }
                    .accessibilityLabel(L("common_close"))
                    .accessibilityIdentifier("a2ui:ImageGallery.close")
                }
                .padding(.horizontal, 8)
                Spacer(minLength: 0)
                bottomBar
            }
        }
        .accessibilityAction(.escape, close)
        .accessibilityIdentifier("a2ui:ImageGallery.viewer")
        .preferredColorScheme(.dark)
    }

    @ViewBuilder private func pageView(_ p: A2uiViewerPage, close: @escaping () -> Void) -> some View {
        switch p.content {
        case .picture(let key, let load):
            A2uiZoomableImage(key: key, load: load, name: p.name, onTap: close)
        case .note(let title, let sub):
            A2uiImagePlaceholder(title: title, caption: sub).padding(24).frame(maxWidth: .infinity, maxHeight: .infinity)
        case .error(let text):
            Text(verbatim: text).foregroundStyle(.white).multilineTextAlignment(.center).padding(24)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
        }
    }

    @ViewBuilder private var bottomBar: some View {
        let cur = pages[min(max(page, 0), max(pages.count - 1, 0))]
        if !cur.title.isBlank || !cur.caption.isBlank || pages.count > 1 {
            VStack(alignment: .leading, spacing: 2) {
                if !cur.title.isBlank {
                    Text(verbatim: cur.title).font(.subheadline.weight(.semibold)).foregroundStyle(.white).lineLimit(1)
                }
                if !cur.caption.isBlank {
                    Text(verbatim: cur.caption).font(.caption).foregroundStyle(.white.opacity(0.85)).lineLimit(3)
                }
                if pages.count > 1 {
                    HStack {
                        Button { step(-1) } label: { Image(systemName: "chevron.left").frame(width: 44, height: 44) }
                            .accessibilityLabel(L("a2ui_previous"))
                        Spacer()
                        Text(verbatim: "\(page + 1) / \(pages.count)").font(.subheadline.monospacedDigit())
                            .accessibilityIdentifier("a2ui:ImageGallery.viewerCounter")
                        Spacer()
                        Button { step(1) } label: { Image(systemName: "chevron.right").frame(width: 44, height: 44) }
                            .accessibilityLabel(L("a2ui_next"))
                    }
                    .foregroundStyle(.white)
                }
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 6)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color.black.opacity(0.6))
        }
    }

    private func step(_ d: Int) {
        let next = A2uiTextMath.galleryStep(page, d, count: pages.count, wrap: true)
        // Adjacent pages animate; the wrap from the last slide to the first snaps.
        withAnimation(reduceMotion || abs(next - page) != 1 ? nil : .easeInOut(duration: 0.25)) { page = next }
    }
}

/// One zoomable picture of the viewer.
struct A2uiZoomableImage: View {
    static let maxScale: CGFloat = 5

    let key: String
    let load: @MainActor () async -> UIImage?
    let name: String
    let onTap: () -> Void
    @State private var scale: CGFloat = 1
    @State private var offset: CGSize = .zero
    @GestureState private var pinch: CGFloat = 1
    @GestureState private var drag: CGSize = .zero
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var shownScale: CGFloat { min(Self.maxScale, max(1, scale * pinch)) }

    var body: some View {
        A2uiAsyncImage(key: key, load: load) { state in
            ZStack {
                switch state {
                case .loading:
                    ProgressView().tint(.white).accessibilityLabel(L("common_loading"))
                case .failed:
                    Text(L("a2ui_image_failed")).foregroundStyle(.white)
                case .done(let img):
                    Image(uiImage: img)
                        .resizable()
                        .scaledToFit()
                        .scaleEffect(shownScale)
                        .offset(x: offset.width + drag.width, y: offset.height + drag.height)
                        .accessibilityLabel(Text(verbatim: name))
                        .accessibilityIdentifier("a2ui:ImageGallery.zoom")
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .contentShape(Rectangle())
        .gesture(MagnifyGesture()
            .updating($pinch) { v, s, _ in s = v.magnification }
            .onEnded { v in
                scale = min(Self.maxScale, max(1, scale * v.magnification))
                if scale <= 1 { offset = .zero }
            })
        // Panning only while zoomed: at 1x the drag belongs to the pager.
        .simultaneousGesture(DragGesture()
            .updating($drag) { v, s, _ in s = v.translation }
            .onEnded { v in
                offset.width += v.translation.width
                offset.height += v.translation.height
            }, including: scale > 1 ? .all : .subviews)
        .onTapGesture(count: 2) {
            withAnimation(reduceMotion ? nil : .easeOut(duration: 0.2)) {
                if scale > 1 { scale = 1; offset = .zero } else { scale = 2.5 }
            }
        }
        .onTapGesture { if scale <= 1 { onTap() } }
    }
}

/// Identifiable start page for `fullScreenCover(item:)`.
struct A2uiViewerStart: Identifiable {
    let id: Int
}
