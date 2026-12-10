import AVKit
import SwiftUI

/// S13.media (C30 audio/video): played through the media endpoint by `MediaResourceLoader` (pinned client, one token refresh on
/// 404). A format the phone cannot play shows `media_unplayable` with the PC-only button. Video uses the system player; audio gets
/// play/pause, a seek slider and "m:ss / m:ss". Pauses when the app goes to the background; the loader is cancelled on close.
struct MediaPlayerView: View {
    let file: WorkFileDto
    let model: FilesModel

    private enum Phase: Equatable { case preparing, ready, unplayable, failed }

    @State private var phase = Phase.preparing
    @State private var player: AVPlayer?
    @State private var loader: MediaResourceLoader?
    @State private var playing = false
    @State private var buffering = false
    @State private var position: Double = 0
    @State private var duration: Double = 0
    @State private var seeking = false
    @Environment(\.scenePhase) private var scenePhase

    private var isVideo: Bool { file.kind == "video" }

    var body: some View {
        Group {
            switch phase {
            case .preparing:
                ProgressView().accessibilityLabel(L("common_loading"))
            case .unplayable:
                FileInfoCard(file: file, title: L("media_unplayable"))
            case .failed:
                FileInfoCard(file: file, title: L("media_error"))
            case .ready:
                if let player {
                    if isVideo { VideoPlayer(player: player) } else { audioControls(player) }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .region("S13.media")
        .task(id: file.relativePath + "|" + (file.etag ?? "")) { await prepare() }
        .onChange(of: scenePhase) { _, p in if p == .background { player?.pause() } }
        .onDisappear { stop() }
    }

    private func audioControls(_ player: AVPlayer) -> some View {
        VStack(spacing: 16) {
            Image(systemName: "waveform").font(.system(size: 48)).foregroundStyle(DysonTheme.accent).accessibilityHidden(true)
            Text(verbatim: file.fileName.isBlank ? FilesModel.leaf(file.relativePath) : file.fileName).font(.headline)
            Slider(
                value: Binding(get: { position }, set: { position = $0 }),
                in: 0...max(duration, 0.1),
                onEditingChanged: { editing in
                    seeking = editing
                    if !editing { player.seek(to: CMTime(seconds: position, preferredTimescale: 600)) }
                }
            )
            .disabled(duration <= 0)
            .accessibilityLabel(L("media_seek"))
            .accessibilityValue(Self.clock(position) + " / " + Self.clock(duration))
            .accessibilityIdentifier("S13.media.seek")
            HStack {
                Text(verbatim: Self.clock(position) + " / " + Self.clock(duration))
                    .font(.footnote.monospacedDigit())
                    .foregroundStyle(.secondary)
                    .accessibilityHidden(true)
                Spacer()
                if buffering {
                    ProgressView().accessibilityLabel(L("media_buffering"))
                }
            }
            Button {
                if playing { player.pause(); return }
                // At the end AVPlayer.play() does nothing: start over.
                if duration > 0, player.currentTime().seconds >= duration - 0.25 { player.seek(to: .zero) }
                player.play()
            } label: {
                Image(systemName: playing ? "pause.circle.fill" : "play.circle.fill")
                    .font(.system(size: 56))
                    .frame(minWidth: 64, minHeight: 64)
            }
            .accessibilityLabel(playing ? L("media_pause") : L("media_play"))
            .accessibilityIdentifier("S13.media.play")
        }
        .padding(24)
    }

    /// Builds the loader and player, checks the format, then polls status and time until the view goes away.
    private func prepare() async {
        stop()
        phase = .preparing
        guard MediaSupport.verdict(file) != .unplayable else { phase = .unplayable; return }
        guard let token = file.mediaToken else { phase = .failed; return }
        let path = file.relativePath
        let l = MediaResourceLoader(
            client: { [weak model] in model?.mediaClient() },
            token: token,
            contentType: file.contentType,
            refreshToken: { [weak model] in await model?.refreshToken(path)?.mediaToken }
        )
        loader = l
        let asset = l.makeAsset()
        guard await MediaSupport.isPlayable(asset), !Task.isCancelled else {
            if !Task.isCancelled { phase = .unplayable }
            return
        }
        // Playback category: plays with the ring/silent switch on (the default SoloAmbient would mute it).
        try? AVAudioSession.sharedInstance().setCategory(.playback, mode: .moviePlayback)
        try? AVAudioSession.sharedInstance().setActive(true)
        let item = AVPlayerItem(asset: asset)
        let p = AVPlayer(playerItem: item)
        player = p
        phase = .ready
        // ponytail: 0.25 s polling instead of KVO and a periodic time observer; fine for one on-screen player.
        while !Task.isCancelled {
            if item.status == .failed { phase = .unplayable; p.pause(); return }
            playing = p.timeControlStatus == .playing
            buffering = p.timeControlStatus == .waitingToPlayAtSpecifiedRate
            let d = item.duration.seconds
            if d.isFinite { duration = d }
            if !seeking { position = max(0, p.currentTime().seconds.isFinite ? p.currentTime().seconds : 0) }
            try? await Task.sleep(for: .milliseconds(250))
        }
    }

    private func stop() {
        if player != nil { try? AVAudioSession.sharedInstance().setActive(false, options: .notifyOthersOnDeactivation) }
        player?.pause()
        loader?.cancel()
        player = nil
        loader = nil
    }

    /// "m:ss" (minutes not capped).
    nonisolated static func clock(_ s: Double) -> String {
        let t = s.isFinite ? max(0, Int(s)) : 0
        return String(format: "%d:%02d", t / 60, t % 60)
    }
}
