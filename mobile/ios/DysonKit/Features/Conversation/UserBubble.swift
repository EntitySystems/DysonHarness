import SwiftUI

/// S6.d2: the user's prompt (or an injected comment), trailing on the solid accent. Pictures with URLs show as the S6.d2b grid;
/// otherwise `imageCount` > 0 shows the count chip (S6.d2a).
struct UserBubble: View {
    let text: String
    var imageCount = 0
    var images: [TurnImageDto] = []
    var caption: String?
    /// S6.d8: set on commentable Meta-root bubbles (selectable text with the Comment menu and action).
    var onComment: ((String) -> Void)?

    var body: some View {
        VStack(alignment: .trailing, spacing: 2) {
            VStack(alignment: .leading, spacing: 6) {
                if !text.isBlank {
                    if let onComment {
                        SelectableTextView(text: SelectableTextView.plain(text, color: .white), onComment: onComment, hug: true, tint: .white)
                    } else {
                        Text(text).textSelection(.enabled)
                    }
                }
                if images.contains(where: { $0.url != nil }) {
                    ChatImageGrid(images: images)
                } else if imageCount > 0 {
                    Label(Self.imageCountLabel(imageCount), systemImage: "photo")
                        .font(.subheadline.weight(.medium))
                        .accessibilityIdentifier("S6.d2a")
                }
            }
            .foregroundStyle(.white)
            .padding(.horizontal, 12)
            .padding(.vertical, 8)
            .background(DysonTheme.accentSolid, in: RoundedRectangle(cornerRadius: 16))
            .frame(maxWidth: 320, alignment: .trailing)
            if let caption {
                Text(caption).font(.caption).foregroundStyle(.secondary)
            }
        }
        .frame(maxWidth: .infinity, alignment: .trailing)
        .padding(.horizontal, 12)
        .padding(.vertical, 4)
    }

    static func imageCountLabel(_ n: Int) -> String { n == 1 ? L("conv_image_one") : L("conv_images", String(n)) }
}

/// S6.d5 (in flight or queued, with its caption) and S6.d6 (failed, with Retry): a send the server has not echoed yet.
struct PendingBubble: View {
    let send: PendingSend
    let onRetry: () -> Void

    var body: some View {
        if send.failed {
            VStack(alignment: .trailing, spacing: 0) {
                UserBubble(text: send.text, imageCount: send.images.count)
                HStack(spacing: 8) {
                    Text(L("conv_send_failed")).font(.caption.weight(.medium)).foregroundStyle(.red)
                    Button(L("common_retry"), action: onRetry)
                        .font(.caption.weight(.semibold))
                        .frame(minHeight: 44)
                        .accessibilityIdentifier("S6.d6.retry")
                }
                .padding(.horizontal, 12)
            }
            .frame(maxWidth: .infinity, alignment: .trailing)
            .region("S6.d6")
        } else {
            UserBubble(text: send.text, imageCount: send.images.count, caption: L(send.queued ? "conv_queued_bubble" : "conv_sending"))
                .region("S6.d5")
        }
    }
}
