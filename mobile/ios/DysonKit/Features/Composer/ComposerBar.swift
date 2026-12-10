import SwiftUI

/// S6.f composer: attachment strip, the pill (attach, text field, Send or Stop), the note line and the model button (S6.f.model).
struct ComposerBar: View {
    let composer: ComposerModel
    let picker: ModelPickerModel
    /// False while the conversation is still loading.
    let fieldEnabled: Bool
    /// Connected and loaded.
    let sendEnabled: Bool
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            if !composer.attachments.isEmpty { AttachmentStrip(composer: composer) }
            HStack(alignment: .bottom, spacing: 2) {
                AttachButton(composer: composer)
                    .disabled(!fieldEnabled || composer.attachments.count >= ImageDownscaler.maxImages)
                TextField(L("conv_composer_hint"), text: Binding(get: { composer.draft }, set: { composer.setDraft($0) }), axis: .vertical)
                    .lineLimit(1...6)
                    .focused($focused)
                    .padding(.vertical, 12)
                    .disabled(!fieldEnabled)
                    .accessibilityIdentifier("S6.f.field")
                action
            }
            .padding(.trailing, 4)
            .background(Color(.secondarySystemBackground), in: RoundedRectangle(cornerRadius: 24))
            .overlay(RoundedRectangle(cornerRadius: 24).strokeBorder(focused ? DysonTheme.accent.opacity(0.6) : .clear, lineWidth: 1))
            note
            modelButton
        }
        .padding(.horizontal, 12)
        .padding(.top, 8)
        .padding(.bottom, 4)
        .background(.bar)
        .region("S6.f")
    }

    @ViewBuilder private var action: some View {
        if composer.showStop {
            Button { _ = composer.stop() } label: {
                Image(systemName: "xmark")
                    .font(.body.weight(.semibold))
                    .frame(width: 36, height: 36)
                    .overlay(Circle().strokeBorder(Color.secondary, lineWidth: 1))
                    .frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(!sendEnabled)
            .accessibilityLabel(L("conv_stop"))
            .accessibilityIdentifier("S6.f.stop")
        } else {
            let active = sendEnabled && composer.canSend
            Button { _ = composer.send() } label: {
                Image(systemName: "arrow.up")
                    .font(.body.weight(.bold))
                    .foregroundStyle(!active ? Color.secondary : composer.sendIsPrimary ? .white : DysonTheme.accent)
                    .frame(width: 36, height: 36)
                    .background(
                        Circle().fill(!active ? Color(.tertiarySystemFill) : composer.sendIsPrimary ? DysonTheme.accent : DysonTheme.accent.opacity(0.2)))
                    .frame(width: 44, height: 44)
                    .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .disabled(!active)
            .accessibilityLabel(L("conv_send"))
            .accessibilityIdentifier("S6.f.send")
        }
    }

    @ViewBuilder private var note: some View {
        if composer.sendError {
            Text(L("conv_send_failed")).font(.caption).foregroundStyle(.red).padding(.horizontal, 12)
        } else if composer.stopError {
            // Stop failed: the shared server-error copy (no dedicated key); the next send or Stop clears it.
            Text(L("common_server_error")).font(.caption).foregroundStyle(.red).padding(.horizontal, 12)
                .accessibilityIdentifier("S6.f.stopError")
        } else if composer.attachError {
            Text(L("conv_attach_failed")).font(.caption).foregroundStyle(.red).padding(.horizontal, 12)
        } else if composer.showCharCount {
            Text(composer.charCountText)
                .font(.caption.monospacedDigit())
                .foregroundStyle(.secondary)
                .frame(maxWidth: .infinity, alignment: .trailing)
                .padding(.horizontal, 12)
        }
    }

    @ViewBuilder private var modelButton: some View {
        if picker.supported, let label = picker.buttonLabel {
            Button { picker.open() } label: {
                HStack(spacing: 4) {
                    Text(label).lineLimit(1)
                    Image(systemName: "chevron.down").font(.caption2.weight(.semibold))
                }
                .font(.caption.weight(.medium))
                .foregroundStyle(.secondary)
                .frame(minHeight: 32)
                .contentShape(Rectangle())
            }
            .buttonStyle(.plain)
            .padding(.leading, 48)
            .disabled(!sendEnabled)
            .accessibilityLabel(label)
            .accessibilityHint(L("model_sheet_title"))
            .accessibilityIdentifier("S6.f.model")
        }
    }
}
