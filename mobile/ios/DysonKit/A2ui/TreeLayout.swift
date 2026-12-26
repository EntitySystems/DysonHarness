import CoreGraphics
import Foundation

/// `color` is the fixed word red, green or accent.
nonisolated struct TreeTag: Equatable, Sendable {
    let label: String
    let color: String
}

/// One drawn card; `x` / `y` are points (= the desktop's px). `level` is the 0-based depth.
nonisolated struct TreeCard: Equatable, Sendable {
    let id: String
    let level: Int
    let title: String
    let text: String?
    let tags: [TreeTag]
    let x: Double
    let y: Double
}

/// `message` ("Empty tree.") replaces the diagram when set. `links` are polylines in the same space as the cards.
nonisolated struct TreeLayout: Equatable, Sendable {
    let message: String?
    let horizontal: Bool
    let width: Int
    let height: Int
    let cards: [TreeCard]
    let links: [[CGPoint]]
}

/// Port of `DysonA2uiTreeDiagram.Build` (Android `TreeLayoutBuilder`): one slot per leaf in preorder, parents centred over their
/// first and last child, fixed 200x112 cards. Never throws: malformed or over-cap input is cut short (the server validated it).
/// ponytail: unbalanced trees waste width (upgrade: Reingold-Tilford); node cap 100, depth 12, same as desktop.
nonisolated enum TreeLayoutBuilder {
    static let maxNodes = 100
    static let maxDepth = 12
    static let maxTags = 6
    static let cardW = 200
    static let cardH = 112
    static let gapMain = 40
    static let gapCross = 16
    static let empty = "Empty tree."

    private struct Flat {
        let id: String, level: Int, title: String, text: String?, tags: [TreeTag], parent: Int
        var firstChild = -1, lastChild = -1
        var slot = 0.0
    }

    static func build(_ nodes: JSONValue?, horizontal: Bool) -> TreeLayout {
        var flat: [Flat] = []
        if let list = nodes?.array { visit(list, 0, -1, &flat) }
        if flat.isEmpty { return TreeLayout(message: empty, horizontal: horizontal, width: 0, height: 0, cards: [], links: []) }

        var next = 0.0
        for i in flat.indices where flat[i].firstChild < 0 { flat[i].slot = next; next += 1 }
        for i in flat.indices.reversed() where flat[i].firstChild >= 0 {
            flat[i].slot = (flat[flat[i].firstChild].slot + flat[flat[i].lastChild].slot) / 2
        }

        let w = Double(cardW), h = Double(cardH), gm = Double(gapMain)
        var xs = [Double](repeating: 0, count: flat.count), ys = xs
        for i in flat.indices {
            let along = Double(flat[i].level) * (horizontal ? w + gm : h + gm)
            let across = flat[i].slot * (horizontal ? h + Double(gapCross) : w + Double(gapCross))
            if horizontal { xs[i] = along; ys[i] = across } else { xs[i] = across; ys[i] = along }
        }

        var cards: [TreeCard] = []
        var links: [[CGPoint]] = []
        for (i, n) in flat.enumerated() {
            cards.append(TreeCard(id: n.id, level: n.level, title: n.title, text: n.text, tags: n.tags, x: xs[i], y: ys[i]))
            let p = n.parent
            guard p >= 0 else { continue }
            if horizontal {
                let mid = xs[p] + w + gm / 2
                links.append([
                    CGPoint(x: xs[p] + w, y: ys[p] + h / 2), CGPoint(x: mid, y: ys[p] + h / 2),
                    CGPoint(x: mid, y: ys[i] + h / 2), CGPoint(x: xs[i], y: ys[i] + h / 2),
                ])
            } else {
                let mid = ys[p] + h + gm / 2
                links.append([
                    CGPoint(x: xs[p] + w / 2, y: ys[p] + h), CGPoint(x: xs[p] + w / 2, y: mid),
                    CGPoint(x: xs[i] + w / 2, y: mid), CGPoint(x: xs[i] + w / 2, y: ys[i]),
                ])
            }
        }
        let width = Int((xs.max() ?? 0).rounded(.up)) + cardW
        let height = Int((ys.max() ?? 0).rounded(.up)) + cardH
        return TreeLayout(message: nil, horizontal: horizontal, width: width, height: height, cards: cards, links: links)
    }

    private static func visit(_ list: [JSONValue], _ level: Int, _ parent: Int, _ flat: inout [Flat]) {
        if level >= maxDepth { return }
        for item in list {
            if flat.count >= maxNodes { return }
            guard let node = item.object else { continue }
            let tags = (node["tags"]?.array ?? []).compactMap(\.object).prefix(maxTags).map { t in
                let color = A2uiBinding.asString(t["color"])
                return TreeTag(label: A2uiBinding.asString(t["label"]) ?? "", color: color == "red" || color == "green" ? color! : "accent")
            }
            let text = A2uiBinding.asString(node["text"]).flatMap { $0.isBlank ? nil : $0 }
            let index = flat.count
            flat.append(Flat(
                id: A2uiBinding.asString(node["id"]) ?? "", level: level, title: A2uiBinding.asString(node["title"]) ?? "", text: text,
                tags: Array(tags), parent: parent))
            if parent >= 0 {
                if flat[parent].firstChild < 0 { flat[parent].firstChild = index }
                flat[parent].lastChild = index
            }
            if let kids = node["children"]?.array { visit(kids, level + 1, index, &flat) }
        }
    }
}
