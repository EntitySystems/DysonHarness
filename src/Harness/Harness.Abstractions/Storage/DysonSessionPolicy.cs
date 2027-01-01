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

    public const string MetaModeLockedMessage = "A Meta Agent session's agent mode cannot be changed.";

    public const string MetaModePageOnlyMessage =
        "Meta Agent mode is opened from the Meta Agent page only; an existing session cannot switch into it.";

    /// <summary>
    /// Mid-session agent mode change policy. The same mode is always allowed (no-op). A Meta Agent session never
    /// leaves Meta Agent, and no other session switches into it (Meta roots are created by the Meta Agent page only).
    /// </summary>
    public static VoidResult<string> ValidateAgentModeChange(string? fromMode, string? toMode)
    {
        var from = fromMode?.Trim();
        var to = toMode?.Trim();
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            return VoidResult<string>.Success;
        if (IsMetaAgent(from))
            return VoidResult<string>.AsError(MetaModeLockedMessage);
        if (IsMetaAgent(to))
            return VoidResult<string>.AsError(MetaModePageOnlyMessage);
        return VoidResult<string>.Success;
    }

    public const string VoiceSidecarMode = "Voice Mode Meta Sidecar";

    public static bool IsVoiceSidecar(string? agentMode) =>
        string.Equals(agentMode, VoiceSidecarMode, StringComparison.OrdinalIgnoreCase);
}
