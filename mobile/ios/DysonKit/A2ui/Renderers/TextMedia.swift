import SwiftUI

// Text-group views that stand in for media: Tooltip, VideoEmbed, ImageGrid, ImageGallery. Nothing here builds a url or a path:
// ImageGallery loads work-dir images only through `ctx.loadImage` with the server's `@media` token, and remote https images only
// through `ChatImageLoader` after the user's consent tap.

/// Long-press shows the tip in a small popover (no hover on a phone); VoiceOver reads it as the hint.
struct A2uiTooltip: View {
    let node: A2uiNode
    @State private var shown = false

    var body: some View {
        let tip = node.string("tip").isEmpty ? node.string("text") : node.string("tip")
        node.render(node.child())
            .contentShape(Rectangle())
            .simultaneousGesture(LongPressGesture(minimumDuration: 0.4).onEnded { _ in if !tip.isEmpty { shown = true } })
            .accessibilityHint(Text(verbatim: tip))
            .popover(isPresented: $shown) {
                Text(verbatim: tip)
                    .font(.callout)
                    .padding(10)
                    .presentationCompactAdaptation(.popover)
                    .accessibilityIdentifier("a2ui:Tooltip.tip")
            }
    }
}

/// VideoEmbed: a link card (title, host, Open). The thumbnail is never loaded; only an http(s) url gets the button.
struct A2uiVideoCard: View {
    let node: A2uiNode

    var body: some View {
        let url = node.string("url").trimmingCharacters(in: .whitespacesAndNewlines)
        let host = A2uiTextMath.host(url)
        let title = [node.string("title"), node.string("caption"), host].first { !$0.isEmpty } ?? ""
        HStack(spacing: 12) {
            Image(systemName: "play.rectangle").font(.title3).foregroundStyle(.secondary).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: title).font(.subheadline.weight(.semibold)).lineLimit(2)
                if !host.isEmpty && host != title { Text(verbatim: host).font(.caption).foregroundStyle(.secondary) }
            }
            Spacer(minLength: 0)
            if A2uiTextMath.isHttpUrl(url) {
                Button(L("a2ui_open")) { node.openFunc("open_url:" + url) }
                    .buttonStyle(.bordered)
                    .accessibilityIdentifier("a2ui:VideoEmbed.open")
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, alignment: .leading)
        .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).stroke(Color.secondary.opacity(0.35)))
    }
}

/// A tile for an image that is not shown: title, the "image not loaded" note, then the caption when it differs.
struct A2uiImagePlaceholder: View {
    let title: String
    let caption: String

    var body: some View {
        VStack(spacing: 2) {
            Image(systemName: "photo").foregroundStyle(.secondary).accessibilityHidden(true)
            if !title.isBlank { Text(verbatim: title).font(.subheadline.weight(.medium)).multilineTextAlignment(.center) }
            Text(L("a2ui_image_not_loaded")).font(.caption2).foregroundStyle(.secondary)
            if !caption.isBlank && caption != title {
                Text(verbatim: caption).font(.caption).foregroundStyle(.secondary).multilineTextAlignment(.center)
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity)
        .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .accessibilityElement(children: .combine)
    }
}

extension A2uiNode {
    /// `images`, else `items`: a literal or bound array, capped.
    func mediaElements(max: Int) -> [JSONValue] {
        for k in ["images", "items"] {
            if let a = props[k]?.array ?? valueOf(props[k])?.array { return Array(a.prefix(max)) }
        }
        return []
    }
}

/// ImageGrid: placeholder tiles in `columns` (1...6, default 3) equal columns.
struct A2uiImageGrid: View {
    let node: A2uiNode

    var body: some View {
        let items = node.mediaElements(max: 50).compactMap(\.object)
        let cols = min(max(node.literalInt("columns") ?? 3, 1), 6)
        let rows = stride(from: 0, to: items.count, by: cols).map { Array(items[$0..<min($0 + cols, items.count)]) }
        VStack(spacing: 8) {
            ForEach(Array(rows.enumerated()), id: \.offset) { _, row in
                HStack(alignment: .top, spacing: 8) {
                    ForEach(0..<cols, id: \.self) { i in
                        if i < row.count {
                            let o = row[i]
                            let title = ["title", "alt", "description", "caption"].map { node.str(o[$0]) }.first { !$0.isBlank } ?? ""
                            A2uiImagePlaceholder(title: title, caption: node.str(o["caption"]))
                        } else {
                            Color.clear.frame(maxWidth: .infinity, maxHeight: 1)
                        }
                    }
                }
            }
        }
        .frame(maxWidth: .infinity)
    }
}

/// ImageGallery: one slide at a time (title band, caption, Previous / "n / N" / Next clamped, swipe). Work-dir paths load through
/// the component-level `@media` map (C37, `ctx.loadImage`; a `@mediaError` entry shows its text); public https urls load only after
/// one "Load N remote images" tap per gallery (consent covers the hosts named on the button; a new remote set asks again). A tap on
/// a loaded picture opens the full-screen viewer on that slide. ponytail: the height is clamped to 120...480 pt instead of 60% of
/// the screen height (no screen size without a GeometryReader around the feed).
struct A2uiImageGallery: View {
    let node: A2uiNode
    @State private var page = 0
    @State private var consentedKey: String?
    @State private var viewer: A2uiViewerStart?

    /// One slide's content (inline and in the viewer): an error text, a placeholder tile, or a picture with its load.
    private func content(_ item: A2uiGalleryItem, consented: Bool) -> A2uiViewerPage.Content {
        if item.raw.isEmpty { return .error(L("a2ui_image_failed")) }
        if item.isUrl {
            guard consented, A2uiMediaMath.isLoadableUrl(item.raw) else { return .note(item.name, A2uiTextMath.host(item.raw)) }
            let raw = item.raw
            return .picture(key: raw, load: { await ChatImageLoader.load(raw, agentUrl: true) })
        }
        if let e = A2uiMediaMath.mediaError(node.props, key: item.raw) { return .error(e) }
        guard let media = A2uiMediaMath.media(node.props, key: item.raw) else { return .note(item.name, "") }
        let ctx = node.ctx, path = item.raw
        return .picture(key: path + "|" + (media.etag ?? ""), load: { await ctx.loadImage(path, media) })
    }

    var body: some View {
        let items = node.mediaElements(max: 50).map(item)
        let title = node.string("title")
        let remote = items.filter { A2uiMediaMath.isLoadableUrl($0.raw) }
        let remoteKey = remote.map(\.raw).joined(separator: "\n")
        let consented = !remote.isEmpty && consentedKey == remoteKey
        if items.isEmpty {
            Text(L("a2ui_no_images")).font(.footnote).foregroundStyle(.secondary)
        } else {
            let index = min(max(page, 0), items.count - 1)
            let cur = items[index]
            let height = CGFloat(min(max(node.number("height") ?? 320, 120), 480))
            VStack(alignment: .leading, spacing: 4) {
                if !title.isBlank { Text(verbatim: title).font(.subheadline.weight(.semibold)) }
                if !remote.isEmpty && !consented {
                    Button(A2uiMediaMath.remoteLabel(count: remote.count, hosts: A2uiMediaMath.remoteHosts(items))) {
                        consentedKey = remoteKey
                    }
                    .buttonStyle(.bordered)
                    .frame(minHeight: 44)
                    .accessibilityIdentifier("a2ui:ImageGallery.loadRemote")
                }
                slide(cur, content(cur, consented: consented)) { viewer = A2uiViewerStart(id: index) }
                    .frame(maxWidth: .infinity)
                    .frame(height: height)
                    .background(Color(uiColor: .secondarySystemFill), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                    .contentShape(Rectangle())
                    .gesture(DragGesture(minimumDistance: 24).onEnded { g in
                        guard abs(g.translation.width) > abs(g.translation.height) else { return }
                        step(g.translation.width < 0 ? 1 : -1, index, items.count)
                    })
                    .accessibilityIdentifier("a2ui:ImageGallery.slide")
                if !cur.caption.isEmpty {
                    Text(verbatim: cur.caption).font(.caption).foregroundStyle(.secondary).accessibilityIdentifier("a2ui:ImageGallery.caption")
                }
                if items.count > 1 { nav(index, items.count) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .fullScreenCover(item: $viewer) { start in
                A2uiImageViewer(
                    pages: items.map { A2uiViewerPage(content: content($0, consented: consented), name: $0.name, title: $0.title, caption: $0.caption) },
                    page: min(max(start.id, 0), items.count - 1)
                ) { last in
                    viewer = nil
                    page = last
                }
            }
        }
    }

    private func item(_ e: JSONValue) -> A2uiGalleryItem {
        if case .string(let s) = e { return A2uiTextMath.galleryItem(string: s, fields: [:]) }
        guard let o = e.object else { return A2uiTextMath.galleryItem(string: "", fields: [:]) }
        var fields: [String: String] = [:]
        for k in ["url", "path", "alt", "caption", "title", "description"] { fields[k] = node.str(o[k]) }
        return A2uiTextMath.galleryItem(string: nil, fields: fields)
    }

    @ViewBuilder private func slide(_ item: A2uiGalleryItem, _ content: A2uiViewerPage.Content, onOpen: @escaping () -> Void) -> some View {
        switch content {
        case .error(let text):
            Text(verbatim: text).font(.footnote).foregroundStyle(.red).multilineTextAlignment(.center).padding(12)
        case .note(let title, let sub):
            A2uiImagePlaceholder(title: title, caption: sub).padding(12).frame(maxHeight: .infinity)
        case .picture(let key, let load):
            A2uiAsyncImage(key: key, load: load) { state in
                switch state {
                case .loading:
                    ProgressView().accessibilityLabel(L("common_loading"))
                case .failed:
                    Text(L("a2ui_image_failed")).font(.footnote).foregroundStyle(.secondary)
                case .done(let img):
                    picture(item, img, onOpen: onOpen)
                }
            }
        }
    }

    private func picture(_ item: A2uiGalleryItem, _ img: UIImage, onOpen: @escaping () -> Void) -> some View {
        Button(action: onOpen) {
            ZStack(alignment: .bottom) {
                Image(uiImage: img).resizable().scaledToFit().frame(maxWidth: .infinity, maxHeight: .infinity)
                if !item.title.isBlank {
                    Text(verbatim: item.title)
                        .font(.subheadline.weight(.medium))
                        .lineLimit(1)
                        .foregroundStyle(.white)
                        .padding(.horizontal, 12)
                        .padding(.vertical, 6)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .background(Color.black.opacity(0.55))
                        .accessibilityIdentifier("a2ui:ImageGallery.band")
                }
            }
            .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
        .buttonStyle(.plain)
        .accessibilityLabel(Text(verbatim: item.name))
        .accessibilityIdentifier("a2ui:ImageGallery.image")
    }

    private func step(_ delta: Int, _ index: Int, _ count: Int) {
        page = A2uiTextMath.galleryStep(index, delta, count: count, wrap: false)
    }

    private func nav(_ index: Int, _ count: Int) -> some View {
        HStack {
            Button { step(-1, index, count) } label: { Image(systemName: "chevron.left") }
                .disabled(index == 0)
                .accessibilityLabel(L("a2ui_previous"))
                .accessibilityIdentifier("a2ui:ImageGallery.prev")
            Spacer()
            Text(verbatim: "\(index + 1) / \(count)").font(.subheadline.monospacedDigit()).accessibilityIdentifier("a2ui:ImageGallery.counter")
            Spacer()
            Button { step(1, index, count) } label: { Image(systemName: "chevron.right") }
                .disabled(index == count - 1)
                .accessibilityLabel(L("a2ui_next"))
                .accessibilityIdentifier("a2ui:ImageGallery.next")
        }
        .buttonStyle(.borderless)
        .padding(.horizontal, 4)
    }
}
