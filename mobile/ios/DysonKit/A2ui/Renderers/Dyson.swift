import SwiftUI

/// Dyson group (8): ActionButton, QuestionSlot, LocalVideo, Model3D, DirectoryView, PipelineRun, SubagentTasks, TreeDiagram (port of
/// Android `A2uiDyson.kt`). Funcs go out through `A2uiNode.openFunc` only and render disabled when `FuncRouter` rejects them;
/// Model3D is an info card (never downloaded); Explorer / Open on PC are PC-only buttons. SubagentTasks and TreeDiagram views are
/// in DysonCards.swift.
let dysonRenderers: [String: A2uiRenderer] = [
    "ActionButton": { n in
        let label = n.string("label").isBlank ? L("a2ui_open") : n.string("label")
        return AnyView(A2uiOpenButton(node: n, fn: n.string("func").trimmingCharacters(in: .whitespacesAndNewlines), label: label,
                                      identifier: "a2ui:ActionButton.button"))
    },
    "QuestionSlot": { AnyView(A2uiQuestionSlot(node: $0)) },
    "LocalVideo": { AnyView(A2uiLocalVideo(node: $0)) },
    "Model3D": { AnyView(A2uiModel3D(node: $0)) },
    "DirectoryView": { AnyView(A2uiDirectoryView(node: $0)) },
    "PipelineRun": { AnyView(A2uiPipelineRun(node: $0)) },
    "SubagentTasks": { AnyView(A2uiSubagentTasks(node: $0)) },
    "TreeDiagram": { AnyView(A2uiTreeDiagram(node: $0)) },
]

// MARK: QuestionSlot

/// The host-derived A2UI card of `embeddedQuestions[questionId]` (C34c), drawn with the generic renderer and answered through the
/// host's `onCardAction` under the card's own surface id. An old server (no `card`) shows the Questions note; withdrawn or unknown
/// shows "Question withdrawn.".
struct A2uiQuestionSlot: View {
    let node: A2uiNode

    var body: some View {
        switch node.embeddedQuestion(node.string("questionId")) {
        case .present(let q, let card?)?:
            A2uiSurface(dto: card, turnId: node.turnId, ctx: Self.cardContext(node.ctx, card: card, answered: q.answer != nil))
        case .present?:
            Text(L("conv_question_answer_in_panel")).font(.footnote).foregroundStyle(.secondary)
                .accessibilityIdentifier("S6.d4")
        default:
            Text(L("a2ui_question_withdrawn")).font(.footnote).foregroundStyle(.secondary)
                .accessibilityIdentifier("a2ui:QuestionSlot.withdrawn")
        }
    }

    /// The card's context: bound to its own question, read-only once answered; busy is the host turn's. The host turn's action
    /// error already shows in the outer surface's S6.k2 strip, so the card does not repeat it.
    static func cardContext(_ ctx: A2uiContext, card: JSONValue, answered: Bool) -> A2uiContext {
        var c = ctx
        c.questionBound = true
        c.answered = answered
        c.error = nil
        let cardId = A2uiBinding.asString(card["surfaceId"]) ?? ""
        if let send = ctx.onCardAction { c.onAction = { source, model in send(cardId, source, model) } } else { c.onAction = nil }
        return c
    }
}

// MARK: LocalVideo, Model3D

/// Info card (title, size or the `@mediaError` text) with Play opening the S13 streamed player in a sheet. A format the phone cannot
/// play shows "Can't play on phone" and the PC-only button instead. No thumbnail.
struct A2uiLocalVideo: View {
    let node: A2uiNode
    @State private var playing = false

    var body: some View {
        let path = node.string("path")
        let media = A2uiMediaMath.media(node.props)
        let unplayable = media.map { MediaSupport.verdict(ConversationModel.mediaFile(path, $0)) == .unplayable } ?? false
        let player = node.ctx.mediaPlayer
        HStack(spacing: 12) {
            Image(systemName: "film").font(.title3).foregroundStyle(.secondary).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 2) {
                Text(verbatim: A2uiMediaMath.firstNotBlank(node.string("title"), A2uiMediaMath.fileName(path), L("a2ui_video")))
                    .font(.subheadline.weight(.medium))
                let sub = unplayable ? L("media_unplayable")
                    : media.map { A2uiMediaMath.size($0.size) } ?? A2uiMediaMath.mediaError(node.props) ?? L("media_error")
                Text(verbatim: sub).font(.caption).foregroundStyle(.secondary)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if unplayable {
                PcOnlyButton(label: L("open_on_pc"))
            } else if media != nil, player != nil {
                Button { playing = true } label: { Label(L("media_play"), systemImage: "play.fill").frame(minHeight: 32) }
                    .buttonStyle(.bordered)
                    .accessibilityIdentifier("a2ui:LocalVideo.play")
            }
        }
        .a2uiOutlined()
        .sheet(isPresented: $playing) {
            if let media, let player {
                NavigationStack {
                    player(path, media)
                        .background(Color.black)
                        .toolbar {
                            ToolbarItem(placement: .topBarTrailing) {
                                Button { playing = false } label: { Image(systemName: "xmark").frame(minWidth: 44, minHeight: 44) }
                                    .accessibilityLabel(L("common_close"))
                            }
                        }
                }
                .accessibilityIdentifier("a2ui:LocalVideo.player")
                .preferredColorScheme(.dark)
            }
        }
    }
}

struct A2uiModel3D: View {
    let node: A2uiNode

    var body: some View {
        let name = A2uiMediaMath.fileName(node.string("path"))
        let ext = name.contains(".") ? (name.split(separator: ".").last.map { $0.lowercased() } ?? "") : ""
        let format = ext == "glb" || ext == "fbx" ? ext.uppercased() : nil
        let size = A2uiMediaMath.media(node.props).map { A2uiMediaMath.size($0.size) }
        let info = [name.isBlank ? nil : name, format, size].compactMap { $0 }.joined(separator: " · ")
        VStack(alignment: .leading, spacing: 4) {
            Text(verbatim: A2uiMediaMath.firstNotBlank(node.string("title"), name)).font(.subheadline.weight(.medium))
            if !info.isEmpty { Text(verbatim: info).font(.caption).foregroundStyle(.secondary) }
            Text(L("a2ui_model3d_note")).font(.caption)
            PcOnlyButton(label: L("open_on_pc"))
        }
        .a2uiOutlined()
    }
}

// MARK: DirectoryView

/// Inline listing (C31): tap a folder to navigate inside the card, tap a file to open the viewer, "Show all" opens the directory
/// sheet; "Open in Explorer" is PC-only.
struct A2uiDirectoryView: View {
    let node: A2uiNode

    private enum Listing {
        case loading
        case ok(WorkDirectoryListingDto)
        case failed(String)
    }

    @State private var current: String?
    @State private var listing = Listing.loading

    var body: some View {
        let root = A2uiMediaMath.dirKey(node.string("path"))
        let cur = current ?? root
        let rows = A2uiMediaMath.dirRows(node.number("height"))
        let leaf = String(cur.split(separator: "/").last ?? "")
        VStack(alignment: .leading, spacing: 4) {
            HStack(spacing: 8) {
                Image(systemName: "folder.fill").foregroundStyle(.secondary).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 0) {
                    Text(verbatim: A2uiMediaMath.firstNotBlank(node.string("title"), leaf, L("a2ui_folder")))
                        .font(.subheadline.weight(.medium)).lineLimit(1)
                    Text(verbatim: cur.isEmpty ? "." : cur).font(.caption2.monospaced()).foregroundStyle(.secondary)
                        .lineLimit(1).truncationMode(.middle)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                if cur != root {
                    Button(L("a2ui_back")) {
                        if case .ok(let l) = listing { current = A2uiMediaMath.dirBack(parent: l.parent, root: root) } else { current = root }
                    }
                    .buttonStyle(.borderless)
                    .frame(minHeight: 44)
                }
            }
            content(cur, rows)
            PcOnlyButton(label: L("open_in_explorer"))
        }
        .a2uiOutlined()
        .task(id: cur) {
            listing = .loading
            do {
                let l = try await node.ctx.listDirectory(cur)
                if !Task.isCancelled { listing = .ok(l) }
            } catch {
                if Task.isCancelled { return }
                listing = .failed(error as? HubError == .closed ? L("a2ui_feature_unavailable") : FilesError.from(error).text)
            }
        }
    }

    @ViewBuilder private func content(_ cur: String, _ rows: Int) -> some View {
        switch listing {
        case .loading:
            Text(L("a2ui_loading")).font(.caption).foregroundStyle(.secondary)
        case .failed(let text):
            Text(verbatim: text).font(.caption).foregroundStyle(.red)
        case .ok(let l):
            if l.entries.isEmpty { Text(L("a2ui_empty_folder")).font(.caption).foregroundStyle(.secondary) }
            ForEach(Array(l.entries.prefix(rows).enumerated()), id: \.offset) { _, e in row(e) }
            if l.entries.count > rows {
                HStack {
                    A2uiOpenButton(node: node, fn: "open_folder:" + (cur.isEmpty ? "." : cur), label: L("a2ui_show_all"),
                                   identifier: "a2ui:DirectoryView.showAll")
                    Text(L("a2ui_more", String(l.entries.count - rows))).font(.caption).foregroundStyle(.secondary)
                }
            }
        }
    }

    private func row(_ e: WorkDirectoryEntryDto) -> some View {
        let fileFn = A2uiMediaMath.live("open_file:" + e.relativePath)
        let meta = A2uiMediaMath.entryMeta(e)
        return Button {
            if e.isDirectory { current = A2uiMediaMath.dirKey(e.relativePath) } else if let fileFn { node.openFunc(fileFn) }
        } label: {
            HStack(spacing: 8) {
                Image(systemName: e.isDirectory ? "folder.fill" : "doc.text").foregroundStyle(.secondary).frame(width: 20)
                    .accessibilityHidden(true)
                Text(verbatim: e.name).font(.footnote).lineLimit(1).frame(maxWidth: .infinity, alignment: .leading)
                if !meta.isEmpty { Text(verbatim: meta).font(.caption2).foregroundStyle(.secondary).lineLimit(1) }
            }
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(!e.isDirectory && fileFn == nil)
        .accessibilityIdentifier("a2ui:DirectoryView.row")
    }
}

// MARK: PipelineRun

/// C36 snapshot, polled every 10 s while active and on screen (`PipelineCardModel`; `.task` cancels it on disappear). Keyed on the
/// props too: a surface update that points the same component at another run restarts polling.
struct A2uiPipelineRun: View {
    let node: A2uiNode
    @State private var model = PipelineCardModel()

    private struct PollKey: Equatable {
        let id: String
        let props: [String: JSONValue]
    }

    var body: some View {
        let c = model.card
        VStack(alignment: .leading, spacing: 6) {
            if c == nil { Text(L("a2ui_loading")).font(.caption).foregroundStyle(.secondary) }
            if let m = c?.message, !m.isBlank { Text(verbatim: m).font(.caption).foregroundStyle(.secondary) }
            ForEach(Array((c?.groups ?? []).enumerated()), id: \.offset) { _, g in group(g) }
        }
        .a2uiOutlined()
        .task(id: PollKey(id: node.id, props: node.props)) {
            let ctx = node.ctx, id = node.id
            await model.poll(fetch: { try await ctx.pipelineCard(id) })
        }
    }

    @ViewBuilder private func group(_ g: PipelineGroupDto) -> some View {
        if let run = g.run {
            HStack(spacing: 8) {
                VStack(alignment: .leading, spacing: 1) {
                    Text(verbatim: A2uiMediaMath.firstNotBlank(run.header, run.title)).font(.subheadline.weight(.medium))
                    if !run.header.isBlank && !run.title.isBlank { Text(verbatim: run.title).font(.caption) }
                    if !run.meta.isBlank { Text(verbatim: run.meta).font(.caption2.monospaced()).foregroundStyle(.secondary) }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                A2uiPipelineState(running: run.isRunning, label: run.stateLabel, stateClass: run.stateClass)
                if let f = run.openFunc { A2uiOpenButton(node: node, fn: f, identifier: "a2ui:PipelineRun.openRun") }
            }
        }
        ForEach(Array(g.jobs.enumerated()), id: \.offset) { _, j in
            if let m = j.message {
                Text(verbatim: m).font(.caption).foregroundStyle(.secondary)
            } else {
                HStack(spacing: 8) {
                    Text(verbatim: j.name).font(.caption).frame(maxWidth: .infinity, alignment: .leading)
                    A2uiPipelineState(running: j.isRunning, label: j.stateLabel, stateClass: j.stateClass)
                    if let d = j.duration { Text(verbatim: d).font(.caption2).foregroundStyle(.secondary) }
                    if let f = j.openFunc { A2uiOpenButton(node: node, fn: f, identifier: "a2ui:PipelineRun.openJob") }
                }
                .padding(.leading, 8)
            }
        }
        if g.hiddenJobs > 0 {
            Text(L("a2ui_more", String(g.hiddenJobs))).font(.caption2).foregroundStyle(.secondary).padding(.leading, 8)
        }
    }
}

/// A spinner while running, else a coloured dot and the state label.
struct A2uiPipelineState: View {
    let running: Bool
    let label: String
    let stateClass: String

    var body: some View {
        if running {
            ProgressView().controlSize(.small).accessibilityLabel(Text(verbatim: label))
        } else if !label.isBlank {
            HStack(spacing: 4) {
                Circle().fill(Self.color(stateClass)).frame(width: 8, height: 8).accessibilityHidden(true)
                Text(verbatim: label).font(.caption2)
            }
        }
    }

    static func color(_ stateClass: String) -> Color {
        switch stateClass {
        case "succeeded", "success": .green
        case "failed": .red
        case "running": DysonTheme.accent
        case "queued", "waiting": .orange
        default: .secondary
        }
    }
}
