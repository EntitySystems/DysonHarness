using System.Globalization;

namespace DysonHarness;

/// <summary>
/// Live context compaction: one inline <see cref="DysonAgentTurnKind.FullSummarize"/> turn that replaces the
/// history. Runs after a turn paused mid-work at a safe point (then queues a resuming
/// <see cref="DysonAgentTurnKind.Continuation"/>), after any turn that ended over the limit (no Continuation),
/// and before a prompt when an earlier trip is still pending (DB marker).
/// <see cref="DysonFullSummarizeFlow.ApplyAfterCompletion"/> excludes earlier turns, and a successful
/// summary then drops queued harness follow-ups (<see cref="DysonQueuedTurnAfterSummary"/>).
/// </summary>
public static class DysonCompactionFlow
{
    public const string PausedNote = """
        # Paused for context compaction

        Context passed the session limit mid-task. The harness is summarizing the session and will resume this task in a new turn.
        """;

    /// <summary>Live-context percentage of the effective limit that queues the one-shot harness notice.</summary>
    public const int ContextWarningPercent = 80;

    /// <summary>Marker line of the 80% notice (<see cref="DysonReasoningSegmentKind.HarnessNotice"/>).</summary>
    public const string ContextWarningMarker = "[Harness notice]";

    /// <summary>Notice text; the limit uses invariant <c>N0</c> so it reads the same on every OS locale.</summary>
    public static string FormatContextWarning(int limit) =>
        $"{ContextWarningPercent}% of {limit.ToString("N0", CultureInfo.InvariantCulture)} tokens context limit, compaction will likely occur soon";

    /// <summary>The paused-task prefix shared by both summary instructions. Ends with a blank line.</summary>
    private const string SummaryInstructionPrefix = """
        Context compaction: the session passed its context limit, so the harness paused the previous turn mid-work. That task is unfinished. Your summary is the only context the resumed task will have.

        Also capture, under ## Status and ## Next:
        - The interrupted task's goal and how far it got.
        - Open tool state: running shells, subagents, pending waits, partially applied edits.
        - Files touched (created, edited, deleted) and their current state.
        - The exact next steps to resume.

        """;

    public const string SummaryInstruction = SummaryInstructionPrefix + DysonFullSummarizeFlow.Instruction;
    public const string ContinuationInstruction =
        "Resume the interrupted task from the summary above. Re-read any file you need before editing it.";

    /// <summary>Summarizer reason when the inline summary request is rejected for context length.</summary>
    public const string FallbackSummaryReason =
        "Context compaction. The session passed its context limit mid-task and this summary replaces the whole history. Capture the goal, progress, open tool state, files touched, and next steps.";

    /// <summary>
    /// Sidecar variant of <see cref="FallbackSummaryReason"/>. Names the 5,000-token target from
    /// <see cref="DysonFullSummarizeFlow.SidecarInstruction"/>.
    /// </summary>
    public const string SidecarFallbackSummaryReason =
        "Context compaction. The voice sidecar passed its context limit and this summary replaces the whole history. Keep it under 5,000 tokens. Capture the user's name and preferences, the open requests, and the last answer relayed.";

    /// <summary>
    /// Whether <paramref name="turn"/> may trip compaction: never for Explore, a FullSummarize turn, or a turn
    /// whose <see cref="DysonAgentTurn.CanTriggerSummarize"/> is false (it started a SubmitSubagentReport call,
    /// or it is a <see cref="DysonAgentTurnKind.RethinkToolUsage"/> turn).
    /// The Continuation queued by a previous compaction may trip only after it completed a tool round,
    /// so a summary that is itself over the limit is sent instead of looping compact, continue, compact
    /// with no progress.
    /// </summary>
    public static bool CanCompact(DysonAgentSession session, DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(turn);

        // The sidecar mode is named so a later edit cannot silently exclude it.
        var sidecar = DysonSessionPolicy.IsVoiceSidecar(session.Mode);
        return (sidecar || !string.Equals(session.Mode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
               && turn.Kind != DysonAgentTurnKind.FullSummarize
               && turn.CanTriggerSummarize
               && (!IsCompactionContinuation(turn) || turn.ToolRoundCallCounts.Count > 0);
    }

    /// <summary>
    /// Prefix match: <see cref="CreateFreshContinuationTurn"/> may append a todo block after
    /// <see cref="ContinuationInstruction"/>.
    /// </summary>
    public static bool IsCompactionContinuation(DysonAgentTurn turn) =>
        turn.Kind == DysonAgentTurnKind.Continuation
        && turn.Instruction?.StartsWith(ContinuationInstruction, StringComparison.Ordinal) == true;

    /// <summary>
    /// The summary turn. The sidecar mode uses <see cref="DysonFullSummarizeFlow.SidecarInstruction"/>
    /// (5,000-token target) prefixed by the same paused-task line as <see cref="SummaryInstruction"/>.
    /// </summary>
    public static DysonAgentTurn CreateSummaryTurn(string agentMode) =>
        new()
        {
            Kind = DysonAgentTurnKind.FullSummarize,
            Instruction = SummaryInstructionPrefix
                + (DysonSessionPolicy.IsVoiceSidecar(agentMode)
                    ? DysonFullSummarizeFlow.SidecarInstruction
                    : DysonFullSummarizeFlow.Instruction),
            StartedUtc = DateTime.UtcNow,
        };

    public static DysonAgentTurn CreateContinuationTurn() =>
        new()
        {
            Kind = DysonAgentTurnKind.Continuation,
            Instruction = ContinuationInstruction,
            StartedUtc = DateTime.UtcNow,
        };

    /// <summary>
    /// The one continuation a successful summary re-queues. <see cref="DysonAgentTurn.AfterSummaryResume"/>
    /// lets the same clear keep it while dropping every older resume. Appends
    /// <see cref="FormatTodosForResume"/> for every session except the root Meta Agent.
    /// </summary>
    public static DysonAgentTurn CreateFreshContinuationTurn(DysonAgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        // The root Meta Agent's list is a dispatch ledger it reads with ListTodos; it gets no block.
        var todos = DysonSessionPolicy.IsMetaAgent(session.Mode) ? "" : FormatTodosForResume(session.Todos);
        return new()
        {
            Kind = DysonAgentTurnKind.Continuation,
            Instruction = todos.Length == 0 ? ContinuationInstruction : ContinuationInstruction + "\n\n" + todos,
            StartedUtc = DateTime.UtcNow,
            AfterSummaryResume = true,
        };
    }

    /// <summary>Done items shown in <see cref="FormatTodosForResume"/> (most recently updated).</summary>
    public const int MaxDoneTodosInResume = 5;

    private const int MaxTodoTextChars = 200;

    /// <summary>
    /// Plain-English todo block for a post-compaction resume: In progress, Pending, then the
    /// <see cref="MaxDoneTodosInResume"/> most recently updated Done items, each in Sequence order.
    /// Empty string when there are no todos.
    /// </summary>
    public static string FormatTodosForResume(IReadOnlyList<DysonSessionTodo> todos)
    {
        ArgumentNullException.ThrowIfNull(todos);
        if (todos.Count == 0)
            return "";

        var ordered = todos.OrderBy(t => t.Sequence).ToList();
        var done = ordered.Where(t => t.Status == DysonSessionTodoStatus.Complete).ToList();
        var shownDone = done.Count <= MaxDoneTodosInResume
            ? done
            : done.OrderByDescending(t => t.UpdatedUtc).Take(MaxDoneTodosInResume).OrderBy(t => t.Sequence).ToList();

        var lines = new List<string> { "Your todo list when this resume was queued:" };
        AppendTodoGroup(lines, "In progress:", ordered.Where(t => t.Status == DysonSessionTodoStatus.Ongoing));
        AppendTodoGroup(
            lines,
            "Pending:",
            ordered.Where(t => t.Status is not (DysonSessionTodoStatus.Ongoing or DysonSessionTodoStatus.Complete)));
        AppendTodoGroup(
            lines,
            shownDone.Count < done.Count ? $"Done ({MaxDoneTodosInResume} most recent of {done.Count}):" : "Done:",
            shownDone);
        return string.Join("\n", lines);
    }

    private static void AppendTodoGroup(List<string> lines, string heading, IEnumerable<DysonSessionTodo> items)
    {
        var start = lines.Count;
        foreach (var todo in items)
        {
            var comment = ClipTodoText(todo.Comments.Count == 0 ? "" : todo.Comments[^1]);
            lines.Add($"- [{ClipTodoText(todo.TaskCode)}] {ClipTodoText(todo.DisplayName)}"
                      + (comment.Length == 0 ? "" : " — " + comment));
        }

        if (lines.Count > start)
            lines.Insert(start, heading);
    }

    /// <summary>One line, trimmed, at most <see cref="MaxTodoTextChars"/> chars (ending in … when clipped).</summary>
    private static string ClipTodoText(string? text)
    {
        var flat = (text ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= MaxTodoTextChars ? flat : flat[..(MaxTodoTextChars - 1)].TrimEnd() + "…";
    }

    public const string FailedTitle = "Context compaction failed";

    /// <summary>
    /// Runs the summary turn through <paramref name="runSummaryTurn"/> (provider-specific, tools not executed),
    /// excludes earlier turns, and clears the pending marker.
    /// <paramref name="endedTurn"/> is the turn that just finalized (null: before a prompt, for a trip that was
    /// not compacted yet). <paramref name="resume"/> is only for a turn paused mid-work with <see cref="PausedNote"/>.
    /// On success, queued harness follow-ups are dropped and one fresh Continuation is queued when anything was
    /// dropped or the turn was paused; parent injections, user prompts, and external events stay. On a failed
    /// summary nothing is excluded or queued, the summary turn is closed out of context, and the marker stays
    /// so the next prompt or activate retries.
    /// Single-flight per session: a caller that arrives while a summary is running (a concurrent paused or
    /// over-limit turn, or a pre-prompt trip) attaches to it, logs <c>summary already in flight</c>, and gets
    /// the owner's result. It creates no summary turn and queues no Continuation; the owner queues one,
    /// resuming when the owner or any attached caller was paused.
    /// </summary>
    public static async Task<VoidResult<string>> RunAsync(
        DysonAgentSession session,
        DysonAgentTurn? endedTurn,
        bool resume,
        Func<DysonAgentTurn, CancellationToken, Task<VoidResult<string>>> runSummaryTurn,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(runSummaryTurn);

        var running = session.BeginOrAttachSummary(endedTurn, resume, out var owner);
        if (running is not null)
        {
            session.AppendLog(
                $"compaction: summary already in flight, turn {(endedTurn is null ? "(pre-prompt)" : endedTurn.Id.ToString("N")[..8])} attached");
            return await running.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        VoidResult<string>? result = null;
        try
        {
            result = await RunOwnedAsync(session, endedTurn, resume, owner!, runSummaryTurn, cancellationToken)
                .ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            // The owner keeps its behaviour (a cancel rethrows); attached callers get a failed result.
            result = VoidResult<string>.AsError(
                $"{FailedTitle}: {ex.Message} Compaction stays pending and runs again before the next request.",
                ex);
            throw;
        }
        finally
        {
            session.EndSummary(owner!, succeeded: false);
            owner!.TrySetResult(result!);
        }
    }

    private static async Task<VoidResult<string>> RunOwnedAsync(
        DysonAgentSession session,
        DysonAgentTurn? endedTurn,
        bool resume,
        TaskCompletionSource<VoidResult<string>> owner,
        Func<DysonAgentTurn, CancellationToken, Task<VoidResult<string>>> runSummaryTurn,
        CancellationToken cancellationToken)
    {
        session.AppendLog(endedTurn is null
            ? "compaction: summarizing a pending trip before this prompt"
            : $"compaction: summarizing after turn {endedTurn.Id.ToString("N")[..8]} {(resume ? "paused" : "ended")}");
        var summary = CreateSummaryTurn(session.Mode);
        VoidResult<string> ran;
        try
        {
            ran = await runSummaryTurn(summary, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CloseFailedSummary(session, summary, "cancelled");
            throw;
        }

        if (ran.IsError)
        {
            CloseFailedSummary(session, summary, ran.Error);
            return new VoidResult<string>(
                $"{FailedTitle}: {ran.Error} Compaction stays pending and runs again before the next request.");
        }

        // Root hosts apply (and persist) after the prompt returns with FullSummarize last. Children
        // (KickOffChildPrompt has no host apply step) and a pre-prompt summary (not last) apply here
        // and persist through the hosts' TurnUpdated upsert.
        var appliedInline = session.Parent is not null || endedTurn is null;
        if (appliedInline)
        {
            foreach (var dropped in DysonFullSummarizeFlow.ApplyAfterCompletion(session, summary))
                session.RaiseTurnUpdated(dropped);
            session.RaiseTurnUpdated(summary);
        }

        // Clears the marker, ends single-flight, and reads the merged resume flag: an attached paused turn
        // resumes through this one continuation. A caller arriving after this starts its own summary.
        resume = session.EndSummary(owner, succeeded: true) || resume;
        // The fresh continuation is queued here for every session: it is what a paused turn resumes
        // with, and a root host drains it into the FIFO afterwards. The queue clear itself stays on the
        // apply path (children and a pre-prompt summary here; a root after the prompt returns), so a
        // failed summary, which returns above, never clears anything.
        if (resume || appliedInline)
            QueueFreshContinuationIfNeeded(session, resume);

        return VoidResult<string>.Success;
    }

    /// <summary>
    /// After a successful summary: drop queued harness follow-ups, then queue one fresh Continuation
    /// when anything was dropped or the turn was paused mid-work. The old compaction Continuation is
    /// not kept. An empty queue that was not a pause queues nothing.
    /// </summary>
    public static void QueueFreshContinuationIfNeeded(
        DysonAgentSession session,
        bool resume,
        int alsoDropped = 0)
    {
        var dropped = DysonQueuedTurnAfterSummary.RetainPendingTurns(session) + alsoDropped;
        if (dropped == 0 && !resume)
            return;

        // KeepAfterSummary keeps an AfterSummaryResume turn, so a second summary would stack another.
        if (session.HasPendingAfterSummaryResume)
        {
            session.AppendLog("compaction: continuation already queued");
            return;
        }

        // Refused (and logged) after an accepted report: a summary finishing late must not resume the child.
        if (session.EnqueuePendingTurn(CreateFreshContinuationTurn(session)))
            session.AppendLog("compaction: continuation queued");
    }

    /// <summary>A failed summary must not stay in context: its instruction would replay as a live request.</summary>
    private static void CloseFailedSummary(DysonAgentSession session, DysonAgentTurn summary, string error)
    {
        summary.AgentTitle = FailedTitle;
        summary.AssistantText =
            $"The summary request failed: {error}\n\nCompaction stays pending and runs again before the next request.";
        summary.IsExcludedFromContext = true;
        session.BumpTranscriptGeneration();
        session.AppendLog($"compaction: summary failed, still pending: {error}");
        session.RaiseTurnUpdated(summary);
    }

    /// <summary>
    /// Newest-first in-context turn bodies (oldest-first in the result) up to <paramref name="maxChars"/>,
    /// for the <see cref="DysonTurnSummarizer"/> fallback when the full summary request is too long.
    /// </summary>
    public static string FormatRecentHistory(DysonAgentSession session, Guid excludeTurnId, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(session);

        var parts = new List<string>();
        var used = 0;
        var turns = session.Turns;
        for (var i = turns.Count - 1; i >= 0 && used < maxChars; i--)
        {
            var turn = turns[i];
            if (turn.Id == excludeTurnId || turn.IsExcludedFromContext)
                continue;

            var body = DysonTurnSummarizer.HasSummary(turn)
                ? turn.ContextSummary!.Trim()
                : DysonTurnSummarizer.FormatTurnBody(turn);
            if (string.IsNullOrWhiteSpace(body))
                continue;

            var room = maxChars - used;
            if (body.Length > room)
                body = "…" + body[^room..];

            parts.Add($"[turn {turn.Id:D} · {turn.Kind}]\n{body}");
            used += body.Length;
        }

        parts.Reverse();
        return string.Join("\n\n---\n\n", parts);
    }
}
