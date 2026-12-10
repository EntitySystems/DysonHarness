import SwiftUI

/// S10.d: the active plans (server order), then a collapsed "Archived (N)" section. A row tap opens the S10.f sheet.
struct PlansTab: View {
    let panel: MetaPanelModel
    let plans: [PlanDto]
    @State private var showArchived = false

    var body: some View {
        let split = splitPlans(plans)
        List {
            Section {
                ForEach(split.active) { row($0) }
            }
            if !split.archived.isEmpty {
                Section {
                    DisclosureGroup(isExpanded: $showArchived) {
                        ForEach(split.archived) { row($0) }
                    } label: {
                        Text(L("meta_plans_archived", String(split.archived.count))).font(.subheadline.weight(.medium))
                    }
                    .accessibilityIdentifier("S10.d.archived")
                }
            }
        }
        .listStyle(.insetGrouped)
        .region("S10.d")
    }

    private func row(_ p: PlanDto) -> some View {
        Button { panel.openPlan(p) } label: {
            HStack(alignment: .top, spacing: 12) {
                PlanStatusGlyph(status: p.status).frame(width: 20).padding(.top, 2)
                VStack(alignment: .leading, spacing: 4) {
                    Text(p.title.isBlank ? L("meta_plans_untitled") : p.title).font(.subheadline.weight(.medium)).lineLimit(2)
                    HStack(spacing: 6) {
                        PlanIdPill(id: p.id)
                        Text([planStatusLabel(p.status), relativeTime(p.updatedUtc)].compactMap { $0 }.joined(separator: " · "))
                            .font(.caption)
                            .foregroundStyle(.secondary)
                            .lineLimit(1)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .combine)
        .accessibilityAddTraits(.isButton)
        .accessibilityIdentifier("S10.d.row")
    }
}

/// F56: the plan's `#id` as a monospaced capsule; VoiceOver reads "Plan N".
struct PlanIdPill: View {
    let id: Int

    var body: some View {
        IdChip(text: "#\(id)")
            .accessibilityLabel(L("meta_plan_id", String(id)))
            .accessibilityIdentifier("S10.plan.id")
    }
}

/// LAYOUT S10.d: Building spinner, Completed check, Stale warning, Draft (and anything else) a dot. The status word sits beside it.
struct PlanStatusGlyph: View {
    let status: String

    var body: some View {
        Group {
            switch status.lowercased() {
            case "building": ProgressView().controlSize(.small)
            case "completed": Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
            case "stale": Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(.orange)
            default: Image(systemName: "circle.fill").font(.system(size: 8)).foregroundStyle(.secondary)
            }
        }
        .accessibilityHidden(true)
    }
}
