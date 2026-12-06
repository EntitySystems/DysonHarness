namespace DysonHarness;

/// <summary>
/// Session rules shared by LocalDb and Engine. LocalDb does not reference Engine.
/// </summary>
public static class DysonSessionPolicy
{
    public const string MetaAgentMode = "Meta Agent";

    public const string CannotDeleteMessage = "Meta Agent sessions cannot be deleted.";

    /// <summary>
    /// Storage refusal for a NEW root Meta Agent row when the subject already has one in the work directory.
    /// Existing duplicate rows are never touched.
    /// </summary>
    public const string MetaRootExistsMessage = "A Meta Agent session already exists for this work directory.";

    public static bool IsMetaAgent(string? agentMode) =>
        string.Equals(agentMode, MetaAgentMode, StringComparison.OrdinalIgnoreCase);

    public const string VoiceSidecarMode = "Voice Mode Meta Sidecar";

    public static bool IsVoiceSidecar(string? agentMode) =>
        string.Equals(agentMode, VoiceSidecarMode, StringComparison.OrdinalIgnoreCase);
}
