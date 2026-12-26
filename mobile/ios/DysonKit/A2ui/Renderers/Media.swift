import AVFoundation
import SwiftUI

/// Media group (8): Image, Icon, Favicon, Video, AudioPlayer, LinkCard, Citation, EntityCard (port of Android `A2uiMedia.kt`).
/// Remote http(s) images are never loaded; only `@media`-decorated work-dir paths through `ctx.loadImage` / `ctx.mediaPlayer` (C37).
/// Every link goes out through `A2uiNode.openFunc` and renders disabled when `FuncRouter` rejects it. The one remote load is an
/// AudioPlayer public url, after an explicit Play tap.
let mediaRenderers: [String: A2uiRenderer] = [
    "Image": { AnyView(A2uiImageView(node: $0)) },
    "Icon": { n in
        let name = n.string("name"), label = n.string("label")
        if A2uiIcons.has(name) {
            let img = Image(systemName: A2uiIcons.symbol(name)).font(.title3).frame(minWidth: 24, minHeight: 24)
            return label.isBlank ? AnyView(img.accessibilityHidden(true)) : AnyView(img.accessibilityLabel(Text(verbatim: label)))
        }
        return label.isBlank ? AnyView(EmptyView()) : AnyView(Text(verbatim: label))
    },
    "Favicon": { n in
        let host = A2uiMediaMath.host(n.string("url"), domain: n.string("domain"))
        return AnyView(A2uiInitialCircle(text: host, label: host))
    },
    "Video": { AnyView(A2uiLinkMediaCard(node: $0, video: true)) },
    "AudioPlayer": { AnyView(A2uiAudioView(node: $0)) },
    "LinkCard": { AnyView(A2uiLinkCard(node: $0)) },
    "Citation": { AnyView(A2uiCitation(node: $0)) },
    "EntityCard": { AnyView(A2uiEntityCard(node: $0)) },
]

// MARK: Image

struct A2uiImageView: View {
    let node: A2uiNode
    @State private var zoom: A2uiViewerStart?

    var body: some View {
        let path = node.string("path")
        let alt = A2uiMediaMath.firstNotBlank(
            node.string("alt"), node.string("description"), node.string("fallback"), node.string("title"),
            A2uiMediaMath.fileName(path), L("a2ui_image"))
        let h = A2uiMediaMath.imageHeight(node.number("height"), variant: node.string("variant"))
        if node.has("path"), let media = A2uiMediaMath.media(node.props) {
            mediaImage(path, media, alt, h)
        } else {
            placeholder(h)
        }
    }

    /// A url image is never fetched: the text the model gave (desktop `Placeholder`), or the `@mediaError` card text.
    private func placeholder(_ h: CGFloat) -> some View {
        let caption = node.string("caption")
        let text = A2uiMediaMath.mediaError(node.props) ?? A2uiMediaMath.firstNotBlank(
            node.string("description"), node.string("fallback"), node.string("alt"), caption, L("a2ui_image_not_loaded"))
        return VStack(spacing: 4) {
            Image(systemName: "photo").foregroundStyle(.secondary).accessibilityHidden(true)
            Text(verbatim: text).font(.callout).foregroundStyle(.secondary).multilineTextAlignment(.center).lineLimit(4)
            if !caption.isBlank && caption != text {
                Text(verbatim: caption).font(.caption2).foregroundStyle(.secondary)
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity)
        .frame(height: h)
        .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
        .accessibilityElement(children: .combine)
    }

    private func mediaImage(_ path: String, _ media: A2uiMediaDto, _ alt: String, _ h: CGFloat) -> some View {
        let ctx = node.ctx
        let key = path + "|" + (media.etag ?? "") // no etag: the path alone (a fresh token is not a new image; Android keys on etag)
        let load: @MainActor () async -> UIImage? = { await ctx.loadImage(path, media) }
        return A2uiAsyncImage(key: key, load: load) { state in
            ZStack {
                Color(uiColor: .tertiarySystemFill)
                switch state {
                case .loading:
                    ProgressView().accessibilityLabel(L("common_loading"))
                case .failed:
                    Text(L("a2ui_image_failed")).font(.footnote).foregroundStyle(.secondary)
                case .done(let img):
                    Button { zoom = A2uiViewerStart(id: 0) } label: {
                        Image(uiImage: img).resizable().scaledToFit().frame(maxWidth: .infinity, maxHeight: .infinity)
                    }
                    .buttonStyle(.plain)
                    .accessibilityLabel(Text(verbatim: alt))
                    .accessibilityIdentifier("a2ui:Image.bitmap")
                }
            }
        }
        .frame(maxWidth: .infinity)
        .frame(height: h)
        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        .fullScreenCover(item: $zoom) { _ in
            A2uiImageViewer(pages: [A2uiViewerPage(content: .picture(key: key, load: load), name: alt)], page: 0) { _ in zoom = nil }
        }
    }
}

// MARK: Video, LinkCard

/// Video, and the AudioPlayer fallback: kind label, title, host, Open. The url itself is never loaded.
struct A2uiLinkMediaCard: View {
    let node: A2uiNode
    let video: Bool

    var body: some View {
        let url = node.string("url")
        let host = A2uiMediaMath.host(url)
        HStack(spacing: 12) {
            Image(systemName: video ? "play.rectangle" : "waveform").font(.title3).foregroundStyle(.secondary).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(L(video ? "a2ui_video" : "a2ui_audio")).font(.caption2.weight(.semibold)).foregroundStyle(DysonTheme.accent)
                Text(verbatim: A2uiMediaMath.firstNotBlank(node.string("title"), node.string("caption"), host))
                    .font(.subheadline.weight(.medium)).lineLimit(2)
                if let host { Text(verbatim: host).font(.caption).foregroundStyle(.secondary) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            A2uiOpenButton(node: node, fn: A2uiMediaMath.linkFunc(url), identifier: video ? "a2ui:Video.open" : "a2ui:AudioPlayer.open")
        }
        .a2uiOutlined()
    }
}

struct A2uiLinkCard: View {
    let node: A2uiNode

    var body: some View {
        let url = node.string("url")
        let host = A2uiMediaMath.host(url)
        let site = node.string("siteName")
        let desc = node.string("description")
        HStack(spacing: 12) {
            A2uiInitialCircle(text: host ?? site, size: 32)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: node.string("title")).font(.subheadline.weight(.medium))
                if !desc.isBlank { Text(verbatim: desc).font(.caption).lineLimit(3) }
                let by = A2uiMediaMath.firstNotBlank(site, host)
                if !by.isEmpty { Text(verbatim: by).font(.caption2).foregroundStyle(.secondary) }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            A2uiOpenButton(node: node, fn: A2uiMediaMath.linkFunc(url), identifier: "a2ui:LinkCard.open")
        }
        .a2uiOutlined()
    }
}

// MARK: Citation

struct A2uiCitation: View {
    let node: A2uiNode
    @State private var open = false

    var body: some View {
        let index = node.number("index").flatMap { abs($0) < 1e15 ? "[\(Int64($0))]" : nil }
        let label = A2uiMediaMath.firstNotBlank(node.string("label"), index, "[•]")
        let title = node.string("title"), snippet = node.string("snippet"), source = node.string("source")
        let fn = A2uiMediaMath.linkFunc(node.string("url"))
        VStack(alignment: .leading, spacing: 4) {
            Button { open.toggle() } label: {
                Text(verbatim: label).font(.subheadline.weight(.medium)).frame(minWidth: 44, minHeight: 44)
            }
            .buttonStyle(.borderless)
            .accessibilityValue(Text(open ? "expanded" : "collapsed"))
            .accessibilityIdentifier("a2ui:Citation.marker")
            if open {
                VStack(alignment: .leading, spacing: 4) {
                    if !title.isBlank { Text(verbatim: title).font(.subheadline.weight(.medium)) }
                    if !snippet.isBlank { Text(verbatim: snippet).font(.caption) }
                    if !source.isBlank { Text(verbatim: source).font(.caption2).foregroundStyle(.secondary) }
                    if !fn.isEmpty { A2uiOpenButton(node: node, fn: fn, identifier: "a2ui:Citation.open") }
                }
                .padding(12)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .accessibilityIdentifier("a2ui:Citation.panel")
            }
        }
    }
}

// MARK: EntityCard

struct A2uiEntityCard: View {
    let node: A2uiNode

    var body: some View {
        let title = node.string("title")
        let stars = A2uiMediaMath.stars(node.number("rating"))
        let actions = A2uiMediaMath.entityActions(node.props["actions"])
        let href = A2uiMediaMath.linkFunc(node.string("href"))
        HStack(alignment: .top, spacing: 12) {
            Text(verbatim: A2uiMediaMath.initial(title))
                .font(.title3.weight(.semibold))
                .frame(width: 56, height: 56)
                .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 10, style: .continuous))
                .accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: title).font(.headline)
                line("subtitle", .caption, .secondary)
                line("badge", .caption2.weight(.semibold), DysonTheme.accent)
                if let stars { A2uiStars(stars: stars) }
                line("description", .caption, .primary)
                line("meta", .caption2, .secondary)
                if !href.isEmpty || !actions.isEmpty {
                    A2uiWrapLayout(gap: 8) {
                        if !href.isEmpty { A2uiOpenButton(node: node, fn: href, identifier: "a2ui:EntityCard.open") }
                        ForEach(Array(actions.enumerated()), id: \.offset) { _, a in
                            A2uiOpenButton(node: node, fn: A2uiMediaMath.linkFunc(node.str(a["href"])), label: node.str(a["label"]),
                                           identifier: "a2ui:EntityCard.action")
                        }
                    }
                    .padding(.top, 4)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .a2uiOutlined()
    }

    @ViewBuilder private func line(_ prop: String, _ font: Font, _ color: Color) -> some View {
        let s = node.string(prop)
        if !s.isBlank { Text(verbatim: s).font(font).foregroundStyle(color) }
    }
}

// MARK: AudioPlayer

struct A2uiAudioView: View {
    let node: A2uiNode

    var body: some View {
        if node.has("path") {
            pathAudio
        } else if A2uiMediaMath.isLoadableUrl(node.string("url")), let url = A2uiMediaMath.playableUrl(node.string("url")) {
            // https only: ATS refuses cleartext to public hosts, so an http url gets the link card instead of a failing Play.
            A2uiUrlAudio(node: node, url: url)
        } else {
            A2uiLinkMediaCard(node: node, video: false)
        }
    }

    private var pathAudio: some View {
        let path = node.string("path")
        let media = A2uiMediaMath.media(node.props)
        let caption = node.string("caption")
        return VStack(alignment: .leading, spacing: 8) {
            Text(verbatim: A2uiMediaMath.firstNotBlank(node.string("title"), A2uiMediaMath.fileName(path), L("a2ui_audio")))
                .font(.subheadline.weight(.medium))
            if let media, let player = node.ctx.mediaPlayer {
                // The S13 player fills its frame (unplayable formats show "Can't play on phone" inside it).
                player(path, media).frame(maxWidth: .infinity).frame(height: 260).clipShape(RoundedRectangle(cornerRadius: 8))
            } else {
                Text(verbatim: A2uiMediaMath.mediaError(node.props) ?? L("media_error")).font(.caption).foregroundStyle(.secondary)
            }
            if !caption.isBlank { Text(verbatim: caption).font(.caption).foregroundStyle(.secondary) }
        }
        .a2uiOutlined()
    }
}

/// A public audio url: nothing loads until the user taps Play (the one remote load; a plain AVPlayer, no web view). The URL is the
/// one `FuncRouter` parsed, never built here.
/// ponytail: AVPlayer follows redirects without a hook, so a public url that redirects to a LAN host is still fetched (a blind
/// GET decoded as audio, nothing returned to the agent); upgrade path: AVURLAsset with a resource loader that re-checks the host.
struct A2uiUrlAudio: View {
    let node: A2uiNode
    let url: String
    @State private var player: AVPlayer?
    @State private var failed = false
    @State private var playing = false

    var body: some View {
        let host = A2uiMediaMath.host(url) ?? ""
        VStack(alignment: .leading, spacing: 8) {
            Text(verbatim: A2uiMediaMath.firstNotBlank(node.string("title"), host, L("a2ui_audio")) + " · " + host)
                .font(.subheadline.weight(.medium))
            HStack(spacing: 8) {
                Button { toggle() } label: {
                    Label(playing ? L("media_pause") : L("a2ui_play_from_host", host), systemImage: playing ? "pause.fill" : "play.fill")
                        .lineLimit(2)
                        .frame(minHeight: 32)
                }
                .buttonStyle(.borderedProminent)
                .accessibilityIdentifier("a2ui:AudioPlayer.play")
                A2uiOpenButton(node: node, fn: "open_url:" + url, identifier: "a2ui:AudioPlayer.open")
            }
            if failed { Text(L("media_error")).font(.caption).foregroundStyle(.red) }
        }
        .a2uiOutlined()
        .task(id: playing) {
            // ponytail: 0.5 s status polling instead of KVO; fine for one on-screen player.
            while playing, let p = player, !Task.isCancelled {
                if p.currentItem?.status == .failed { stop(); failed = true; return }
                if let item = p.currentItem, item.duration.isNumeric, p.currentTime() >= item.duration { stop(); return }
                try? await Task.sleep(for: .milliseconds(500))
            }
        }
        .onDisappear { stop() }
    }

    private func toggle() {
        if playing { stop(); return }
        failed = false
        guard case .openUrl(let u)? = FuncRouter.route("open_url:" + url) else { failed = true; return }
        try? AVAudioSession.sharedInstance().setCategory(.playback)
        try? AVAudioSession.sharedInstance().setActive(true)
        let p = AVPlayer(url: u)
        player = p
        p.play()
        playing = true
    }

    private func stop() {
        player?.pause()
        if player != nil { try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation) }
        player = nil
        playing = false
    }
}
