namespace DysonHarness;

/// <summary>Persisted / runtime turn kind discriminator (mirrored for storage contracts).</summary>
public enum DysonAgentTurnKind
{
    Normal = 0,
    ExpandThoughtProcess = 1,
    TaskCompletionConfirm = 2,
    Continuation = 3,
    ReportSummary = 4,
    InitializeSession = 5,
    PlanResult = 6,
    BeginBuildPlan = 7,
    SubagentReportProcessing = 8,
    ShellExited = 9,
    RethinkToolUsage = 10,
    /// <summary>UI-only chrome (empty-state CTAs); omitted from provider transcripts.</summary>
    DisplayInfo = 11,
    /// <summary>
    /// Mode boundary: completed immediately, no inference. Included in provider transcripts
    /// as a short harness user message; modes encoded in <c>Instruction</c> (<c>From→To</c>).
    /// </summary>
    ModeSwitch = 12,
    /// <summary>
    /// Obsolete: the harness no longer creates these (the automatic Drop Context inject was removed).
    /// Kept so old rows still load and render.
    /// </summary>
    DropContext = 13,
    /// <summary>
    /// Root-only: incomplete todos remain after a substantive turn. Review pending work
    /// and update todo status accurately rather than declaring success.
    /// </summary>
    TaskEndReflect = 14,
    /// <summary>
    /// Root-only automatic code-review orchestration after ReportSummary. Starts exactly
    /// one Bug Review subagent (no modelSlug) and reports findings; does not auto-fix.
    /// </summary>
    BugReview = 15,
    /// <summary>
    /// Agent-authored full session summary. After completion the harness excludes every
    /// earlier turn from future provider transcripts and keeps this turn as the remaining context.
    /// </summary>
    FullSummarize = 16,
    /// <summary>
    /// UI-only chrome for forking a session git worktree. Starts incomplete so the UI can
    /// spin until git finishes; omitted from provider transcripts (like DisplayInfo, unlike ModeSwitch).
    /// </summary>
    WorktreeCreating = 17,
    /// <summary>
    /// Obsolete: the harness no longer creates these (the Meta Agent maintenance tick was removed).
    /// Kept so old rows still load and render.
    /// </summary>
    MetaMaintenance = 18,
    /// <summary>
    /// Child session ended a turn without SubmitSubagentReport; harness reminder to report or continue.
    /// </summary>
    ChildReportReminder = 19,
    /// <summary>
    /// Harness parent-event continuation; included in provider transcripts; not a user message.
    /// </summary>
    ParentEvent = 20,
    /// <summary>
    /// Root Meta Agent only: a user turn completed without a user-visible post. Harness reminder;
    /// included in provider transcripts; not a meta-chat bubble.
    /// </summary>
    PostMessageReminder = 21,
}

public static class DysonAgentTurnKindRules
{
    public static bool AllowsEnqueue(DysonAgentTurnKind kind) =>
        kind != DysonAgentTurnKind.TaskEndReflect;
}
