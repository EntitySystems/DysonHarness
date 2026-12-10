import SwiftUI

/// Layout group (17): Row, Column, List, Box, Card, Divider, Grid, GridItem, Flow, FlowItem, Carousel, CarouselItem,
/// CarouselMediaItem, Spacer, Tabs, Section, Accordion. Desktop: A2uiNode.razor (Row/Column/List/Card/Divider), A2uiLayout.razor,
/// A2uiMediaNode.razor (CarouselMediaItem); Android: A2uiLayout.kt. Mobile limits and the math: `A2uiLayoutMath` (LayoutEngine.swift).
/// Carousel, Tabs, Section and Accordion live in LayoutContainers.swift.
let layoutRenderers: [String: A2uiRenderer] = [
    "Row": { AnyView(A2uiLinear(node: $0, horizontal: true)) },
    "Column": { AnyView(A2uiLinear(node: $0, horizontal: false)) },
    "List": { n in AnyView(A2uiLinear(node: n, horizontal: n.literal("direction") == "horizontal", list: true)) },
    "Box": { n in AnyView(A2uiLinear(node: n, horizontal: n.literal("direction") == "row", wrap: n.bool("wrap"))) },
    "Card": { AnyView(A2uiCard(node: $0)) },
    "Divider": { AnyView(A2uiDivider(vertical: $0.literal("axis") == "vertical")) },
    "Grid": { AnyView(A2uiGrid(node: $0, flow: false)) },
    "Flow": { AnyView(A2uiGrid(node: $0, flow: true)) },
    "GridItem": { AnyView(A2uiItemBody(node: $0)) },
    "FlowItem": { AnyView(A2uiItemBody(node: $0)) },
    "CarouselItem": { AnyView(A2uiItemBody(node: $0)) },
    "CarouselMediaItem": { AnyView(A2uiCarouselMediaPlaceholder(node: $0)) },
    "Carousel": { AnyView(A2uiCarousel(node: $0)) },
    "Spacer": { n in
        let size = A2uiLayoutMath.spacer(n.literalInt("size"))
        return AnyView(Color.clear.frame(width: size, height: size).accessibilityHidden(true))
    },
    "Tabs": { AnyView(A2uiTabs(node: $0)) },
    "Section": { AnyView(A2uiSection(node: $0)) },
    "Accordion": { AnyView(A2uiAccordion(node: $0)) },
]

extension A2uiNode {
    /// `children` when the component has them, else its single `child` (Card, GridItem, FlowItem, CarouselItem: desktop `Body`).
    func layoutBody() -> [A2uiChildRef] {
        has("children") ? children() : (child().map { [$0] } ?? [])
    }

    /// Literal or bound array of objects under `key` (Tabs `tabs`, Accordion `items`); wrong-typed items skipped, capped
    /// (desktop `ListOf`).
    func layoutObjects(_ key: String, max: Int) -> [[String: JSONValue]] {
        let source = props[key]?.array ?? valueOf(props[key])?.array ?? []
        return Array(source.compactMap(\.object).prefix(max))
    }

    /// `gap` / `padding` on the 4 pt scale, or `fallback`.
    func layoutStep(_ prop: String, _ fallback: CGFloat = 0) -> CGFloat {
        A2uiSpacing.points(literalNumber(prop), default: fallback)
    }
}

/// Child views in order; `fill` stretches each to the width its parent gives (desktop block children). Put it in a VStack.
struct A2uiKids: View {
    let node: A2uiNode
    let refs: [A2uiChildRef]
    var fill = true

    var body: some View {
        ForEach(Array(refs.enumerated()), id: \.offset) { _, ref in
            if fill {
                node.render(ref).frame(maxWidth: .infinity, alignment: .leading)
            } else {
                node.render(ref)
            }
        }
    }
}

/// Row / Column / List / Box. Column: fills the width; `align` nil or stretch stretches the children, start/center/end aligns them;
/// `justify` and child weights are ignored (unbounded feed height, as Android). Row: `A2uiRowLayout` (justify, align, weights;
/// children shrink and wrap down to a floor) in a horizontal ScrollView that only scrolls when the row is wider than the screen.
/// A horizontal List keeps its children at their natural width and scrolls; both List axes are non-lazy (expandChildren caps
/// templates at 200).
struct A2uiLinear: View {
    let node: A2uiNode
    let horizontal: Bool
    var list = false
    var wrap = false
    @State private var width: CGFloat?

    var body: some View {
        let refs = node.children()
        let gap = node.layoutStep("gap")
        Group {
            if !horizontal {
                column(refs, gap)
            } else if wrap {
                A2uiWrapLayout(gap: gap) { A2uiKids(node: node, refs: refs, fill: false) }
                    .frame(maxWidth: .infinity, alignment: .leading)
            } else {
                row(refs, gap)
            }
        }
        .padding(node.layoutStep("padding"))
    }

    private func column(_ refs: [A2uiChildRef], _ gap: CGFloat) -> some View {
        let align = node.literal("align")
        let h: HorizontalAlignment = switch align {
        case "center": .center
        case "end": .trailing
        default: .leading
        }
        return VStack(alignment: h, spacing: gap) {
            A2uiKids(node: node, refs: refs, fill: align == nil || align == "stretch")
        }
        .frame(maxWidth: .infinity, alignment: Alignment(horizontal: h, vertical: .top))
    }

    private func row(_ refs: [A2uiChildRef], _ gap: CGFloat) -> some View {
        ScrollView(.horizontal) {
            A2uiRowLayout(gap: gap, justify: node.literal("justify"), align: node.literal("align"), available: list ? nil : width) {
                ForEach(Array(refs.enumerated()), id: \.offset) { _, ref in
                    node.render(ref).layoutValue(key: A2uiWeightKey.self, value: list ? nil : node.weightOf(ref.id))
                }
            }
        }
        .scrollBounceBehavior(.basedOnSize, axes: .horizontal)
        .defaultScrollAnchor(.leading)
        .onGeometryChange(for: CGFloat.self) { $0.size.width } action: { width = $0 }
    }
}

/// Outlined card: its `children` (else `child`) stacked with 8 pt gaps, 12 pt inside, full width.
struct A2uiCard: View {
    let node: A2uiNode

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: 12, style: .continuous)
        VStack(alignment: .leading, spacing: 8) { A2uiKids(node: node, refs: node.layoutBody()) }
            .padding(12)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Color(uiColor: .secondarySystemBackground), in: shape)
            .overlay(shape.strokeBorder(Color(uiColor: .separator)))
    }
}

/// Hairline; vertical spans its row's height (at least 16 pt).
struct A2uiDivider: View {
    let vertical: Bool

    var body: some View {
        if vertical {
            Rectangle().fill(Color(uiColor: .separator)).frame(width: 1).frame(minHeight: 16, maxHeight: .infinity)
        } else {
            Divider()
        }
    }
}

/// GridItem / FlowItem / CarouselItem body: `children` (else `child`) stacked with 8 pt gaps. GridItem/FlowItem `span` is read by
/// the parent grid; `rowSpan` is ignored on a phone.
struct A2uiItemBody: View {
    let node: A2uiNode

    var body: some View {
        VStack(alignment: .leading, spacing: 8) { A2uiKids(node: node, refs: node.layoutBody()) }
            .frame(maxWidth: .infinity, alignment: .topLeading)
    }
}

/// Grid / Flow: `A2uiGridLayout` (min(columns, width / max(minChildWidth, 120)) columns; Flow and a Grid without `columns`
/// auto-fit). A GridItem/FlowItem child spans `span` columns. Default gap 8 pt.
/// ponytail: rows are as tall as their tallest child, but a child is not stretched to the row height (a Card in a row of taller
/// Cards keeps its own height). Upgrade path: propose the row height and let FILL_BLOCKS take `maxHeight: .infinity`.
struct A2uiGrid: View {
    let node: A2uiNode
    let flow: Bool

    var body: some View {
        let refs = node.children()
        A2uiGridLayout(columns: flow ? nil : node.literalInt("columns"), minChildWidth: node.literalInt("minChildWidth"), gap: node.layoutStep("gap", 8)) {
            ForEach(Array(refs.enumerated()), id: \.offset) { _, ref in
                node.render(ref).layoutValue(key: A2uiSpanKey.self, value: span(ref.id))
            }
        }
        .padding(node.layoutStep("padding"))
    }

    private func span(_ id: String) -> Int {
        guard let component = node.componentOf(id), let name = component["component"]?.string,
              name == "GridItem" || name == "FlowItem" else { return 1 }
        return component["span"]?.int ?? 1
    }
}

/// CarouselMediaItem: a placeholder tile (title, the "image not loaded" note, caption); the url is never loaded (desktop parity).
struct A2uiCarouselMediaPlaceholder: View {
    let node: A2uiNode

    var body: some View {
        let title = ["title", "alt", "description", "caption"].map { node.string($0) }
            .first { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty } ?? ""
        let caption = node.string("caption")
        VStack(spacing: 4) {
            Image(systemName: "photo").font(.title3).foregroundStyle(.secondary).accessibilityHidden(true)
            if !title.isEmpty {
                Text(verbatim: title).font(.subheadline.weight(.semibold)).multilineTextAlignment(.center)
            }
            Text(L("a2ui_image_not_loaded")).font(.caption2).foregroundStyle(.secondary)
            if !caption.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && caption != title {
                Text(verbatim: caption).font(.caption).foregroundStyle(.secondary).multilineTextAlignment(.center)
            }
        }
        .padding(12)
        .frame(maxWidth: .infinity, minHeight: 120)
        .background(Color(uiColor: .tertiarySystemFill), in: RoundedRectangle(cornerRadius: 8, style: .continuous))
        .accessibilityElement(children: .combine)
    }
}
