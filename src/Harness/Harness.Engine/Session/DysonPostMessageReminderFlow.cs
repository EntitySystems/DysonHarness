using System.Diagnostics.CodeAnalysis;

namespace DysonHarness;

/// <summary>
/// Root Meta Agent only: the user sees just what the model posts, never its assistant text. When a
/// logical user turn completes normally without a successful post, queue one
/// <see cref="DysonAgentTurnKind.PostMessageReminder"/> turn. Pure decision over turn history, so the
/// once-per-user-turn rule needs no counter or column and survives a restart.
/// </summary>
public static class DysonPostMessageReminderFlow
{
    public const string Instruction = """
        Your turn ended without a posted message. The user sees only what you post with PostConversationMessage, PostUserQuestion, or RenderA2ui. Your assistant text is never shown in the meta conversation, so the reply you just wrote did not reach them.

        If the user needs to see a response to their last message (an answer, a result, a status, or a question), post it now in your own words. Do not redo the work and do not dispatch again; post what you already know. A MessageVoiceModeSidecar message is spoken only and does not appear in the chat; do not send it again.

        If no response is needed, end this turn without posting anything. Do not mention this reminder.
        """;

    /// <summary>Tools whose successful call puts a bubble in the meta chat (the secure-data card is one too).</summary>
    public static readonly IReadOnlySet<string> PostToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "PostConversationMessage",
        "PostUserQuestion",
        "RenderA2ui",
        "ActualizeA2UISurface",
        "RequestSecureData",
    };

    /// <summary>
    /// True when <paramref name="session"/>'s last logical user turn ended normally with no successful
    /// post and no reminder has answered it yet. <paramref name="hasQueuedFollowUp"/>: a host or runtime
    /// prompt is already queued, so the logical turn is not over.
    /// </summary>
    public static bool TryCreate(
        DysonAgentSession session,
        bool hasQueuedFollowUp,
        [NotNullWhen(true)] out DysonAgentTurn? reminder)
    {
        ArgumentNullException.ThrowIfNull(session);
        reminder = null;

        if (session.Parent is not null
            || !DysonSessionPolicy.IsMetaAgent(session.Mode)
            || session.IsVoiceSidecar
            || session.IsTerminal
            || session.Status != DysonSessionStatus.Active
            || session.InFlightPromptTurn is not null
            || session.IsSummaryInFlight
            || session.HasPendingTurn
            || hasQueuedFollowUp
            || !NeedsReminder(session.Turns))
        {
            return false;
        }

        reminder = CreateTurn();
        return true;
    }

    public static DysonAgentTurn CreateTurn() =>
        new()
        {
            Kind = DysonAgentTurnKind.PostMessageReminder,
            Instruction = Instruction,
            StartedUtc = DateTime.UtcNow,
        };

    private static bool NeedsReminder(IReadOnlyList<DysonAgentTurn> turns)
    {
        for (var i = turns.Count - 1; i >= 0; i--)
        {
            var turn = turns[i];
            if (turn.Kind is DysonAgentTurnKind.DisplayInfo
                or DysonAgentTurnKind.ModeSwitch
                or DysonAgentTurnKind.WorktreeCreating
                or DysonAgentTurnKind.PlanResult)
            {
                continue;
            }

            // Loop guard: a reminder answers its user turn once, whatever it did.
            if (turn.Kind == DysonAgentTurnKind.PostMessageReminder)
                return false;

            // Every turn of the logical user turn must have ended normally (not cut off, not
            // soft-paused): an end-of-turn compaction puts FullSummarize/Continuation after a paused turn.
            if (turn.InterruptionReason is not null
                || turn.AgentTitle == OpenAiCompatibleAgentSession.ToolRoundsPausedTitle)
            {
                return false;
            }

            if (HasVisiblePost(turn))
                return false;

            // A user comment typed into any running turn makes that turn a user turn.
            if (HasUserComment(turn))
                return true;

            switch (turn.Kind)
            {
                case DysonAgentTurnKind.InitializeSession:
                    return true;
                case DysonAgentTurnKind.FullSummarize:
                case DysonAgentTurnKind.ExpandThoughtProcess:
                    continue;
                case DysonAgentTurnKind.Continuation when DysonCompactionFlow.IsCompactionContinuation(turn):
                    continue;
                case DysonAgentTurnKind.Normal:
                    if (DysonInjectedUserComments.IsPipelineText(turn.Instruction))
                        return false;
                    if (turn.FromStartNewTurn || DysonQueuedTurnAfterSummary.IsHarnessFollowUp(turn.Instruction))
                        continue;
                    return true;
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool HasVisiblePost(DysonAgentTurn turn)
    {
        foreach (var call in turn.SnapshotTrackedToolCalls())
        {
            if (call.Status == DysonToolCallStatus.Completed
                && call.Result?.IsError != true
                && PostToolNames.Contains(call.Call.ToolName)
                && !DysonMetaHud.IsHudCall(call.Call))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUserComment(DysonAgentTurn turn)
    {
        foreach (var segment in turn.ReasoningLog)
        {
            if (segment.Kind == DysonReasoningSegmentKind.UserComment
                && !string.IsNullOrWhiteSpace(segment.Text)
                && segment.Marker is null or DysonInjectedUserComments.SidecarMarker)
            {
                return true;
            }
        }

        return false;
    }
}
