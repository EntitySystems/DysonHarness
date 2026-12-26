namespace DysonHarness;

/// <summary>Visual/semantic state of an agent card. One cue per card, shared by every host.</summary>
public enum DysonAgentCue { Running, Completed, Failed, Blocked, Stopped, Interrupted, Unknown }

/// <summary>Pure text/cue rules for the shared Meta agents list (desktop local + remote). No UI types.</summary>
public static class DysonAgentCardText
{
    /// <summary>Running when <paramref name="isRunning"/>, else the <see cref="DysonSessionStatus"/> name (case-insensitive); anything else is Unknown.</summary>
    public static DysonAgentCue Cue(string? status, bool isRunning)
    {
        if (isRunning)
            return DysonAgentCue.Running;
        return status?.Trim().ToLowerInvariant() switch
        {
            "active" => DysonAgentCue.Running,
            "completed" => DysonAgentCue.Completed,
            "failed" => DysonAgentCue.Failed,
            "blocked" => DysonAgentCue.Blocked,
            "stopped" => DysonAgentCue.Stopped,
            "interrupted" => DysonAgentCue.Interrupted,
            _ => DysonAgentCue.Unknown,
        };
    }

    /// <summary>Same as the string overload for a typed status.</summary>
    public static DysonAgentCue Cue(DysonSessionStatus status, bool isRunning) =>
        Cue(status.ToString(), isRunning);

    /// <summary>Lowercase token for a <c>data-cue</c> attribute.</summary>
    public static string CueToken(DysonAgentCue cue) =>
        cue switch
        {
            DysonAgentCue.Running => "running",
            DysonAgentCue.Completed => "completed",
            DysonAgentCue.Failed => "failed",
            DysonAgentCue.Blocked => "blocked",
            DysonAgentCue.Stopped => "stopped",
            DysonAgentCue.Interrupted => "interrupted",
            _ => "unknown",
        };

    /// <summary>User-facing word; the UI never shows "Active". Unknown shows the trimmed raw status, or "Unknown".</summary>
    public static string StatusLabel(DysonAgentCue cue, string? rawStatus = null) =>
        cue switch
        {
            DysonAgentCue.Running => "Running",
            DysonAgentCue.Completed => "Done",
            DysonAgentCue.Failed => "Failed",
            DysonAgentCue.Blocked => "Blocked",
            DysonAgentCue.Stopped => "Stopped",
            DysonAgentCue.Interrupted => "Interrupted",
            _ => string.IsNullOrWhiteSpace(rawStatus) ? "Unknown" : rawStatus.Trim(),
        };

    /// <summary>Friendly mode name ("Meta Agent Drone"); PascalCase raw values are split into words; blank is "Agent".</summary>
    public static string ModeLabel(string? agentMode)
    {
        var raw = agentMode?.Trim();
        if (string.IsNullOrEmpty(raw))
            return "Agent";

        var sb = new System.Text.StringBuilder(raw.Length + 4);
        for (var i = 0; i < raw.Length; i++)
        {
            if (i > 0 && char.IsUpper(raw[i]) && (char.IsLower(raw[i - 1]) || char.IsDigit(raw[i - 1])))
                sb.Append(' ');
            sb.Append(raw[i]);
        }

        return sb.ToString();
    }

    /// <summary>Trimmed title, else the mode label.</summary>
    public static string DisplayTitle(string? title, string? agentMode) =>
        string.IsNullOrWhiteSpace(title) ? ModeLabel(agentMode) : title.Trim();

    /// <summary>"2/5", or null when there is no total.</summary>
    public static string? TodoShort(int? done, int? total) =>
        total is > 0 ? $"{Math.Clamp(done ?? 0, 0, total.Value)}/{total}" : null;

    /// <summary>"2 of 5 tasks complete", or null when there is no total.</summary>
    public static string? TodoAccessible(int? done, int? total) =>
        total is > 0 ? $"{Math.Clamp(done ?? 0, 0, total.Value)} of {total} tasks complete" : null;

    /// <summary>"{Mode} · {Status}"; the UI renders the todo chip separately.</summary>
    public static string MetaLine(AgentNodeDto agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var cue = Cue(agent.Status, agent.IsRunning);
        return $"{ModeLabel(agent.AgentMode)} · {StatusLabel(cue, agent.Status)}";
    }

    /// <summary>
    /// Comma-joined screen-reader name: title with #id, mode, status, todos, activity, and the model label when it
    /// differs from <paramref name="parentModelLabel"/> (null parent = always when present).
    /// </summary>
    public static string AccessibleName(AgentNodeDto agent, string? parentModelLabel = null)
    {
        ArgumentNullException.ThrowIfNull(agent);
        var cue = Cue(agent.Status, agent.IsRunning);
        var title = DisplayTitle(agent.Title, agent.AgentMode);
        var parts = new List<string>(6)
        {
            agent.SubagentId > 0 ? $"{title} #{agent.SubagentId}" : title,
            ModeLabel(agent.AgentMode),
            StatusLabel(cue, agent.Status),
        };

        if (TodoAccessible(agent.TodoDone, agent.TodoTotal) is { } todos)
            parts.Add(todos);
        if (!string.IsNullOrWhiteSpace(agent.Activity))
            parts.Add(agent.Activity.Trim());
        if (ShowNestedModelLabel(agent.ModelLabel, parentModelLabel))
            parts.Add(agent.ModelLabel!.Trim());

        return string.Join(", ", parts);
    }

    /// <summary>Nested row secondary text: trimmed activity, else null while running, else the status word.</summary>
    public static string? NestedStatusText(string? activity, DysonAgentCue cue, string? rawStatus = null)
    {
        if (!string.IsNullOrWhiteSpace(activity))
            return activity.Trim();
        return cue == DysonAgentCue.Running ? null : StatusLabel(cue, rawStatus);
    }

    /// <summary>True when the child label is non-blank and not the parent's (ordinal).</summary>
    public static bool ShowNestedModelLabel(string? childLabel, string? parentLabel) =>
        !string.IsNullOrWhiteSpace(childLabel)
        && !string.Equals(childLabel, parentLabel, StringComparison.Ordinal);

    /// <summary>"Cancel execution" can act only on a running agent.</summary>
    public static bool CanCancel(DysonAgentCue cue) => cue == DysonAgentCue.Running;
}
