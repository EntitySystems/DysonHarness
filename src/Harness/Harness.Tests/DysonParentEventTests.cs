using System.Linq;

using DysonHarness;
using Harness.UI.UiHost;

namespace Harness.Tests;

/// <summary>
/// ponytail: assert-only checks for inter-agent events + AskQuestion (Xunit Fact).
/// Covers: any-wait deadlock on TriggerParentEvent only; Respond while waiting; interrupt cancels
/// event wait; non-interrupt fails while child waiting; inject after completed report reopens and
/// Wait waits for the second handoff; layer omit; Q/A formatter.
/// </summary>
public class DysonParentEventTests
{
    [Fact]
    public async Task Run()
    {
        AssertLayerGating();
        AssertReparentRestoresChildTools();
        AssertFormatter();
        await AssertDeadlockAndRespondWhileWaiting();
        await AssertInterruptCancelsEventWait();
        await AssertNonInterruptFailsWhileWaiting();
        await AssertInjectAfterCompletedReportWaitsForSecond();
        await AssertWaitConsumeMarker();
        await AssertMetaParentEventRetryThenFail();
        await AssertDeepAskQuestionFailsFast();
    }

    [Fact]
    public async Task Interrupt_keeps_earlier_queued_parent_messages()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True((await parent.QueueSubagentEventAsync(child.Id, "queued second")).IsSuccess);
            child.EnqueuePendingTurn(DysonAgentSession.CreateNormalTurn("stale harness follow-up"));
            Assert.True((await parent.QueueSubagentEventAsync(child.Id, "queued third")).IsSuccess);

            var urgent = await parent.TriggerSubagentEventAsync(child.Id, "urgent fourth");
            Assert.True(urgent.IsSuccess);
            Assert.Contains("\"status\":\"interrupted\"", urgent.Value, StringComparison.Ordinal);

            // FIFO, no duplicates, harness follow-up dropped; the interrupt turn itself is not queued.
            Assert.True(child.TryDequeuePendingTurn(out var kept));
            Assert.EndsWith("queued second", kept.Instruction, StringComparison.Ordinal);
            Assert.True(child.TryDequeuePendingTurn(out var keptNext));
            Assert.EndsWith("queued third", keptNext.Instruction, StringComparison.Ordinal);
            Assert.False(child.HasPendingTurn);
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public void Lost_dequeue_race_detaches_the_run()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);

        // Nothing pending: the inject drain lost the dequeue to a concurrent run.
        DysonAgentSession.StartNextPendingTurn(child);

        Assert.False(child.HasActiveBackgroundRun);
        Assert.Equal(0, child.PromptCount);
    }

    [Fact]
    public async Task Second_interrupt_during_gate_wait_still_delivers_the_first_interrupt()
    {
        var parent = new StubSession();
        var child = new StubbornChildSession();
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // B cancels run A, which keeps unwinding; B's KickOff waits for the session gate.
            var b = await parent.TriggerSubagentEventAsync(child.Id, "message B");
            Assert.Contains("\"status\":\"interrupted\"", b.Value, StringComparison.Ordinal);
            // C cancels B while B still waits for the gate.
            var c = await parent.TriggerSubagentEventAsync(child.Id, "message C");
            Assert.Contains("\"status\":\"interrupted\"", c.Value, StringComparison.Ordinal);
            child.ReleaseFirst.TrySetResult();

            await child.Seen("message B").WaitAsync(TimeSpan.FromSeconds(30));
            await child.Seen("message C").WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            child.ReleaseFirst.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    /// <summary>
    /// B's gate-wait cancellation is held until C has entered the gate, finished, and detached.
    /// The old requeue then parked B on a queue nobody drained.
    /// </summary>
    [Fact]
    public async Task Late_requeue_after_the_canceller_detached_still_delivers()
    {
        var parent = new StubSession();
        var child = new StubbornChildSession();
        parent.RegisterForTest(child);
        var releaseClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            child.BeforeKickOffGateForTest = turn =>
                turn.Instruction?.EndsWith("message B", StringComparison.Ordinal) == true
                    ? releaseClaim.Task
                    : Task.CompletedTask;
            var b = await parent.TriggerSubagentEventAsync(child.Id, "message B");
            Assert.Contains("\"status\":\"interrupted\"", b.Value, StringComparison.Ordinal);

            var c = await parent.TriggerSubagentEventAsync(child.Id, "message C");
            Assert.Contains("\"status\":\"interrupted\"", c.Value, StringComparison.Ordinal);

            child.ReleaseFirst.TrySetResult();
            await child.Seen("message C").WaitAsync(TimeSpan.FromSeconds(30));
            Assert.DoesNotContain(child.Instructions, i => i.EndsWith("message B", StringComparison.Ordinal));

            releaseClaim.TrySetResult();
            await child.Seen("message B").WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            releaseClaim.TrySetResult();
            child.ReleaseFirst.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Interrupt_during_summary_is_held_and_delivered_after_the_continuation_starts()
    {
        var parent = new StubSession();
        var child = new SummarizingChildSession(queueContinuation: true);
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var urgent = await parent.TriggerSubagentEventAsync(child.Id, "urgent");
            Assert.True(urgent.IsSuccess, urgent.IsError ? urgent.Error : null);
            Assert.Contains(HeldStatus, urgent.Value, StringComparison.Ordinal);
            Assert.Equal(1, child.HeldInterruptCount);

            child.ReleaseSummary.TrySetResult();
            Assert.False(await child.SummaryTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            await child.ContinuationCancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await child.Seen("urgent").WaitAsync(TimeSpan.FromSeconds(30));
            await child.WaitForTerminalAsync().WaitAsync(TimeSpan.FromSeconds(30));
            // The released interrupt's run detaches: the child is not left busy forever.
            await child.WaitForBackgroundRunIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            var order = child.Instructions.ToList();
            Assert.Single(order, i => i.EndsWith("urgent", StringComparison.Ordinal));
            Assert.True(
                order.IndexOf(SummarizingChildSession.ContinuationMarker)
                < order.FindIndex(i => i.EndsWith("urgent", StringComparison.Ordinal)));
            Assert.Equal(0, child.HeldInterruptCount);
        }
        finally
        {
            child.ReleaseSummary.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Two_held_interrupts_are_each_delivered_once()
    {
        var parent = new StubSession();
        var child = new SummarizingChildSession(queueContinuation: true);
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Contains(HeldStatus, (await parent.TriggerSubagentEventAsync(child.Id, "urgent one")).Value, StringComparison.Ordinal);
            Assert.Contains(HeldStatus, (await parent.TriggerSubagentEventAsync(child.Id, "urgent two")).Value, StringComparison.Ordinal);
            Assert.Equal(2, child.HeldInterruptCount);

            child.ReleaseSummary.TrySetResult();
            await child.Seen("urgent one").WaitAsync(TimeSpan.FromSeconds(30));
            await child.Seen("urgent two").WaitAsync(TimeSpan.FromSeconds(30));
            await child.WaitForTerminalAsync().WaitAsync(TimeSpan.FromSeconds(30));
            // The released interrupt's run detaches: the child is not left busy forever.
            await child.WaitForBackgroundRunIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            var order = child.Instructions.ToList();
            Assert.Single(order, i => i.EndsWith("urgent one", StringComparison.Ordinal));
            Assert.Single(order, i => i.EndsWith("urgent two", StringComparison.Ordinal));
            // The newest interrupts the continuation; the older one follows FIFO.
            Assert.True(
                order.FindIndex(i => i.EndsWith("urgent two", StringComparison.Ordinal))
                < order.FindIndex(i => i.EndsWith("urgent one", StringComparison.Ordinal)));
            Assert.Equal(0, child.HeldInterruptCount);
        }
        finally
        {
            child.ReleaseSummary.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Held_interrupt_without_a_continuation_is_delivered_when_the_run_ends()
    {
        var parent = new StubSession();
        var child = new SummarizingChildSession(queueContinuation: false);
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(HeldStatus, (await parent.TriggerSubagentEventAsync(child.Id, "urgent")).Value, StringComparison.Ordinal);

            child.ReleaseSummary.TrySetResult();
            Assert.False(await child.SummaryTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            await child.Seen("urgent").WaitAsync(TimeSpan.FromSeconds(30));
            await child.WaitForTerminalAsync().WaitAsync(TimeSpan.FromSeconds(30));
            // The released interrupt's run detaches: the child is not left busy forever.
            await child.WaitForBackgroundRunIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

            var order = child.Instructions.ToList();
            Assert.Single(order, i => i.EndsWith("urgent", StringComparison.Ordinal));
            Assert.DoesNotContain(SummarizingChildSession.ContinuationMarker, order);
            Assert.Equal(0, child.HeldInterruptCount);
        }
        finally
        {
            child.ReleaseSummary.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Stop_during_summary_cancels_it_and_drops_held_messages()
    {
        var parent = new StubSession();
        var child = new SummarizingChildSession(queueContinuation: true);
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Contains(HeldStatus, (await parent.TriggerSubagentEventAsync(child.Id, "urgent")).Value, StringComparison.Ordinal);

            Assert.True((await parent.StopSubagentAsync(child.Id, "stop")).IsSuccess);
            Assert.Equal(0, child.HeldInterruptCount);
            Assert.True(await child.SummaryTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            await child.FirstTurnExited.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(DysonSessionStatus.Stopped, child.Status);
            Assert.DoesNotContain(child.Instructions, i => i.EndsWith("urgent", StringComparison.Ordinal));
        }
        finally
        {
            child.ReleaseSummary.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Positive_timeout_during_summary_returns_held()
    {
        var parent = new StubSession();
        var child = new SummarizingChildSession(queueContinuation: true);
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            var late = await parent.TriggerSubagentEventAsync(child.Id, "later", timeoutSeconds: 1);
            Assert.True(late.IsSuccess, late.IsError ? late.Error : null);
            Assert.Contains(HeldStatus, late.Value, StringComparison.Ordinal);
            Assert.False(child.HasPendingTurn);

            child.ReleaseSummary.TrySetResult();
            Assert.False(await child.SummaryTokenCancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            await child.Seen("later").WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            child.ReleaseSummary.TrySetResult();
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public void IsSummarizingForInterrupt_matches_summary_turns()
    {
        var session = new StubSession();
        Assert.False(session.IsSummarizingForInterrupt);

        Assert.Null(session.BeginOrAttachSummary(null, resume: false, out var owner));
        Assert.True(session.IsSummarizingForInterrupt);
        session.EndSummary(owner!, succeeded: true);
        Assert.False(session.IsSummarizingForInterrupt);

        foreach (var (kind, expected) in new[]
                 {
                     (DysonAgentTurnKind.FullSummarize, true),
                     (DysonAgentTurnKind.ReportSummary, true),
                     (DysonAgentTurnKind.Normal, false),
                     (DysonAgentTurnKind.Continuation, false),
                     (DysonAgentTurnKind.ExpandThoughtProcess, false),
                 })
        {
            using (session.BeginInFlightPrompt(new DysonAgentTurn { Kind = kind, Instruction = "x", StartedUtc = DateTime.UtcNow }))
                Assert.Equal(expected, session.IsSummarizingForInterrupt);
        }
    }

    private const string HeldStatus = "\"status\":\"held\"";

    [Fact]
    public async Task Idle_inject_with_timeout_omitted_is_delivered_without_waiting()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            var idle = await parent.TriggerSubagentEventAsync(child.Id, "go");
            Assert.True(idle.IsSuccess, idle.IsError ? idle.Error : null);
            Assert.Contains("\"status\":\"delivered\"", idle.Value, StringComparison.Ordinal);
            Assert.Contains("\"waitedMs\":0", idle.Value, StringComparison.Ordinal);
            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Busy_inject_with_zero_timeout_interrupts_immediately(int? timeoutSeconds)
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var urgent = await parent.TriggerSubagentEventAsync(child.Id, "urgent", timeoutSeconds);
            Assert.True(urgent.IsSuccess, urgent.IsError ? urgent.Error : null);
            Assert.Contains("\"status\":\"interrupted\"", urgent.Value, StringComparison.Ordinal);
            await child.PromptFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(child.CancelledCount >= 1);
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Busy_inject_interrupts_after_a_positive_timeout()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var late = await parent.TriggerSubagentEventAsync(child.Id, "after wait", timeoutSeconds: 1);
            Assert.True(late.IsSuccess, late.IsError ? late.Error : null);
            Assert.Contains("\"status\":\"interrupted\"", late.Value, StringComparison.Ordinal);
            await child.PromptFinished.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(child.CancelledCount >= 1);
            Assert.False(child.HasPendingTurn);
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Busy_inject_is_delivered_when_the_turn_ends_before_the_timeout()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var pending = parent.TriggerSubagentEventAsync(child.Id, "next", timeoutSeconds: 10);
            await Task.Delay(50);
            Assert.False(pending.IsCompleted);
            child.Release.TrySetResult();

            var delivered = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(delivered.IsSuccess, delivered.IsError ? delivered.Error : null);
            Assert.Contains("\"status\":\"delivered\"", delivered.Value, StringComparison.Ordinal);
            Assert.Equal(0, child.CancelledCount);
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public void Inject_timeout_clamps_to_twenty_and_defaults_to_zero()
    {
        Assert.Equal(0, DysonAgentSession.ClampInjectWaitSeconds(null));
        Assert.Equal(7, DysonAgentSession.ClampInjectWaitSeconds(7));
        Assert.Equal(DysonAgentSession.MaxInjectWaitSeconds, DysonAgentSession.ClampInjectWaitSeconds(25));
        Assert.Equal(20, DysonAgentSession.MaxInjectWaitSeconds);
    }

    [Fact]
    public async Task Negative_inject_timeout_errors_and_does_not_enqueue()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);

        var negative = await parent.TriggerSubagentEventAsync(child.Id, "nope", timeoutSeconds: -1);
        Assert.True(negative.IsError);
        Assert.False(child.HasPendingTurn);
        Assert.Equal(0, child.PromptCount);
    }

    [Fact]
    public async Task Caller_cancel_during_inject_wait_leaves_payload_queued()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, "first")).IsSuccess);
            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => parent.TriggerSubagentEventAsync(child.Id, "stay queued", timeoutSeconds: 10, cts.Token));
            Assert.True(child.HasPendingTurn);
            Assert.Equal(0, child.CancelledCount);
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    [Fact]
    public async Task Inject_tools_reject_the_legacy_interrupt_property()
    {
        using var http = new HttpClient();
        var work = new StubSession();
        var workChild = new HangingChildSession();
        work.RegisterForTest(workChild);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(work, Path.GetTempPath(), http);
        var trigger = await executor.ExecuteAsync(new DysonToolCall
        {
            CallId = "1",
            ToolName = "TriggerSubagentEvent",
            Stage = 0,
            ArgumentsJson = $$"""{"subagentId":{{workChild.Id}},"payload":"x","interruptSubagent":true}""",
        });
        Assert.True(trigger.IsError);
        Assert.Contains("unknown property interruptSubagent", trigger.Content, StringComparison.Ordinal);
        Assert.Equal(0, workChild.PromptCount);

        var meta = new StubSession(DysonAgentModes.MetaAgent);
        var drone = new HangingChildSession();
        meta.RegisterForTest(drone);
        var metaExecutor = await DysonWorkspaceTestFs.CreateExecutorAsync(meta, Path.GetTempPath(), http);
        var message = await metaExecutor.ExecuteAsync(new DysonToolCall
        {
            CallId = "2",
            ToolName = "MessageMetaAgentDrone",
            Stage = 0,
            ArgumentsJson = $$"""{"agentId":{{drone.Id}},"message":"x","interrupt":false}""",
        });
        Assert.True(message.IsError);
        Assert.Contains("unknown property interrupt", message.Content, StringComparison.Ordinal);
        Assert.Equal(0, drone.PromptCount);
    }

    [Fact]
    public async Task Parent_message_is_logged_in_full_on_the_child()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);
        try
        {
            var payload = new string('p', 300) + " tail";
            Assert.True((await parent.TriggerSubagentEventAsync(child.Id, payload)).IsSuccess);
            Assert.Contains($"PARENT MESSAGE: {payload}", child.SnapshotLog());
        }
        finally
        {
            child.CancelBackgroundRunForTest();
        }
    }

    private static void AssertLayerGating()
    {
        var root = DysonMcpPipeline.CreateDefault(DysonMcpAccessMode.FullAccess, ["Pwsh"]);
        root.ConfigureInterAgentTools(0);
        AssertHas(root, "AskQuestion");
        AssertMissing(root, "AskQuestionFromParent");
        AssertHas(root, "PromptUserDialog");
        AssertMissing(root, "PromptUserDialogFromParent");
        AssertMissing(root, "TriggerParentEvent");
        AssertHas(root, "RespondToSubagentEvent");
        AssertHas(root, "TriggerSubagentEvent");
        AssertHas(root, "SubscribeToLongRunningShellCompletion");
        AssertHas(root, "WaitForLongRunningShellCompletion");

        var l1 = DysonMcpPipeline.CreateDefault(DysonMcpAccessMode.FullAccess, ["Pwsh"]);
        l1.ConfigureInterAgentTools(1);
        AssertMissing(l1, "AskQuestion");
        AssertHas(l1, "AskQuestionFromParent");
        AssertMissing(l1, "PromptUserDialog");
        AssertHas(l1, "PromptUserDialogFromParent");
        AssertHas(l1, "TriggerParentEvent");
        AssertHas(l1, "RespondToSubagentEvent");
        AssertHas(l1, "TriggerSubagentEvent");
        AssertMissing(l1, "SubscribeToLongRunningShellCompletion");
        AssertHas(l1, "WaitForLongRunningShellCompletion");

        var deep = DysonMcpPipeline.CreateDefault(DysonMcpAccessMode.FullAccess, ["Pwsh"]);
        deep.ConfigureInterAgentTools(2);
        AssertMissing(deep, "AskQuestion");
        AssertMissing(deep, "AskQuestionFromParent");
        AssertMissing(deep, "PromptUserDialog");
        AssertMissing(deep, "PromptUserDialogFromParent");
        AssertHas(deep, "TriggerParentEvent");
        AssertHas(deep, "RespondToSubagentEvent");
        AssertHas(deep, "TriggerSubagentEvent");
        AssertMissing(deep, "SubscribeToLongRunningShellCompletion");
        AssertHas(deep, "WaitForLongRunningShellCompletion");
    }

    /// <summary>
    /// Simulates cold-load: child gated as depth 0, then RestoreRegisteredSubagent restores L1 tools.
    /// </summary>
    private static void AssertReparentRestoresChildTools()
    {
        var parent = new StubSession();
        parent.ConfigureRootForTest();

        var child = new StubSession();
        child.ConfigureRootForTest(); // depth-0 gate (Parent still null) — strips TriggerParentEvent
        AssertMissing(child.McpPipeline, "TriggerParentEvent");
        AssertMissing(child.McpPipeline, "AskQuestionFromParent");
        AssertMissing(child.McpPipeline, "PromptUserDialogFromParent");
        AssertHas(child.McpPipeline, "AskQuestion");
        AssertHas(child.McpPipeline, "PromptUserDialog");
        AssertHas(child.McpPipeline, "SubscribeToLongRunningShellCompletion");
        AssertHas(child.McpPipeline, "WaitForLongRunningShellCompletion");

        child.SetRuntimeIdForTest(1);
        parent.RestoreRegisteredSubagent(child);

        if (!ReferenceEquals(child.Parent, parent) || child.ComputeDepth() != 1)
            throw new InvalidOperationException("Expected child Parent linked at depth 1 after restore.");

        AssertHas(child.McpPipeline, "TriggerParentEvent");
        AssertHas(child.McpPipeline, "AskQuestionFromParent");
        AssertHas(child.McpPipeline, "PromptUserDialogFromParent");
        AssertMissing(child.McpPipeline, "AskQuestion");
        AssertMissing(child.McpPipeline, "PromptUserDialog");
        AssertMissing(child.McpPipeline, "SubscribeToLongRunningShellCompletion");
        AssertHas(child.McpPipeline, "WaitForLongRunningShellCompletion");
    }

    private static void AssertFormatter()
    {
        var questions = new[]
        {
            new DysonAskQuestionItem
            {
                Prompt = "How many eggs does the recipe need?",
                Options = ["4", "6", "12"],
                AllowMultiple = false,
            },
            new DysonAskQuestionItem
            {
                Prompt = "Sides?",
                Options = ["toast", "bacon"],
                AllowMultiple = true,
            },
        };

        var answers = new[]
        {
            new DysonAskQuestionAnswer
            {
                Selected = ["6"],
                Custom = "with the option of 2 more for a bigger serving",
            },
            new DysonAskQuestionAnswer { Skipped = true },
        };

        var formatted = DysonAskQuestion.FormatAnswers(questions, answers);
        if (!formatted.Contains("Q1 - How many eggs does the recipe need?", StringComparison.Ordinal)
            || !formatted.Contains("A1 - 6, with the option of 2 more for a bigger serving", StringComparison.Ordinal)
            || !formatted.Contains("Q2 - Sides?", StringComparison.Ordinal)
            || !formatted.Contains("A2 - [skipped]", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("AskQuestion formatter shape wrong:\n" + formatted);
        }

        var parsed = DysonAskQuestion.ParseQuestionsJson(
            """{"questions":[{"prompt":"P","options":["a"]},{"prompt":"Q","options":["b"],"allowMultiple":true}]}""");
        if (parsed.IsError || parsed.Value.Count != 2 || !parsed.Value[1].AllowMultiple)
            throw new InvalidOperationException("ParseQuestionsJson failed: " + (parsed.IsError ? parsed.Error : "shape"));

        var tooMany = DysonAskQuestion.ParseQuestionsJson(
            "{\"questions\":[" + string.Join(",", Enumerable.Repeat("{\"prompt\":\"x\",\"options\":[\"a\"]}", 9)) + "]}");
        if (!tooMany.IsError || tooMany.Error.IndexOf("8", StringComparison.Ordinal) < 0)
            throw new InvalidOperationException("Expected max-8 validation.");
    }

    private static async Task AssertDeadlockAndRespondWhileWaiting()
    {
        var parent = new StubSession();
        var childA = new StubSession();
        var childB = new StubSession();
        parent.RegisterForTest(childA);
        parent.RegisterForTest(childB);

        // Start Wait on childA (never terminals) — Trigger from childB must deadlock.
        using var waitCts = new CancellationTokenSource();
        var waitTask = parent.WaitForSubagentAsync(childA.Id, timeoutMs: 60_000, waitCts.Token);

        // Give wait a moment to register waiting ids.
        await Task.Delay(25).ConfigureAwait(false);
        if (!parent.IsWaitingOnAnySubagent || !parent.WaitingOnSubagentIds.Contains(childA.Id))
            throw new InvalidOperationException("Expected parent IsWaitingOnAnySubagent during Wait.");

        var deadlock = await childB.TriggerParentEventAsync("status", "ping", CancellationToken.None)
            .ConfigureAwait(false);
        if (!deadlock.IsError
            || deadlock.Error.IndexOf("waiting on subagent", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new InvalidOperationException(
                "Expected TriggerParentEvent deadlock while WaitForSubagent: " +
                (deadlock.IsError ? deadlock.Error : deadlock.Value));
        }

        // Pre-register a pending event while NOT waiting, then Wait, then Respond must succeed.
        waitCts.Cancel();
        try { await waitTask.ConfigureAwait(false); } catch { /* cancelled */ }

        // Fresh wait-free trigger then Respond mid-wait on another child.
        var triggerTask = childB.TriggerParentEventAsync("status", "need-reply", CancellationToken.None);
        await Task.Delay(25).ConfigureAwait(false);

        var events = parent.PendingOrRecentParentEvents
            .Where(e => e.Status == DysonParentEventStatus.Pending && e.SubagentId == childB.Id)
            .ToArray();
        if (events.Length != 1)
            throw new InvalidOperationException("Expected one pending parent event from childB.");

        using var wait2 = new CancellationTokenSource();
        var wait2Task = parent.WaitForSubagentAsync(childA.Id, timeoutMs: 60_000, wait2.Token);
        await Task.Delay(25).ConfigureAwait(false);

        var responded = parent.RespondToSubagentEvent(childB.Id, events[0].EventId, "ack");
        if (responded.IsError)
            throw new InvalidOperationException("Respond while waiting should succeed: " + responded.Error);

        var triggerResult = await triggerTask.ConfigureAwait(false);
        if (triggerResult.IsError || triggerResult.Value != "ack")
        {
            throw new InvalidOperationException(
                "Trigger should unblock with reply: " +
                (triggerResult.IsError ? triggerResult.Error : triggerResult.Value));
        }

        wait2.Cancel();
        try { await wait2Task.ConfigureAwait(false); } catch { /* cancelled */ }

        if (parent.IsWaitingOnAnySubagent || parent.WaitingOnSubagentIds.Contains(childA.Id))
            throw new InvalidOperationException("Expected waiting id cleared after Wait cancel.");
        if (parent.HasWaitConsumedCompletion(childA.Id)
            || parent.ShouldSuppressWaitedCompletionAutoTurn(childA.Id))
        {
            throw new InvalidOperationException(
                "Cancel must not mark wait-consumed or suppress completion auto-turns.");
        }
    }

    private static async Task AssertInterruptCancelsEventWait()
    {
        var parent = new StubSession();
        var child = new StubSession();
        parent.RegisterForTest(child);

        var triggerTask = child.TriggerParentEventAsync("status", "hold", CancellationToken.None);
        await Task.Delay(25).ConfigureAwait(false);
        if (!child.HasPendingParentEventWait)
            throw new InvalidOperationException("Expected child HasPendingParentEventWait.");

        var interrupted = await parent
            .TriggerSubagentEventAsync(child.Id, "new instructions")
            .ConfigureAwait(false);
        if (interrupted.IsError
            || interrupted.Value.IndexOf("interrupted", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new InvalidOperationException(
                "Expected interrupt status: " +
                (interrupted.IsError ? interrupted.Error : interrupted.Value));
        }

        var triggerResult = await triggerTask.ConfigureAwait(false);
        if (!triggerResult.IsError
            || triggerResult.Error.IndexOf("cancelled by parent TriggerSubagentEvent", StringComparison.Ordinal) < 0)
        {
            throw new InvalidOperationException(
                "Expected cancelled event wait: " +
                (triggerResult.IsError ? triggerResult.Error : triggerResult.Value));
        }
    }

    private static async Task AssertNonInterruptFailsWhileWaiting()
    {
        var parent = new StubSession();
        var child = new StubSession();
        parent.RegisterForTest(child);

        var triggerTask = child.TriggerParentEventAsync("status", "hold", CancellationToken.None);
        await Task.Delay(25).ConfigureAwait(false);

        var queued = await parent
            .TriggerSubagentEventAsync(child.Id, "should fail", timeoutSeconds: 1)
            .ConfigureAwait(false);
        if (!queued.IsError
            || queued.Error.IndexOf("awaiting a parent-event reply", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new InvalidOperationException(
                "Expected positive-timeout fail while child waiting: " +
                (queued.IsError ? queued.Error : queued.Value));
        }

        if (!child.HasPendingParentEventWait || child.HasPendingTurn)
            throw new InvalidOperationException("Positive-timeout fail must leave the wait pending and enqueue nothing.");

        var pending = parent.PendingOrRecentParentEvents
            .First(e => e.Status == DysonParentEventStatus.Pending);
        parent.RespondToSubagentEvent(child.Id, pending.EventId, "done");
        _ = await triggerTask.ConfigureAwait(false);
    }

    /// <summary>
    /// After a completed report, parent inject reopens the child and WaitForSubagent waits for the
    /// second handoff (not the old Completed). Hanging PromptHarnessTurnAsync so kickoff cannot
    /// mark Failed before the second submit.
    /// </summary>
    private static async Task AssertInjectAfterCompletedReportWaitsForSecond()
    {
        var parent = new StubSession();
        var child = new HangingChildSession();
        parent.RegisterForTest(child);

        try
        {
            var first = await child.SubmitSubagentReportAsync("first handoff").ConfigureAwait(false);
            if (first.IsError)
                throw new InvalidOperationException("Expected first completed report ok: " + first.Error);
            if (child.Status != DysonSessionStatus.Completed)
                throw new InvalidOperationException("Expected first report to mark Completed.");

            var injected = await parent
                .TriggerSubagentEventAsync(child.Id, "new assignment")
                .ConfigureAwait(false);
            if (injected.IsError)
                throw new InvalidOperationException("Expected inject after report ok: " + injected.Error);

            var json = injected.Value;
            if ((json.IndexOf("\"reopened\":true", StringComparison.Ordinal) < 0
                    && json.IndexOf("\"reopened\": true", StringComparison.Ordinal) < 0)
                || json.IndexOf("delivered", StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new InvalidOperationException(
                    "Expected inject JSON with reopened:true and delivered: " + json);
            }

            if (child.Status != DysonSessionStatus.Active)
                throw new InvalidOperationException("Expected reopen to Active, got " + child.Status);
            if (!string.Equals(child.LastReportSummary, "first handoff", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected LastReportSummary unchanged until second submit.");

            await child.PromptStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            var waitTask = parent.WaitForSubagentAsync(child.Id, timeoutMs: 5000);
            await Task.Delay(80).ConfigureAwait(false);
            if (waitTask.IsCompleted)
            {
                var early = await waitTask.ConfigureAwait(false);
                throw new InvalidOperationException(
                    "WaitForSubagent returned the old Completed instead of waiting for the second report: " +
                    (early.IsError ? early.Error : early.Value));
            }

            var second = await child.SubmitSubagentReportAsync("second handoff").ConfigureAwait(false);
            if (second.IsError)
                throw new InvalidOperationException("Expected second report ok: " + second.Error);
            if (child.Status != DysonSessionStatus.Completed)
                throw new InvalidOperationException("Expected second report to mark Completed.");
            if (!string.Equals(child.LastReportSummary, "second handoff", StringComparison.Ordinal))
                throw new InvalidOperationException("Expected LastReportSummary replaced by second handoff.");

            var waited = await waitTask.ConfigureAwait(false);
            if (waited.IsError)
                throw new InvalidOperationException("Expected wait after second report ok: " + waited.Error);
            if (waited.Value.IndexOf("Completed", StringComparison.Ordinal) < 0
                || waited.Value.IndexOf("second handoff", StringComparison.Ordinal) < 0
                || waited.Value.IndexOf("first handoff", StringComparison.Ordinal) >= 0)
            {
                throw new InvalidOperationException(
                    "Expected wait JSON Completed with second handoff, not first: " + waited.Value);
            }
        }
        finally
        {
            child.CancelBackgroundRunForTest();
            try
            {
                await child.PromptFinished.Task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Prompt never started (kickoff failed before hang).
            }
        }
    }

    /// <summary>
    /// Successful Wait marks consume (and suppress) then TryReopenForNewParentTask clears it;
    /// timeout does not mark. Waiting id is set during Wait and cleared after.
    /// </summary>
    private static async Task AssertWaitConsumeMarker()
    {
        var timeoutParent = new StubSession();
        var timeoutChild = new StubSession();
        timeoutParent.RegisterForTest(timeoutChild);

        var timeoutWait = timeoutParent.WaitForSubagentAsync(timeoutChild.Id, timeoutMs: 80);
        await Task.Delay(15).ConfigureAwait(false);
        if (!timeoutParent.IsWaitingOnAnySubagent
            || !timeoutParent.WaitingOnSubagentIds.Contains(timeoutChild.Id)
            || !timeoutParent.ShouldSuppressWaitedCompletionAutoTurn(timeoutChild.Id))
        {
            throw new InvalidOperationException(
                "Expected waiting id + suppress while WaitForSubagent is in flight.");
        }

        if (timeoutParent.HasWaitConsumedCompletion(timeoutChild.Id))
            throw new InvalidOperationException("In-flight Wait must not mark consume until terminal.");

        var timeoutResult = await timeoutWait.ConfigureAwait(false);
        if (timeoutResult.IsError
            || timeoutResult.Value.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) < 0)
        {
            throw new InvalidOperationException(
                "Expected timeout JSON: " +
                (timeoutResult.IsError ? timeoutResult.Error : timeoutResult.Value));
        }

        if (timeoutParent.IsWaitingOnAnySubagent
            || timeoutParent.WaitingOnSubagentIds.Contains(timeoutChild.Id)
            || timeoutParent.HasWaitConsumedCompletion(timeoutChild.Id)
            || timeoutParent.ShouldSuppressWaitedCompletionAutoTurn(timeoutChild.Id))
        {
            throw new InvalidOperationException("Timeout must clear waiting id and not mark consume.");
        }

        var parent = new StubSession();
        var child = new StubSession();
        parent.RegisterForTest(child);

        if (!child.TryMarkTerminal(DysonSessionStatus.Completed, "waited handoff"))
            throw new InvalidOperationException("Expected TryMarkTerminal Completed.");

        var waited = await parent.WaitForSubagentAsync(child.Id, timeoutMs: 2000).ConfigureAwait(false);
        if (waited.IsError || waited.Value.IndexOf("Completed", StringComparison.Ordinal) < 0)
        {
            throw new InvalidOperationException(
                "Expected successful wait JSON: " + (waited.IsError ? waited.Error : waited.Value));
        }

        if (parent.IsWaitingOnAnySubagent || parent.WaitingOnSubagentIds.Contains(child.Id))
            throw new InvalidOperationException("Expected waiting id cleared after successful Wait.");
        if (!parent.HasWaitConsumedCompletion(child.Id)
            || !parent.ShouldSuppressWaitedCompletionAutoTurn(child.Id))
        {
            throw new InvalidOperationException(
                "Successful Wait must mark HasWaitConsumedCompletion and suppress auto-turn.");
        }

        if (!child.TryReopenForNewParentTask())
            throw new InvalidOperationException("Expected TryReopenForNewParentTask after Completed.");
        if (parent.HasWaitConsumedCompletion(child.Id)
            || parent.ShouldSuppressWaitedCompletionAutoTurn(child.Id))
        {
            throw new InvalidOperationException(
                "TryReopenForNewParentTask must ClearWaitConsumedCompletion on the parent.");
        }
    }

    private static async Task AssertMetaParentEventRetryThenFail()
    {
        if (DysonSubagentHostLogic.DecideMetaParentEventAfterTurn(
                metaParent: true,
                stillPending: true,
                rootMeta: false,
                postedDisplayInfoThisTurn: false,
                forgottenAutoTurns: 0) != MetaParentEventAfterTurn.Retry)
        {
            throw new InvalidOperationException("forgotten 0 must retry.");
        }

        if (DysonSubagentHostLogic.DecideMetaParentEventAfterTurn(
                metaParent: true,
                stillPending: true,
                rootMeta: false,
                postedDisplayInfoThisTurn: false,
                forgottenAutoTurns: DysonSubagentHostLogic.MetaParentEventRetryCap) != MetaParentEventAfterTurn.Fail)
        {
            throw new InvalidOperationException("forgotten at the cap must fail.");
        }

        if (DysonSubagentHostLogic.DecideMetaParentEventAfterTurn(
                metaParent: true,
                stillPending: true,
                rootMeta: true,
                postedDisplayInfoThisTurn: true,
                forgottenAutoTurns: 0) != MetaParentEventAfterTurn.Park)
        {
            throw new InvalidOperationException("root DisplayInfo must park.");
        }

        var parent = new StubSession(DysonAgentModes.MetaAgentDrone);
        var child = new StubSession();
        parent.RegisterForTest(child);

        const string askJson = """{"questions":[{"prompt":"Name?","options":["A","B"]}]} """;
        var triggerTask = child.TriggerParentEventAsync(
            DysonAskQuestion.AskQuestionKind, askJson, CancellationToken.None);
        await Task.Delay(25).ConfigureAwait(false);

        var pending = parent.PendingOrRecentParentEvents
            .Single(e => e.Status == DysonParentEventStatus.Pending && e.SubagentId == child.Id);
        var failed = parent.FailPendingParentEvent(pending.EventId, "Parent did not answer this event.");
        if (failed.IsError)
            throw new InvalidOperationException("FailPendingParentEvent should succeed: " + failed.Error);

        var triggerResult = await triggerTask.ConfigureAwait(false);
        if (!triggerResult.IsError
            || triggerResult.Error.IndexOf("Parent did not answer this event.", StringComparison.Ordinal) < 0)
        {
            throw new InvalidOperationException(
                "Child should see the unanswered error: " +
                (triggerResult.IsError ? triggerResult.Error : triggerResult.Value));
        }

        if (parent.PendingOrRecentParentEvents.Any(
                e => e.EventId == pending.EventId && e.Status == DysonParentEventStatus.Pending))
        {
            throw new InvalidOperationException("Failed event must not stay Pending.");
        }
    }

    private static async Task AssertDeepAskQuestionFailsFast()
    {
        var root = new StubSession();
        var mid = new StubSession();
        var deep = new StubSession();
        root.RegisterForTest(mid);
        mid.RegisterForTest(deep);
        if (deep.ComputeDepth() <= 1)
            throw new InvalidOperationException("Expected depth > 1.");

        var ask = await deep.TriggerParentEventAsync(
                DysonAskQuestion.AskQuestionKind,
                """{"questions":[{"prompt":"Name?","options":["A"]}]} """,
                CancellationToken.None)
            .ConfigureAwait(false);
        if (!ask.IsError || ask.Error.IndexOf("L1 only", StringComparison.Ordinal) < 0)
        {
            throw new InvalidOperationException(
                "Depth > 1 askQuestion must fail fast: " + (ask.IsError ? ask.Error : ask.Value));
        }

        if (mid.PendingOrRecentParentEvents.Any(e => e.Status == DysonParentEventStatus.Pending))
            throw new InvalidOperationException("Failed askQuestion must not register a pending event.");

        var messageTask = deep.TriggerParentEventAsync("message", "hello", CancellationToken.None);
        await Task.Delay(25).ConfigureAwait(false);
        var pending = mid.PendingOrRecentParentEvents
            .Single(e => e.Status == DysonParentEventStatus.Pending);
        mid.RespondToSubagentEvent(deep.Id, pending.EventId, "ok");
        var message = await messageTask.ConfigureAwait(false);
        if (message.IsError || message.Value != "ok")
        {
            throw new InvalidOperationException(
                "Depth > 1 message must still register: " +
                (message.IsError ? message.Error : message.Value));
        }
    }

    private static void AssertHas(DysonMcpPipeline pipeline, string name)
    {
        if (!pipeline.Tools.ContainsKey(name))
            throw new InvalidOperationException($"Expected tool {name} in catalog.");
    }

    private static void AssertMissing(DysonMcpPipeline pipeline, string name)
    {
        if (pipeline.Tools.ContainsKey(name))
            throw new InvalidOperationException($"Did not expect tool {name} in catalog.");
    }

    private sealed class StubProvider : DysonAgentProvider;

    private class StubSession(string mode = DysonAgentModes.Work) : DysonAgentSession(
        mode,
        new DysonAgentSessionConfig { AvailableShells = [new DysonConfiguredShellSpec("Cmd", "cmd.exe")] },
        new StubProvider())
    {
        public void RegisterForTest(DysonAgentSession child) => RegisterSubagent(child);

        public void ConfigureRootForTest() => ConfigureRootInterAgentTools();

        public void SetRuntimeIdForTest(int runtimeId) => Id = runtimeId;

        public override Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
            string agentMode,
            string task,
            string? context = null,
            IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
            string? modelSlug = null,
            string? reasoningEffort = null,
            IReadOnlyList<string>? contextFiles = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// The first turn ignores cancellation until <see cref="ReleaseFirst"/>, so it still holds the prompt
    /// gate after an interrupt cancels it. Later turns return at once. Records every instruction it runs.
    /// </summary>
    private sealed class StubbornChildSession() : StubSession
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Instructions = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _seen = new();
        public readonly TaskCompletionSource FirstStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseFirst =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task Seen(string ending)
        {
            var signal = _seen.GetOrAdd(
                ending, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Instructions.Any(i => i.EndsWith(ending, StringComparison.Ordinal)))
                signal.TrySetResult();
            return signal.Task;
        }

        public void CancelBackgroundRunForTest() => CancelBackgroundRun();

        public override async Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
        {
            var instruction = turn.Instruction ?? "";
            Instructions.Enqueue(instruction);
            foreach (var pair in _seen)
            {
                if (instruction.EndsWith(pair.Key, StringComparison.Ordinal))
                    pair.Value.TrySetResult();
            }

            if (Interlocked.Increment(ref _calls) != 1)
                return VoidResult<string>.Success;

            FirstStarted.TrySetResult();
            await ReleaseFirst.Task.ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
    }

    /// <summary>
    /// First turn owns a compaction summary until <see cref="ReleaseSummary"/> (cancellable), then optionally
    /// queues the after-summary Continuation. The Continuation hangs until cancelled. Other turns return at once.
    /// Every turn runs inside <see cref="DysonAgentSession.BeginInFlightPrompt"/> like the real loop.
    /// </summary>
    private sealed class SummarizingChildSession(bool queueContinuation) : StubSession
    {
        public const string ContinuationMarker = "[continuation]";
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Instructions = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> _seen = new();
        public readonly TaskCompletionSource SummaryStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ReleaseSummary = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> SummaryTokenCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource FirstTurnExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ContinuationCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task Seen(string ending)
        {
            var signal = _seen.GetOrAdd(
                ending, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (Instructions.Any(i => i.EndsWith(ending, StringComparison.Ordinal)))
                signal.TrySetResult();
            return signal.Task;
        }

        public void CancelBackgroundRunForTest() => CancelBackgroundRun();

        public override async Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
        {
            using var inFlight = BeginInFlightPrompt(turn);
            var instruction = turn.Kind == DysonAgentTurnKind.Continuation ? ContinuationMarker : turn.Instruction ?? "";
            Instructions.Enqueue(instruction);
            foreach (var pair in _seen)
            {
                if (instruction.EndsWith(pair.Key, StringComparison.Ordinal))
                    pair.Value.TrySetResult();
            }

            if (turn.Kind == DysonAgentTurnKind.Continuation)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ContinuationCancelled.TrySetResult();
                }
            }

            if (Interlocked.Increment(ref _calls) != 1)
                return VoidResult<string>.Success;

            try
            {
                Assert.Null(BeginOrAttachSummary(null, resume: false, out var owner));
                var succeeded = false;
                try
                {
                    SummaryStarted.TrySetResult();
                    await ReleaseSummary.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    SummaryTokenCancelled.TrySetResult(cancellationToken.IsCancellationRequested);
                    succeeded = true;
                }
                catch (OperationCanceledException)
                {
                    SummaryTokenCancelled.TrySetResult(true);
                    throw;
                }
                finally
                {
                    EndSummary(owner!, succeeded);
                }

                if (queueContinuation)
                    DysonCompactionFlow.QueueFreshContinuationIfNeeded(this, resume: true);
                return VoidResult<string>.Success;
            }
            finally
            {
                FirstTurnExited.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Dedicated child whose PromptHarnessTurnAsync hangs until cancelled so KickOffChildPrompt
    /// cannot mark Failed after reopen (existing StubSession returns Success immediately).
    /// </summary>
    private sealed class HangingChildSession() : StubSession
    {
        public int PromptCount;
        public readonly TaskCompletionSource PromptStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource PromptFinished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Completing it ends every hang without cancellation (turn finished normally).</summary>
        public readonly TaskCompletionSource Release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CancelledCount;

        public void CancelBackgroundRunForTest() => CancelBackgroundRun();

        public override async Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref PromptCount);
            PromptStarted.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return VoidResult<string>.Success;
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref CancelledCount);
                throw;
            }
            finally
            {
                PromptFinished.TrySetResult();
            }
        }
    }
}
