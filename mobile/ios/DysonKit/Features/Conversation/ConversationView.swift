import SwiftUI

/// S6 Conversation: top bar (title, status), connection banner, busy strip (S6.c), the feed (S6.d) and the composer (S6.f).
/// The init signature is the contract AppRootView builds against. `onMenu` non-nil = Meta root (S6.a.menu opens S11), nil = Back.
struct ConversationView: View {
    let model: ConversationModel
    let supervisor: ConnectionSupervisor
    let hostName: String
    let onMenu: (() -> Void)?

    @State private var position = ScrollPosition(idType: String.self)
    /// The feed is scrolled to (within 48 pt of) its end.
    @State private var atBottom = true
    /// New content scrolls into view: true at the end, false once the user scrolls away from it.
    @State private var follow = true
    @State private var visibleIds: [String] = []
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
                }
            }
            .safeAreaInset(edge: .bottom, spacing: 0) {
                ComposerBar(composer: model.composer, picker: model.modelPicker, fieldEnabled: !model.loading, sendEnabled: connected && !model.loading)
            }
            .navigationBarTitleDisplayMode(.inline)
            .toolbar { toolbar }
            .sheet(isPresented: Binding(get: { model.modelPicker.sheetOpen }, set: { if !$0 { model.modelPicker.dismiss() } })) {
                ModelPickerSheet(picker: model.modelPicker)
            }
            .onChange(of: primaryQuestionId(feed)) { model.updatePrimary(visibleIds: visibleIds) }
            .task(id: supervisor.epoch) { await model.run() }
            .onDisappear { model.stop() }
            .region("S6")
    }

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
        let primary = primaryQuestionId(feed)
        return ScrollView {
            VStack(spacing: 0) {
                // The older-history row sits outside the scroll targets, so a prepend keeps the first turn anchored, not this row.
                if model.hasMore { olderRow }
                LazyVStack(spacing: 0) {
                    ForEach(feed) { e in
                        FeedEntryRow(entry: e, model: model, primaryQuestionId: primary).id(e.id)
                    }
                }
                .scrollTargetLayout()
                .padding(.bottom, 8)
            }
        }
        .scrollPosition($position)
        .defaultScrollAnchor(.bottom, for: .initialOffset)
        // Land on the newest entry once: the lazy stack's first bottom offset uses estimated row heights, so settle it again by id
        // after the first layout pass.
        .task {
            for _ in 0..<3 {
                guard follow, let last = model.feed.last?.id else { return }
                position.scrollTo(id: last, anchor: .bottom)
                try? await Task.sleep(for: .milliseconds(150))
            }
        }
        .scrollDismissesKeyboard(.interactively)
        .onScrollGeometryChange(for: Bool.self) { g in
            g.contentOffset.y + g.containerSize.height - g.contentInsets.bottom >= g.contentSize.height - 48
        } action: { _, bottom in
            atBottom = bottom
        }
        // Reaching the top loads older history (the row is also tappable).
        .onScrollGeometryChange(for: Bool.self) { g in
            g.contentOffset.y + g.contentInsets.top < 120
        } action: { _, top in
            if top && model.hasMore { Task { await model.loadOlder() } }
        }
        .onScrollPhaseChange { _, phase in
            switch phase {
            case .interacting: follow = false
            case .idle: follow = atBottom
            default: break
            }
        }
        .onScrollTargetVisibilityChange(idType: String.self, threshold: 0.2) { ids in
            let order = Dictionary(feed.enumerated().map { ($0.element.id, $0.offset) }, uniquingKeysWith: { a, _ in a })
            visibleIds = ids.sorted { (order[$0] ?? 0) < (order[$1] ?? 0) }
            model.updatePrimary(visibleIds: visibleIds)
        }
        .onChange(of: feed.last) { _, last in
            // Our own send always scrolls to it; anything else only while following the end.
            if follow || last?.id.hasPrefix("p-") == true { scrollToEnd(animated: true) }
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
        Button { Task { await model.loadOlder() } } label: {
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
        lowestVisibleOpenQuestion(visibleIds: visibleIds, turns: model.turns, submitting: model.submitting)
    }

    private func scrollToEnd(animated: Bool) {
        guard let last = model.feed.last?.id else { return }
        withAnimation(animated && !reduceMotion ? .easeOut(duration: 0.25) : nil) { position.scrollTo(id: last, anchor: .bottom) }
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
