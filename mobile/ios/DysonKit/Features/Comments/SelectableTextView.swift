import SwiftUI
import UIKit

/// S10.f1 / S6.d8: a non-editable, selectable `UITextView` (SwiftUI `Text` only selects the whole text). When `onComment` is set,
/// the native edit menu gets `plan_comment_action` after Copy / Select All for a non-blank selection (the selection clears once
/// chosen), and VoiceOver gets a Comment custom action that quotes the whole text. For accessibility (VoiceOver, UI tests) it reads
/// as a plain static `Text`. Sizes itself to the proposed width.
struct SelectableTextView: View {
    let text: NSAttributedString
    var onComment: ((String) -> Void)?
    /// Hug the text's natural width (bubbles) instead of filling the proposed width.
    var hug = false
    /// Selection handles and highlight (the accent is invisible on the accent bubble).
    var tint: UIColor?

    var body: some View {
        SelectableTextRep(text: text, onComment: onComment, hug: hug, tint: tint)
            .accessibilityRepresentation { Text(verbatim: text.string) }
            .accessibilityActions {
                if let onComment { Button(L("plan_comment_action")) { onComment(text.string) } }
            }
    }
}

private struct SelectableTextRep: UIViewRepresentable {
    let text: NSAttributedString
    let onComment: ((String) -> Void)?
    let hug: Bool
    let tint: UIColor?

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeUIView(context: Context) -> UITextView {
        let v = UITextView()
        v.isEditable = false
        v.isSelectable = true
        v.isScrollEnabled = false
        v.backgroundColor = .clear
        v.textContainerInset = .zero
        v.textContainer.lineFragmentPadding = 0
        v.delegate = context.coordinator
        v.setContentCompressionResistancePriority(.defaultLow, for: .horizontal)
        return v
    }

    func updateUIView(_ v: UITextView, context: Context) {
        context.coordinator.onComment = onComment
        if context.coordinator.last != text {
            v.attributedText = text
            context.coordinator.last = text
        }
        if let tint { v.tintColor = tint }
    }

    func sizeThatFits(_ proposal: ProposedViewSize, uiView: UITextView, context: Context) -> CGSize? {
        let maxW = proposal.width.flatMap { $0.isFinite ? $0 : nil } ?? 10_000
        let natural = ceil(text.boundingRect(
            with: CGSize(width: maxW, height: .greatestFiniteMagnitude), options: [.usesLineFragmentOrigin, .usesFontLeading], context: nil
        ).width) + 1
        let w = hug || proposal.width == nil ? min(maxW, natural) : maxW
        return CGSize(width: w, height: ceil(uiView.sizeThatFits(CGSize(width: w, height: .greatestFiniteMagnitude)).height))
    }

    final class Coordinator: NSObject, UITextViewDelegate {
        var onComment: ((String) -> Void)?
        var last: NSAttributedString?

        func textView(_ tv: UITextView, editMenuForTextIn range: NSRange, suggestedActions: [UIMenuElement]) -> UIMenu? {
            let all: String = tv.text ?? ""
            guard let onComment, let r = Range(range, in: all), !String(all[r]).isBlank else { return nil }
            let selected = String(all[r])
            let action = UIAction(title: L("plan_comment_action"), image: UIImage(systemName: "text.bubble")) { [weak tv] _ in
                tv?.selectedTextRange = nil
                onComment(selected)
            }
            var items = suggestedActions
            items.insert(action, at: min(1, items.count)) // after the standard Copy / Select All group
            return UIMenu(children: items)
        }
    }

}

extension SelectableTextView {
    // MARK: Markdown -> NSAttributedString (the same block subset as MarkdownText)

    static func plain(_ s: String, color: UIColor = .label) -> NSAttributedString {
        NSAttributedString(string: s, attributes: [.font: UIFont.preferredFont(forTextStyle: .body), .foregroundColor: color])
    }

    static func markdown(_ text: String, color: UIColor = .label) -> NSAttributedString {
        let out = NSMutableAttributedString()
        let body = UIFont.preferredFont(forTextStyle: .body)
        for (i, b) in MarkdownText.blocks(text).enumerated() {
            if i > 0 { out.append(NSAttributedString(string: "\n")) }
            switch b {
            case .heading(let level, let t): out.append(inline(t, level == 1 ? .title2 : level == 2 ? .title3 : .headline, bold: true, color))
            case .paragraph(let t): out.append(inline(t, .body, bold: false, color))
            case .item(let marker, let t):
                out.append(NSAttributedString(string: marker + " ", attributes: [.font: body, .foregroundColor: color]))
                out.append(inline(t, .body, bold: false, color))
            case .code(let c):
                out.append(NSAttributedString(string: c, attributes: [
                    .font: UIFont.monospacedSystemFont(ofSize: body.pointSize * 0.9, weight: .regular), .foregroundColor: color,
                ]))
            }
        }
        let p = NSMutableParagraphStyle()
        p.paragraphSpacing = 8
        out.addAttribute(.paragraphStyle, value: p, range: NSRange(location: 0, length: out.length))
        return out
    }

    private static func inline(_ s: String, _ style: UIFont.TextStyle, bold: Bool, _ color: UIColor) -> NSAttributedString {
        let a = MarkdownText.inline(s)
        let base = UIFont.preferredFont(forTextStyle: style)
        let out = NSMutableAttributedString()
        for run in a.runs {
            let intent = run.inlinePresentationIntent ?? []
            var traits: UIFontDescriptor.SymbolicTraits = []
            if bold || intent.contains(.stronglyEmphasized) { traits.insert(.traitBold) }
            if intent.contains(.emphasized) { traits.insert(.traitItalic) }
            var font = base.fontDescriptor.withSymbolicTraits(traits).map { UIFont(descriptor: $0, size: 0) } ?? base
            if intent.contains(.code) { font = .monospacedSystemFont(ofSize: base.pointSize * 0.92, weight: bold ? .semibold : .regular) }
            var attrs: [NSAttributedString.Key: Any] = [.font: font, .foregroundColor: color]
            if let link = run.link { attrs[.link] = link }
            out.append(NSAttributedString(string: String(a[run.range].characters), attributes: attrs))
        }
        return out
    }
}

