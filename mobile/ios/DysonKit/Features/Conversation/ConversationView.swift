import SwiftUI

/// S6 Conversation: top bar (title, status), connection banner, busy strip (S6.c), the feed (S6.d) and the composer (S6.f).
/// The init signature is the contract AppRootView builds against. `onMenu` non-nil = Meta root (S6.a.menu opens S11), nil = Back.
/// `panel` (Meta root only) adds S6.g, the S10 overlay, the S6.d7 chips and the S6.d8 / S6.i comments; `onOpenAgent` opens an
/// agent log. A read-only model (agent log) has no composer.
struct ConversationView: View {
    let model: ConversationModel
    let supervisor: ConnectionSupervisor
    let hostName: String
    let onMenu: (() -> Void)?
    var panel: MetaPanelModel?
    var onOpenAgent: (AgentNodeDto) -> Void = { _ in }

    @State private var position = ScrollPosition(idType: String.self)
    /// The feed is scrolled to (within 48 pt of) its end.
    @State private var atBottom = true
    /// New content scrolls into view: true at the end, false once the user scrolls away from it.
    @State private var follow = true
    /// Set by our own `scrollTo` to a short window: an idle phase inside it must not re-evaluate `follow` (geometry lags content
    /// growth, so `atBottom` can still be false then). Time-boxed so a scroll that never reaches idle cannot leave it stuck;
    /// a user drag ends it at once.
    @State private var selfScrollUntil = Date.distantPast
    /// Reaching the top auto-loads older history once; re-armed only after the user scrolls away from the top again, so a prepend
    /// that leaves the top in view (or a short feed) does not cascade.
    @State private var olderArmed = false
    @State private var visibleIds: [String] = []
    /// The screen height the S6.l HUD cap is a share of.
    @State private var screenHeight: CGFloat = 0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var connected: Bool { supervisor.state == .connected }

    var body: some View {
        let feed = model.feed
        // A ZStack with a hidden spacer so the S6 identifier stays on its own container and does not replace S6.d.
        ZStack {
            Color.clear.accessibilityHidden(true)
            content(feed)
        }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .safeAreaInset(edge: .top, spacing: 0) {
                VStack(spacing: 0) {
                    ConnectionBanner(state: supervisor.state, hostName: hostName) { supervisor.retryNow() }
                    if model.isBusy { BusyStrip() }
                    if let hud = model.hud {
                        MetaHudDrawer(hud: hud, model: model, panel: panel, maxHeight: screenHeight * Self.hudMaxHeightShare, onOpenAgent: onOpenAgent)
                    }
                }
            }
            .safeAreaInset(edge: .bottom, spacing: 0) {
                if !model.readOnly {
                    ComposerBar(composer: model.composer, picker: model.modelPicker, fieldEnabled: !model.loading, sendEnabled: connected && !model.loading)
                }
            }
            .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { screenHeight = $0 }
            .overlay {
                if let panel { MetaPanelOverlay(panel: panel, onOpenAgent: onOpenAgent) }
            }
            .commentEditor(panel, .session)
            .transientNotice(L("plan_comment_sent"), trigger: panel?.chatComments.sentNotice ?? 0)
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { toolbar }
            .sheet(isPresented: Binding(get: { model.modelPicker.sheetOpen }, set: { if !$0 { model.modelPicker.dismiss() } })) {
                ModelPickerSheet(picker: model.modelPicker)
            }
            .modifier(FilesPresenter(files: model.files))
            .onChange(of: primaryQuestionId(feed)) { model.updatePrimary(visibleIds: visibleIds) }
            .task(id: supervisor.epoch) { await model.run() }
            .onDisappear { model.stop() }
            .region("S6")
    }

    /// `DysonMetaHud.MaxHeightPercent` (30) as a share of the screen height.
    static let hudMaxHeightShare: CGFloat = 0.30

    // MARK: Top bar (S6.a)

    @ToolbarContentBuilder private var toolbar: some ToolbarContent {
        ToolbarItem(placement: .principal) {
            VStack(spacing: 0) {
                Text(model.title).font(.headline).lineLimit(1)
                Text(subtitle).font(.caption).foregroundStyle(.secondary).lineLimit(1)
            }
            .accessibilityElement(children: .combine)
            .accessibilityAddTraits(.isHeader)
            .accessibilityIdentifier("S6.a")
        }
        if let onMenu {
            ToolbarItem(placement: .topBarLeading) {
                Button(action: onMenu) { Image(systemName: "line.3.horizontal") }
                    .accessibilityLabel(L("conv_menu_open"))
                    .accessibilityIdentifier("S6.a.menu")
            }
        }
        if let panel {
            ToolbarItem(placement: .topBarTrailing) {
                Button { panel.togglePanel() } label: { Image(systemName: "sidebar.trailing") }
                    .accessibilityLabel(L("meta_panel_open"))
                    .accessibilityValue(L(panel.panelOpen ? "meta_panel_state_open" : "meta_panel_state_closed"))
                    .accessibilityIdentifier("S6.g")
            }
        }
    }

    private var subtitle: String {
        let status = L(model.isBusy ? "conv_status_busy" : "conv_status_idle")
        return model.queuedCount > 0 ? status + " · " + L("conv_queued", String(model.queuedCount)) : status
    }

    // MARK: Feed (S6.d)

    @ViewBuilder private func content(_ feed: [FeedEntry]) -> some View {
        if model.loading && model.isEmpty {
            ProgressView().accessibilityLabel(L("common_loading"))
        } else if model.showsError {
            InlineErrorRow(message: L("common_server_error")) { Task { await model.retry() } }
                .padding(16)
                .frame(maxHeight: .infinity, alignment: .top)
        } else if model.isEmpty {
            Text(L("conv_empty"))
                .font(.callout)
                .foregroundStyle(.secondary)
                .multilineTextAlignment(.center)
                .padding(32)
                .accessibilityIdentifier("S6.d")
        } else {
            feedView(feed)
        }
    }

    private func feedView(_ feed: [FeedEntry]) -> some View {
        ScrollView {
            VStack(spacing: 0) {
                if model.needsResync {
                    // A catch-up after a reconnect failed: the feed may miss turns until a resync succeeds.
                    InlineErrorRow(message: L("common_server_error")) { Task { await model.resync() } }
                        .padding(.horizontal, 16)
                        .padding(.vertical, 8)
                }
                // The older-history row sits outside the scroll targets, so a prepend keeps the first turn anchored, not this row.
                if model.hasMore {
                    if model.olderError != nil {
                        InlineErrorRow(message: L("common_server_error")) { loadOlderKeepingPlace() }
                            .padding(.horizontal, 16)
                            .padding(.vertical, 8)
                    } else {
                        olderRow
                    }
                }
                LazyVStack(spacing: 0) {
                    ForEach(feed) { e in
                        FeedEntryRow(entry: e, model: model, panel: panel, onOpenAgent: onOpenAgent).id(e.id)
                    }
                }
                .scrollTargetLayout()
                .padding(.bottom, 8)
            }
        }
        .scrollPosition($position)
        // Land on the newest entry by id only, settled again after the first layout passes. No `defaultScrollAnchor(.bottom)`: its
        // first offset comes from the lazy stack's estimated row heights, and when the last row is a tall surface (a 240 pt chart)
        // the measured content shrinks below that offset, leaving the feed blank with no visible id to scroll back to.
        .task {
            for _ in 0..<3 {
                guard follow, let last = model.feed.last?.id else { return }
                scroll(to: last, anchor: .bottom, animated: false)
                try? await Task.sleep(for: .milliseconds(150))
            }
        }
        .scrollDismissesKeyboard(.interactively)
        .onScrollGeometryChange(for: Bool.self) { g in
            g.contentOffset.y + g.containerSize.height - g.contentInsets.bottom >= g.contentSize.height - 48
        } action: { _, bottom in
            atBottom = bottom
        }
        // Reaching the top loads older history once per visit (the row is also tappable).
        .onScrollGeometryChange(for: Bool.self) { g in
            g.contentOffset.y + g.contentInsets.top < 120
        } action: { _, top in
            if !top { olderArmed = true } else if olderArmed && model.hasMore && !model.loadingOlder { loadOlderKeepingPlace() }
        }
        .onScrollPhaseChange { _, phase in
            switch phase {
            case .interacting:
                selfScrollUntil = .distantPast
                follow = false
            case .idle:
                if Date() >= selfScrollUntil { follow = atBottom }
            default: break
            }
        }
        .onScrollTargetVisibilityChange(idType: String.self, threshold: 0.2) { ids in
            let order = Dictionary(feed.enumerated().map { ($0.element.id, $0.offset) }, uniquingKeysWith: { a, _ in a })
            visibleIds = ids.sorted { (order[$0] ?? 0) < (order[$1] ?? 0) }
            model.updatePrimary(visibleIds: visibleIds)
        }
        .onChange(of: model.pending.map(\.id)) { old, new in
            // A new pending id is our own send (or retry): always bring it into view and follow again.
            guard new.contains(where: { !old.contains($0) }) else { return }
            follow = true
            scrollToEnd(animated: true)
        }
        .onChange(of: feed.last) { old, new in
            // Anything else only while following, and only when the last entry is new or grew (not on every mutation).
            guard follow, let new, new.id != old?.id || Self.extent(new) > Self.extent(old) else { return }
            scrollToEnd(animated: true)
        }
        // S10.g Show in chat: bring that turn into view once.
        .onChange(of: panel?.scrollToTurn, initial: true) { _, turnId in
            guard let turnId, let panel else { return }
            let id = "t-" + turnId
            if model.feed.contains(where: { $0.id == id }) {
                follow = false
                scroll(to: id, anchor: .top, animated: true)
            }
            panel.scrolledToTurn()
        }
        .overlay(alignment: .bottomLeading) {
            if let panel { CommentsBubble(panel: panel) }
        }
        .overlay(alignment: .bottomTrailing) {
            if !atBottom && !follow {
                Button {
                    follow = true
                    scrollToEnd(animated: true)
                } label: {
                    Image(systemName: "chevron.down")
                        .font(.body.weight(.semibold))
                        .frame(width: 44, height: 44)
                        .background(.regularMaterial, in: Circle())
                }
                .buttonStyle(.plain)
                .padding(16)
                .accessibilityLabel(L("conv_new_messages"))
                .accessibilityIdentifier("S6.e")
            }
        }
        .region("S6.d")
    }

    private var olderRow: some View {
        Button { loadOlderKeepingPlace() } label: {
            Group {
                if model.loadingOlder { ProgressView() } else { Text(L("conv_load_older")).foregroundStyle(DysonTheme.accent) }
            }
            .frame(maxWidth: .infinity, minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .padding(.vertical, 4)
        .accessibilityIdentifier("S6.d1")
    }

    private func primaryQuestionId(_ feed: [FeedEntry]) -> String? {
        lowestVisibleOpenQuestion(visibleIds: visibleIds, turns: model.turns, busyTurns: model.a2uiBusy)
    }

    private func scrollToEnd(animated: Bool) {
        guard let last = model.feed.last?.id else { return }
        scroll(to: last, anchor: .bottom, animated: animated)
    }

    private func scroll(to id: String, anchor: UnitPoint, animated: Bool) {
        selfScrollUntil = Date().addingTimeInterval(0.6)
        withAnimation(animated && !reduceMotion ? .easeOut(duration: 0.25) : nil) { position.scrollTo(id: id, anchor: anchor) }
    }

    /// One older page; afterwards the previously first entry is put back at the top so the reader keeps their place.
    private func loadOlderKeepingPlace() {
        guard !model.loadingOlder else { return }
        olderArmed = false
        let anchor = model.feed.first?.id
        Task {
            await model.loadOlder()
            if let anchor { scroll(to: anchor, anchor: .top, animated: false) }
        }
    }

    /// A size that grows as an entry streams or gains parts: agent text, bubbles, images, a question card, tool calls.
    private static func extent(_ e: FeedEntry?) -> Int {
        switch e {
        case .turn(let t)?:
            (t.agentText?.count ?? 0) + t.bubbles.reduce(0) { $0 + $1.text.count + $1.imageCount } + (t.question == nil ? 0 : 1) + t.toolCalls
        case .pending(let p)?: p.text.count + p.images.count
        case .actions(_, let a)?: a.count
        case .tail(let t)?: (t.agentText?.count ?? 0) + (t.question == nil ? 0 : 1)
        case .interim(_, _, let text)?: text.count
        case .call(_, let c)?: c.status.count + (c.resultPreview?.count ?? 0)
        case .logHeader(_, let count, let omitted, let expanded, _)?: count + omitted + (expanded ? 1 : 0)
        case .chip?: 1
        case .surface(_, let s)?: (s["revision"]?.int ?? 0) + (s["components"]?.array?.count ?? 0)
        case nil: 0
        }
    }
}

/// The S6.d10 targets: S13 as a cover (unless S13.dir is up, which presents it itself), S13.dir and S13.scratch (`open_plan:` opens the Meta panel's S10.f sheet).
/// Each sheet sits on its own background view so only one presentation modifier hangs on any one view.
private struct FilesPresenter: ViewModifier {
    let files: FilesModel?

    @ViewBuilder func body(content: Content) -> some View {
        if let f = files {
            content
                .fullScreenCover(isPresented: Binding(get: { f.file != nil && f.directory == nil }, set: { if !$0 { f.closeFile() } })) {
                    FileViewer(model: f)
                }
                .background {
                    Color.clear
                        .sheet(isPresented: Binding(get: { f.directory != nil }, set: { if !$0 { f.closeDirectory() } })) { DirectorySheet(model: f) }
                }
                .background {
                    Color.clear
                        .sheet(isPresented: Binding(get: { f.scratch != nil }, set: { if !$0 { f.closeScratch() } })) { ScratchSheet(model: f) }
                }
        } else {
            content
        }
    }
}

/// S6.l HUD drawer (C45, Meta root only): a pull tab over the HUD surface, collapsed by default. In Auto mode the model opens it on
/// a newer revision after the first snapshot; in Manual mode (F62) only the tab does. The content is capped at 30% of the screen
/// and scrolls. Never question-bound, but every catalog component draws: ActionButton funcs go through the conversation's func
/// router, QuestionSlot cards answer through `onCardAction` (C35), media through the files hooks.
private struct MetaHudDrawer: View {
    let hud: MetaHudDto
    let model: ConversationModel
    let panel: MetaPanelModel?
    let maxHeight: CGFloat
    let onOpenAgent: (AgentNodeDto) -> Void
    @Environment(\.openURL) private var openURL
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var contentHeight: CGFloat = 88
    /// F62 open mode, per device; switching never opens or closes the drawer.
    @AppStorage(ConversationModel.hudManualKey) private var hudManual = false

    var body: some View {
        VStack(spacing: 0) {
            if model.hudOpen {
                ScrollView {
                    surface
                        .padding(.horizontal, 16)
                        .padding(.top, 8)
                        .onGeometryChange(for: CGFloat.self) { $0.size.height } action: { contentHeight = $0 }
                }
                .scrollBounceBehavior(.basedOnSize)
                // Hugs a short HUD; a tall one stops at the 30% cap and scrolls.
                .frame(height: min(contentHeight, max(maxHeight, 88)))
                .transition(.opacity.combined(with: .move(edge: .top)))
                .accessibilityIdentifier("S6.l.panel")
            }
            // The tab stays centred; the mode toggle hangs off its trailing edge (8pt gap), outside the centring layout.
            tab.overlay(alignment: .trailing) {
                modeToggle.alignmentGuide(.trailing) { $0[.leading] - 8 }
            }
        }
        .frame(maxWidth: .infinity)
        .background(.bar)
        .overlay(alignment: .bottom) { Divider() }
        .clipped()
        .animation(reduceMotion ? nil : .easeOut(duration: 0.22), value: model.hudOpen)
        .region("S6.l")
    }

    private var surface: some View {
        let open = openURL
        var ctx = model.a2uiContext(turnId: hud.turnId, surface: hud.surface) { open($0) }
        let agents = panel?.agents.value ?? []
        ctx.agents = agents
        ctx.onOpenAgent = { id in if let a = AgentNodeDto.find(agents, id: id) { onOpenAgent(a) } }
        return A2uiSurface(dto: hud.surface, turnId: hud.turnId, ctx: ctx)
    }

    private var tab: some View {
        Button { model.toggleHud() } label: {
            HStack(spacing: 6) {
                Image(systemName: "chevron.down")
                    .font(.caption.weight(.semibold))
                    .rotationEffect(.degrees(model.hudOpen ? 180 : 0))
                Text(L("meta_hud_tab")).font(.footnote.weight(.semibold))
            }
            .foregroundStyle(model.hudOpen ? DysonTheme.accent : .secondary)
            .padding(.horizontal, 14)
            .frame(minWidth: 88, minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel(L("meta_hud_tab"))
        .accessibilityValue(L(model.hudOpen ? "meta_hud_expanded" : "meta_hud_collapsed"))
        .accessibilityAddTraits(.isButton)
        .accessibilityIdentifier("S6.l.tab")
    }

    /// F62 Auto / Manual segmented control: visible (and reachable) only while the drawer is expanded; fades with the drawer.
    private var modeToggle: some View {
        Picker(L("meta_hud_mode"), selection: $hudManual) {
            Text(L("meta_hud_mode_auto")).tag(false)
            Text(L("meta_hud_mode_manual")).tag(true)
        }
        .pickerStyle(.segmented)
        .controlSize(.small)
        .font(.footnote.weight(.semibold))
        .fixedSize()
        .frame(minHeight: 44)
        .accessibilityIdentifier("S6.l.mode")
        .opacity(model.hudOpen ? 1 : 0)
        .allowsHitTesting(model.hudOpen)
        .accessibilityHidden(!model.hudOpen)
    }
}

/// S6.c: indeterminate strip under the top bar while the session is busy (static under Reduce Motion).
private struct BusyStrip: View {
    @State private var phase: CGFloat = 0
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        GeometryReader { geo in
            ZStack(alignment: .leading) {
                DysonTheme.accent.opacity(0.25)
                if !reduceMotion {
                    Capsule()
                        .fill(DysonTheme.accent)
                        .frame(width: geo.size.width * 0.3)
                        .offset(x: (phase * 1.3 - 0.3) * geo.size.width)
                }
            }
        }
        .frame(height: 3)
        .clipped()
        .onAppear {
            guard !reduceMotion else { return }
            withAnimation(.linear(duration: 1.2).repeatForever(autoreverses: false)) { phase = 1 }
        }
        .accessibilityElement()
        .accessibilityLabel(L("conv_status_busy"))
        .accessibilityIdentifier("S6.c")
    }
}
