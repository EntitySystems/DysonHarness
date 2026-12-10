import SwiftUI

/// The ink of a cue (LAYOUT S10.c1): running accent, done green, failed red, blocked orange, the rest dim. Never the only signal:
/// the badge shape and the status word carry it too.
func agentCueColor(_ cue: AgentCue) -> Color {
    switch cue {
    case .running: DysonTheme.accent
    case .completed: .green
    case .failed: .red
    case .blocked: .orange
    case .stopped, .interrupted, .unknown: .secondary
    }
}

/// F57 status badge: spinning ring (static under Reduce Motion), check, cross, pause, square, broken ring or a dot.
struct AgentStatusBadge: View {
    let cue: AgentCue
    var size: CGFloat = 16
    var body: some View {
        Group {
            switch cue {
            case .running: SpinningRing()
            case .completed: Image(systemName: "checkmark.circle.fill").resizable()
            case .failed: Image(systemName: "xmark.circle.fill").resizable()
            case .blocked: Image(systemName: "pause.circle.fill").resizable()
            case .stopped: Image(systemName: "stop.circle.fill").resizable()
            case .interrupted: Image(systemName: "circle.dashed").resizable()
            case .unknown: Image(systemName: "circle.fill").resizable().padding(size * 0.3)
            }
        }
        .foregroundStyle(agentCueColor(cue))
        .frame(width: size, height: size)
        .accessibilityHidden(true)
        .accessibilityIdentifier("S10.c.badge.\(cue)")
    }
}

/// Own view so its spin state starts fresh each time a badge turns running again; static under Reduce Motion (also when it
/// changes while shown).
private struct SpinningRing: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var spin = false

    var body: some View {
        Circle()
            .trim(from: 0, to: 0.75)
            .stroke(DysonTheme.accent, style: StrokeStyle(lineWidth: 2, lineCap: .round))
            .rotationEffect(.degrees(spin && !reduceMotion ? 360 : 0))
            .animation(reduceMotion ? nil : .linear(duration: 1).repeatForever(autoreverses: false), value: spin)
            .padding(2)
            .onAppear { spin = true }
    }
}

/// S10.c1: mode tile with the badge, title + `#id` chip, "{mode} · {status}" + todos, the activity (1 line, 3 when expanded with
/// the S10.c1.expand chevron) and the model footer. A tap opens the agent log; VoiceOver reads one combined label.
struct AgentCard: View {
    let agent: AgentNodeDto
    let expanded: Bool
    let onToggle: () -> Void
    let onOpen: () -> Void

    var body: some View {
        let cue = agent.cue
        let activity = agent.activity.flatMap { $0.isBlank ? nil : $0 }
        HStack(alignment: .top, spacing: 12) {
            ZStack(alignment: .bottomTrailing) {
                Image(systemName: Self.modeIcon(agent.agentMode))
                    .font(.title3)
                    .frame(width: 40, height: 40)
                    .background(Color(.tertiarySystemFill), in: RoundedRectangle(cornerRadius: 10))
                    .accessibilityHidden(true)
                AgentStatusBadge(cue: cue)
                    .background(Circle().fill(Color(.secondarySystemBackground)).padding(-2))
                    .offset(x: 4, y: 4)
            }
            VStack(alignment: .leading, spacing: 4) {
                HStack(alignment: .firstTextBaseline, spacing: 6) {
                    Text(agentDisplayTitle(title: agent.title, agentMode: agent.agentMode))
                        .font(.subheadline.weight(.semibold))
                        .lineLimit(2)
                    if agent.subagentId > 0 { IdChip(text: "#\(agent.subagentId)") }
                }
                HStack(spacing: 6) {
                    (Text(agentModeLabel(agent.agentMode) + " · ").foregroundStyle(.secondary)
                        + Text(agentStatusLabel(cue, rawStatus: agent.status)).foregroundStyle(agentCueColor(cue)))
                        .font(.caption)
                        .lineLimit(1)
                        .accessibilityIdentifier("S10.c1.meta")
                    if let done = agentTodoDone(done: agent.todoDone, total: agent.todoTotal), let total = agent.todoTotal {
                        Label(L("meta_agents_todos", String(done), String(total)), systemImage: "checklist")
                            .font(.caption2.weight(.medium))
                            .padding(.horizontal, 6)
                            .padding(.vertical, 2)
                            .background(Color(.tertiarySystemFill), in: Capsule())
                    }
                }
                if let activity {
                    Text(activity).font(.caption).foregroundStyle(.secondary).lineLimit(expanded ? 3 : 1)
                }
                if let m = agent.modelLabel, !m.isBlank {
                    Text(m).font(.caption2).foregroundStyle(.tertiary).lineLimit(1)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            if activity != nil {
                Button(action: onToggle) {
                    Image(systemName: expanded ? "chevron.up" : "chevron.down").font(.footnote).frame(width: 44, height: 44)
                }
                .buttonStyle(.plain)
                .foregroundStyle(.secondary)
                .accessibilityLabel(L("meta_agent_toggle_activity"))
                .accessibilityValue(L(expanded ? "meta_panel_state_open" : "meta_panel_state_closed"))
                .accessibilityIdentifier("S10.c1.expand")
            }
        }
        .padding(12)
        .contentShape(Rectangle())
        .onTapGesture(perform: onOpen)
        .accessibilityElement(children: .combine)
        .accessibilityLabel(agentAccessibleName(agent))
        .accessibilityAddTraits(.isButton)
        .accessibilityAction(.default, onOpen)
        .accessibilityAction(named: L("meta_agent_toggle_activity"), onToggle)
        .accessibilityIdentifier("S10.c1")
    }

    static func modeIcon(_ mode: String) -> String {
        let m = mode.lowercased()
        if m.contains("explore") { return "binoculars" }
        if m.contains("review") { return "checkmark.seal" }
        if m.contains("meta") { return "square.stack.3d.up" }
        return "paperplane"
    }
}

/// S10.c2: one nested agent, "{mode} · {status}[ · {activity}]", its model label only when it differs from the parent's.
struct AgentNestedRow: View {
    let agent: AgentNodeDto
    let parentModelLabel: String?
    let onOpen: () -> Void

    var body: some View {
        let cue = agent.cue
        let activity = agent.activity.flatMap { $0.isBlank ? nil : $0 }
        Button(action: onOpen) {
            HStack(alignment: .top, spacing: 10) {
                AgentStatusBadge(cue: cue, size: 14).padding(.top, 2)
                VStack(alignment: .leading, spacing: 2) {
                    HStack(spacing: 6) {
                        Text(agentDisplayTitle(title: agent.title, agentMode: agent.agentMode)).font(.footnote.weight(.medium)).lineLimit(1)
                        if agent.subagentId > 0 { IdChip(text: "#\(agent.subagentId)") }
                    }
                    (Text(agentModeLabel(agent.agentMode) + " · ").foregroundStyle(.secondary)
                        + Text(agentStatusLabel(cue, rawStatus: agent.status)).foregroundStyle(agentCueColor(cue))
                        + Text(activity.map { " · " + $0 } ?? "").foregroundStyle(.secondary))
                        .font(.caption)
                        .lineLimit(2)
                    if let m = agent.modelLabel, showNestedModelLabel(child: m, parent: parentModelLabel) {
                        Text(m).font(.caption2).foregroundStyle(.tertiary).lineLimit(1)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 8)
            .frame(minHeight: 44)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(agentAccessibleName(agent, parentModelLabel: parentModelLabel))
        .accessibilityAddTraits(.isButton)
        .accessibilityIdentifier("S10.c2.row")
    }
}

/// Small monospaced `#id` capsule (agent ids, F56 plan ids).
struct IdChip: View {
    let text: String

    var body: some View {
        Text(text)
            .font(.caption2.weight(.semibold).monospacedDigit())
            .monospaced()
            .padding(.horizontal, 6)
            .padding(.vertical, 1)
            .background(Color(.tertiarySystemFill), in: Capsule())
    }
}
