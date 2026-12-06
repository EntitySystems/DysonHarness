namespace DysonHarness;

public static class DysonAgentModes
{
    public const string Ask = "Ask";
    public const string Plan = "Plan";
    public const string Work = "Work";
    public const string Explore = "Explore";
    public const string Drone = "Drone";
    public const string SecurityReview = "Security Review";
    public const string BugReview = "Bug Review";
    public const string MetaAgent = DysonSessionPolicy.MetaAgentMode;
    public const string MetaAgentDrone = "Meta Agent Drone";
    /// <summary>Harness-created only. Not in <see cref="BuiltIns"/> or <see cref="ComposerSelectable"/>.</summary>
    public const string VoiceSidecar = DysonSessionPolicy.VoiceSidecarMode;
    /// <summary>Category label; lookup uses Config.CustomAgents keys, not this literal.</summary>
    public const string Custom = "Custom";

    /// <summary>All built-in modes (Settings tool policy, StartSubagent, ApplyAgentMode).</summary>
    public static IReadOnlyList<string> BuiltIns { get; } =
    [
        Ask,
        Plan,
        Work,
        Explore,
        Drone,
        SecurityReview,
        BugReview,
        MetaAgent,
        MetaAgentDrone,
    ];

    /// <summary>
    /// Modes shown in the composer AgentModePicker. Explore/Drone/Meta Agent Drone are spawn-only;
    /// Meta Agent is page-launched.
    /// </summary>
    public static IReadOnlyList<string> ComposerSelectable { get; } =
    [
        Ask,
        Plan,
        Work,
        SecurityReview,
        BugReview,
    ];

    /// <summary>
    /// Mode for an ordinary "New session". Page-launched / spawn-only / harness modes (Meta Agent,
    /// Meta Agent Drone, Voice sidecar, Explore, Drone) and blank fall back to <see cref="Work"/>;
    /// composer modes and custom-agent keys pass through. Only the Meta Agent page opens a Meta root.
    /// </summary>
    public static string ForNewRootSession(string? mode)
    {
        var trimmed = mode?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || DysonSessionPolicy.IsMetaAgent(trimmed)
            || DysonSessionPolicy.IsVoiceSidecar(trimmed)
            || string.Equals(trimmed, MetaAgentDrone, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Explore, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, Drone, StringComparison.OrdinalIgnoreCase))
        {
            return Work;
        }

        return trimmed;
    }
}
