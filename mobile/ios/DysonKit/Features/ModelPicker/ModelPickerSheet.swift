import SwiftUI

/// S6.h: pick the session's model (radio rows) and effort (chips), then Apply. Apply needs a change and no apply in flight.
struct ModelPickerSheet: View {
    let picker: ModelPickerModel

    private var canApply: Bool {
        guard !picker.applying, let slug = picker.selectedSlug else { return false }
        return slug != picker.current?.slug || picker.selectedEffort != picker.current?.effort
    }

    var body: some View {
        NavigationStack {
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    if picker.loadFailed {
                        InlineErrorRow(message: L("common_server_error")) { Task { await picker.load() } }
                    }
                    VStack(spacing: 0) {
                        ForEach(picker.options, id: \.slug) { row($0) }
                    }
                    .region("S6.h.models")
                    if !picker.efforts.isEmpty { efforts }
                    if picker.error {
                        Text(L("model_apply_failed")).font(.footnote).foregroundStyle(.red).accessibilityIdentifier("S6.h.error")
                    }
                    HStack {
                        Spacer()
                        if picker.applying { ProgressView() }
                        Button(L("model_apply")) { Task { await picker.applySelection() } }
                            .buttonStyle(.borderedProminent)
                            .disabled(!canApply)
                            .accessibilityIdentifier("S6.h.apply")
                    }
                }
                .padding(16)
            }
            .navigationTitle(L("model_sheet_title"))
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .cancellationAction) { Button(L("common_cancel")) { picker.dismiss() } }
            }
        }
        .presentationDetents([.medium, .large])
        .region("S6.h")
    }

    private func row(_ o: ModelOptionDto) -> some View {
        let chosen = picker.selectedSlug == o.slug
        let parts = o.label.components(separatedBy: " · ")
        let name = parts.first?.trimmingCharacters(in: .whitespaces).nilIfBlank ?? o.slug
        let detail = parts.dropFirst().joined(separator: " · ")
        return Button { picker.select(o.slug) } label: {
            HStack(spacing: 12) {
                Image(systemName: chosen ? "largecircle.fill.circle" : "circle")
                    .foregroundStyle(chosen ? DysonTheme.accent : .secondary)
                    .accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 2) {
                    Text(name).foregroundStyle(.primary)
                    if !detail.isBlank { Text(detail).font(.caption).foregroundStyle(.secondary) }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(minHeight: 48)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .disabled(picker.applying)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(chosen ? [.isSelected, .isButton] : .isButton)
        .accessibilityIdentifier("S6.h.model")
    }

    private var efforts: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text(L("model_effort_title")).font(.headline).accessibilityAddTraits(.isHeader)
            ScrollView(.horizontal, showsIndicators: false) {
                HStack(spacing: 8) {
                    ForEach(picker.efforts, id: \.self) { e in
                        let chosen = picker.selectedEffort == e
                        Button { picker.selectEffort(e) } label: {
                            Text(e)
                                .font(.subheadline.weight(chosen ? .semibold : .regular))
                                .padding(.horizontal, 14)
                                .frame(minHeight: 36)
                                .foregroundStyle(chosen ? Color.white : Color.primary)
                                .background(chosen ? DysonTheme.accent : Color(.tertiarySystemFill), in: Capsule())
                                .frame(minHeight: 44)
                                .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .disabled(picker.applying)
                        .accessibilityAddTraits(chosen ? .isSelected : [])
                    }
                }
            }
        }
        .region("S6.h.efforts")
    }
}

private extension String {
    var nilIfBlank: String? { isBlank ? nil : self }
}
