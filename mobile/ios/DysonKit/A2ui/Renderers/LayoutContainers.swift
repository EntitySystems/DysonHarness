import SwiftUI

// Carousel, Tabs, Section, Accordion (registered in Layout.swift). Local selection state (tab, carousel page, open rows) wins over
// the prop until the host re-creates the node for a new surface revision (desktop `_local.Clear()` on a new revision).

/// Paged horizontal scroll: 1...2 items per page (`visibleItems` capped at 2), swipe, dots under it when there is more than one
/// page. The settled page is written back to a bound `activeIndex`. ponytail: with 2 visible, the last page aligns the final item
/// to the leading edge (view-aligned scrolling), as Android.
struct A2uiCarousel: View {
    let node: A2uiNode
    @State private var page: Int?
    @State private var started = false
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let refs = node.children()
        let visible = A2uiLayoutMath.carouselVisible(node.literalInt("visibleItems"))
        let gap = node.layoutStep("gap", 8)
        let last = max(0, refs.count - visible)
        let current = min(page ?? A2uiLayoutMath.index(node.number("activeIndex"), last: last), last)
        if !refs.isEmpty {
            VStack(spacing: 8) {
                ScrollView(.horizontal) {
                    HStack(alignment: .top, spacing: gap) {
                        ForEach(Array(refs.enumerated()), id: \.offset) { i, ref in
                            node.render(ref)
                                .frame(maxWidth: .infinity, alignment: .topLeading)
                                .containerRelativeFrame(.horizontal, count: visible, spacing: gap)
                        }
                    }
                    .scrollTargetLayout()
                }
                .scrollTargetBehavior(.viewAligned(limitBehavior: .always))
                .scrollIndicators(.hidden)
                .scrollPosition(id: $page, anchor: .leading)
                .onAppear {
                    guard !started else { return }
                    started = true
                    page = current
                }
                .onChange(of: page) { _, new in
                    // Only a real page change writes (the initial scroll to a bound activeIndex must not mark the surface dirty).
                    guard let new, A2uiLayoutMath.index(node.number("activeIndex"), last: last) != min(new, last) else { return }
                    _ = node.write("activeIndex", .int(Int64(min(new, last))))
                }
                if refs.count > visible {
                    A2uiPageDots(count: last + 1, current: current) { i in withAnimation(reduceMotion ? nil : .default) { page = i } }
                }
            }
            .frame(maxWidth: .infinity)
        }
    }
}

/// Page dots; VoiceOver gets one adjustable element ("Page 2 of 4", swipe up/down).
struct A2uiPageDots: View {
    let count: Int
    let current: Int
    let select: (Int) -> Void

    var body: some View {
        HStack(spacing: 6) {
            ForEach(0..<count, id: \.self) { i in
                Circle()
                    .fill(i == current ? DysonTheme.accent : Color(uiColor: .tertiaryLabel))
                    .frame(width: 6, height: 6)
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.vertical, 4)
        .accessibilityElement()
        .accessibilityValue(Text(verbatim: "\(current + 1) / \(count)"))
        .accessibilityAdjustableAction { direction in
            switch direction {
            case .increment: select(min(current + 1, count - 1))
            case .decrement: select(max(current - 1, 0))
            @unknown default: break
            }
        }
    }
}

/// Scrollable tab strip (max 20 tabs) with an accent underline, then the selected tab's `child`; full width. The choice is written
/// back to a bound `selectedIndex`.
struct A2uiTabs: View {
    let node: A2uiNode
    @State private var selected: Int?

    var body: some View {
        let tabs = node.layoutObjects("tabs", max: 20)
        if !tabs.isEmpty {
            let index = min(selected ?? A2uiLayoutMath.index(node.number("selectedIndex"), last: tabs.count - 1), tabs.count - 1)
            VStack(alignment: .leading, spacing: 8) {
                ScrollView(.horizontal) {
                    HStack(spacing: 0) {
                        ForEach(Array(tabs.enumerated()), id: \.offset) { i, tab in
                            tabButton(node.str(tab["title"]), on: i == index) {
                                selected = i
                                _ = node.write("selectedIndex", .int(Int64(i)))
                            }
                        }
                    }
                }
                .scrollIndicators(.hidden)
                .scrollBounceBehavior(.basedOnSize, axes: .horizontal)
                .overlay(alignment: .bottom) { Divider() }
                node.render(id: A2uiBinding.asString(tabs[index]["child"]))
                    .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private func tabButton(_ title: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(verbatim: title)
                .font(.subheadline.weight(on ? .semibold : .regular))
                .lineLimit(1)
                .foregroundStyle(on ? DysonTheme.accent : Color.secondary)
                .padding(.horizontal, 12)
                .frame(minHeight: 44)
                .overlay(alignment: .bottom) {
                    if on { Rectangle().fill(DysonTheme.accent).frame(height: 2) }
                }
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityAddTraits(on ? [.isSelected] : [])
    }
}

/// Eyebrow (accent), title (header trait), description, then the children with `gap` (default 8 pt); full width.
struct A2uiSection: View {
    let node: A2uiNode

    var body: some View {
        let eyebrow = node.has("eyebrow") ? node.string("eyebrow") : ""
        let description = node.has("description") ? node.string("description") : ""
        VStack(alignment: .leading, spacing: 8) {
            if !eyebrow.isEmpty {
                Text(verbatim: eyebrow).font(.caption.weight(.semibold)).foregroundStyle(DysonTheme.accent)
            }
            Text(verbatim: node.string("title")).font(.headline).accessibilityAddTraits(.isHeader)
            if !description.isEmpty {
                Text(verbatim: description).font(.subheadline).foregroundStyle(.secondary)
            }
            VStack(alignment: .leading, spacing: node.layoutStep("gap", 8)) { A2uiKids(node: node, refs: node.children()) }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

/// Expandable rows (max 50), each a DisclosureGroup with the row's `text` and `child`; `multiple` false keeps one row open.
struct A2uiAccordion: View {
    let node: A2uiNode
    @State private var open: Set<Int> = []
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    var body: some View {
        let items = node.layoutObjects("items", max: 50)
        let multiple = node.bool("multiple")
        VStack(alignment: .leading, spacing: 0) {
            ForEach(Array(items.enumerated()), id: \.offset) { i, item in
                DisclosureGroup(isExpanded: Binding(
                    get: { open.contains(i) },
                    set: { expanded in
                        withAnimation(reduceMotion ? nil : .default) { open = A2uiLayoutMath.accordion(open, row: i, expanded: expanded, multiple: multiple) }
                    }
                )) {
                    VStack(alignment: .leading, spacing: 8) {
                        if item["text"] != nil {
                            Text(verbatim: node.str(item["text"])).font(.body)
                        }
                        node.render(id: A2uiBinding.asString(item["child"]))
                            .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.top, 8)
                } label: {
                    Text(verbatim: node.str(item["title"])).font(.subheadline.weight(.semibold)).foregroundStyle(Color.primary)
                }
                .tint(Color.secondary)
                .padding(.vertical, 12)
                if i < items.count - 1 { Divider() }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}
