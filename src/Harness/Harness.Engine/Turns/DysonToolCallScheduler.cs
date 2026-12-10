namespace DysonHarness;

/// <summary>
/// Runs staged tool calls on a <see cref="DysonAgentTurn"/>.
/// Same-stage calls run concurrently; ascending stage order is a barrier between groups;
/// the turn ends after the last stage completes.
/// </summary>
public static class DysonToolCallScheduler
{
    private const string SubmitReportToolName = "SubmitSubagentReport";

    private static readonly object ReportFlagGate = new();

    private static int _nextCallId;

    /// <summary>
    /// Executes all tool calls on <paramref name="turn"/> by <see cref="DysonToolCall.Stage"/>.
    /// Lower stages run first; calls with the same stage run concurrently; after a stage finishes,
    /// the next stage runs. Status transitions Queued → Working → Completed|Failed raise
    /// <see cref="DysonAgentTurn.ToolCallStatusChanged"/>; each result is enqueued onto
    /// <see cref="DysonAgentTurn.ResponseLog"/> as soon as that call finishes.
    /// </summary>
    public static async Task<VoidResult<string>> RunStagedAsync(
        DysonAgentTurn turn,
        Func<DysonToolCall, CancellationToken, Task<DysonToolCallResult>> execute,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(execute);

        EnsureCallIds(turn);

        if (turn.ToolCalls.Count == 0)
            return VoidResult<string>.Success;

        if (turn.TrackedToolCalls.Count == 0)
            turn.PrepareTrackedCalls();
        else
            turn.PrepareAdditionalTrackedCalls();

        var queued = turn.TrackedToolCalls
            .Where(t => t.Status == DysonToolCallStatus.Queued)
            .ToArray();

        if (queued.Length == 0)
            return VoidResult<string>.Success;

        var stages = queued
            .GroupBy(t => t.Call.Stage)
            .OrderBy(g => g.Key);

        foreach (var stageGroup in stages)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var trackedInStage = stageGroup.ToArray();
            foreach (var tracked in trackedInStage)
                tracked.SetWorking();

            var tasks = new Task[trackedInStage.Length];
            for (var i = 0; i < trackedInStage.Length; i++)
            {
                var tracked = trackedInStage[i];
                tasks[i] = ExecuteOneAsync(turn, tracked, execute, cancellationToken);
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        return VoidResult<string>.Success;
    }

    private static async Task ExecuteOneAsync(
        DysonAgentTurn turn,
        DysonTrackedToolCall tracked,
        Func<DysonToolCall, CancellationToken, Task<DysonToolCallResult>> execute,
        CancellationToken cancellationToken)
    {
        var call = tracked.Call;
        // A report ends the turn: no summary may run for it (plan 487). Flipped before the tool validates,
        // persists or merges, so a trip recorded earlier in this reply stays pending for the next prompt.
        var isReport = call.ArgumentsError is null
                       && string.Equals(call.ToolName, SubmitReportToolName, StringComparison.Ordinal);
        if (isReport)
            turn.CanTriggerSummarize = false;

        // Cut-off arguments (see DysonToolCall.ArgumentsError) never reach a tool: every tool gets the same clear error.
        var result = call.ArgumentsError is { } argumentsError
            ? new DysonToolCallResult
            {
                CallId = call.CallId,
                ToolName = call.ToolName,
                Stage = call.Stage,
                IsError = true,
                Content = argumentsError,
            }
            : await execute(call, cancellationToken).ConfigureAwait(false);

        if (result.IsError)
            tracked.SetFailed(result);
        else
            tracked.SetCompleted(result);

        if (!isReport)
        {
            turn.ResponseLog.Enqueue(result);
            return;
        }

        // A failed report restores the flag unless a report of this turn was accepted. Derived from ResponseLog,
        // not a captured previous value, so two failing same-stage reports cannot restore each other's false.
        // The decision and the enqueue are one step, so a same-stage error cannot slip between an accepted
        // sibling's write and its enqueue. ponytail: one process-wide gate; report calls are rare and the
        // section is tiny. Readers run only after Task.WhenAll.
        lock (ReportFlagGate)
        {
            turn.CanTriggerSummarize = result.IsError
                                       && !turn.ResponseLog.Any(r =>
                                           !r.IsError && string.Equals(r.ToolName, SubmitReportToolName, StringComparison.Ordinal));
            turn.ResponseLog.Enqueue(result);
        }
    }

    private static void EnsureCallIds(DysonAgentTurn turn)
    {
        for (var i = 0; i < turn.ToolCalls.Count; i++)
        {
            var call = turn.ToolCalls[i];
            if (!string.IsNullOrEmpty(call.CallId))
                continue;

            turn.ToolCalls[i] = new DysonToolCall
            {
                CallId = AllocateCallId(),
                ToolName = call.ToolName,
                Stage = call.Stage,
                ArgumentsJson = call.ArgumentsJson,
                ArgumentsError = call.ArgumentsError,
            };
        }
    }

    private static string AllocateCallId() =>
        Interlocked.Increment(ref _nextCallId).ToString();
}
