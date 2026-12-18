using System.Net;
using System.Text;

using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// Plan 552. Fix A: an accepted <c>SubmitSubagentReport</c> purges the session's queued automatic turns and
/// refuses late enqueue/start until a deliberate reopen; parent injections and user turns survive.
/// Fix B: a successful <c>ResumeCurrentTask</c> ends the rethink turn with exactly one continuation, later calls
/// are skipped with paired results, and the rethink turn never initiates compaction.
/// </summary>
public class DysonReportPurgeAndRethinkEndTests
{
    // ---------------- Fix A ----------------

    [Fact]
    public void KeepAfterReport_keeps_only_injects_user_turns_and_inert_kinds()
    {
        var kept = new HashSet<DysonAgentTurnKind>
        {
            DysonAgentTurnKind.Normal,
            DysonAgentTurnKind.InitializeSession,
            DysonAgentTurnKind.PlanResult,
            DysonAgentTurnKind.DisplayInfo,
            DysonAgentTurnKind.ModeSwitch,
            DysonAgentTurnKind.WorktreeCreating,
        };
        foreach (var kind in Enum.GetValues<DysonAgentTurnKind>())
            Assert.True(kept.Contains(kind) == DysonQueuedTurnAfterSummary.KeepAfterReport(Kind(kind)), kind.ToString());

        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterReport(Inject("go on")));
        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterReport(Normal("please rename the button")));

        var startNew = Normal("next step");
        startNew.FromStartNewTurn = true;
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterReport(startNew));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterReport(DysonRethinkToolUsageFlow.CreateResumeTurn("r", "i")));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterReport(Normal(DysonExpandThoughtProcess.ContinuationPrompt)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterReport(Normal(DysonBeginBuildPlanFlow.ContinuationPrompt)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterReport(Normal(DysonInjectedUserComments.PipelineMarker + "\n\nci green")));
        var resumeAfterSummary = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "resume",
            AfterSummaryResume = true,
        };
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterReport(resumeAfterSummary));
    }

    [Fact]
    public async Task Accepted_report_purges_automatic_turns_and_keeps_injects_and_users_in_order()
    {
        var (_, child) = ParentAndChild();
        var user1 = Normal("user one");
        var inject = Inject("parent says hi");
        var user2 = Normal("user two");
        Assert.True(child.EnqueuePendingTurn(DysonRethinkToolUsageFlow.CreateTurn()));
        Assert.True(child.EnqueuePendingTurn(user1));
        Assert.True(child.EnqueuePendingTurn(Kind(DysonAgentTurnKind.ChildReportReminder)));
        Assert.True(child.EnqueuePendingTurn(inject));
        Assert.True(child.EnqueuePendingTurn(DysonCompactionFlow.CreateFreshContinuationTurn(child)));
        Assert.True(child.EnqueuePendingTurn(user2));
        Assert.True(child.EnqueuePendingTurn(DysonFullSummarizeFlow.CreateTurn()));

        var submitted = await child.SubmitSubagentReportAsync("done");

        Assert.True(submitted.IsSuccess, submitted.IsError ? submitted.Error : "");
        Assert.Equal([user1, inject, user2], DrainQueue(child));
        Assert.Contains(child.SnapshotLog(), l => l.Contains("report accepted: dropped 4 queued harness turn(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rejected_submits_leave_the_queue_untouched()
    {
        var (_, child) = ParentAndChild();
        var rethink = DysonRethinkToolUsageFlow.CreateTurn();
        child.EnqueuePendingTurn(rethink);

        Assert.True((await child.SubmitSubagentReportAsync("  ")).IsError);
        Assert.True((await child.CreateTodoAsync("t1", "open item")).IsSuccess);
        Assert.True((await child.SubmitSubagentReportAsync("done")).IsError);
        Assert.Equal([rethink], DrainQueue(child));

        var (_, reported) = ParentAndChild();
        Assert.True((await reported.SubmitSubagentReportAsync("done")).IsSuccess);
        var user = Normal("user");
        Assert.True(reported.EnqueuePendingTurn(user));
        Assert.True((await reported.SubmitSubagentReportAsync("again")).IsError);
        Assert.Equal([user], DrainQueue(reported));
    }

    [Fact]
    public async Task Late_automatic_enqueue_is_dropped_until_a_deliberate_reopen()
    {
        var (_, child) = ParentAndChild();
        Assert.True((await child.SubmitSubagentReportAsync("done")).IsSuccess);

        var late = DysonRethinkToolUsageFlow.CreateTurn();
        Assert.False(child.EnqueuePendingTurn(late));
        Assert.False(child.ShouldRunAutomaticTurn(late));
        Assert.False(child.HasPendingTurn);
        Assert.Contains(child.SnapshotLog(), l => l.Contains("report accepted: dropped late RethinkToolUsage turn", StringComparison.Ordinal));

        var user = Normal("user");
        Assert.True(child.EnqueuePendingTurn(user));

        Assert.True(child.TryReopenForNewParentTask());
        var fresh = DysonRethinkToolUsageFlow.CreateTurn();
        Assert.True(child.ShouldRunAutomaticTurn(fresh));
        Assert.True(child.EnqueuePendingTurn(fresh));
        Assert.Equal([user, fresh], DrainQueue(child));
    }

    [Fact]
    public async Task Turn_stamped_before_the_report_stays_refused_after_reopen()
    {
        var (_, child) = ParentAndChild();
        var old = DysonRethinkToolUsageFlow.CreateTurn();
        child.EnqueuePendingTurn(old);
        // A queue rebuild holds the turn while the report is accepted and the child reopened.
        Assert.True(child.TryDequeuePendingTurn(out var held));
        Assert.Same(old, held);
        Assert.True((await child.SubmitSubagentReportAsync("done")).IsSuccess);
        Assert.True(child.TryReopenForNewParentTask());

        Assert.True(child.EnqueuePendingTurn(held));
        Assert.False(child.ShouldRunAutomaticTurn(held));
        Assert.False(child.TryDequeuePendingTurn(out _));
    }

    [Fact]
    public async Task TriggerSubagentEvent_reopen_runs_the_parent_message_and_never_the_purged_turns()
    {
        var (parent, child) = ParentAndChild();
        child.EnqueuePendingTurn(DysonRethinkToolUsageFlow.CreateTurn());
        child.EnqueuePendingTurn(DysonCompactionFlow.CreateFreshContinuationTurn(child));
        Assert.True((await child.SubmitSubagentReportAsync("done")).IsSuccess);

        var sent = await parent.TriggerSubagentEventAsync(child.Id, "one more thing");
        Assert.True(sent.IsSuccess, sent.IsError ? sent.Error : "");

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (child.PromptedSnapshot().Length == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        var prompted = child.PromptedSnapshot();
        Assert.NotEmpty(prompted);
        Assert.StartsWith(DysonQueuedTurnAfterSummary.InjectedSubagentPromptPrefix, prompted[0].Instruction, StringComparison.Ordinal);
        Assert.DoesNotContain(prompted, t => t.Kind is DysonAgentTurnKind.RethinkToolUsage or DysonAgentTurnKind.Continuation);
    }

    [Fact]
    public async Task Stale_turn_started_directly_does_not_reopen_a_reported_child()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([]);
            using var http = new HttpClient(handler);
            var (_, child) = OpenAiParentAndChild(http, workDir);
            Assert.True((await child.SubmitSubagentReportAsync("done")).IsSuccess);

            var started = await child.PromptHarnessTurnAsync(DysonRethinkToolUsageFlow.CreateTurn());

            Assert.True(started.IsSuccess, started.IsError ? started.Error : "");
            Assert.Equal(0, handler.PostCount);
            Assert.Equal(DysonSessionStatus.Completed, child.Status);
            Assert.Contains(child.SnapshotLog(), l => l.Contains("refused to start stale RethinkToolUsage turn", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task Summary_finishing_after_the_report_queues_no_continuation()
    {
        var (_, child) = ParentAndChild();
        Assert.True((await child.SubmitSubagentReportAsync("done")).IsSuccess);

        DysonCompactionFlow.QueueFreshContinuationIfNeeded(child, resume: true);

        Assert.False(child.HasPendingTurn);
        Assert.DoesNotContain(child.SnapshotLog(), l => l.Contains("compaction: continuation queued", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Auto_fail_after_two_failed_reports_purges_the_queue()
    {
        var (parent, child) = ParentAndChild();
        child.EnqueuePendingTurn(DysonRethinkToolUsageFlow.CreateTurn());
        var turn = Normal("work");
        foreach (var id in new[] { "s1", "s2" })
        {
            turn.ToolCalls.Add(new DysonToolCall { CallId = id, ToolName = "SubmitSubagentReport", Stage = 0, ArgumentsJson = "{}" });
            turn.ResponseLog.Enqueue(new DysonToolCallResult
            {
                CallId = id,
                ToolName = "SubmitSubagentReport",
                Stage = 0,
                IsError = true,
                Content = "bad",
            });
        }

        Assert.True(await child.TryAutoSubmitAfterRepeatedFailuresAsync(turn));

        Assert.Equal(DysonSessionStatus.Failed, child.Status);
        Assert.False(child.HasPendingTurn);
        Assert.False(child.EnqueuePendingTurn(Kind(DysonAgentTurnKind.ChildReportReminder)));
        Assert.True(parent.TryDequeueInterrupt(out var interrupt));
        Assert.Equal(DysonAgentInterruptKind.SubagentFailed, interrupt.Kind);
    }

    [Fact]
    public async Task Refused_parent_event_fails_the_blocked_childs_wait_instead_of_hanging()
    {
        var root = new StubSession();
        var drone = new StubSession(DysonAgentModes.Drone);
        var worker = new StubSession(DysonAgentModes.Drone);
        root.RegisterForTest(drone);
        drone.RegisterForTest(worker);

        var wait = worker.TriggerParentEventAsync("message", "question?");
        Assert.True(drone.TryDequeueInterrupt(out var interrupt));
        Assert.Equal(DysonAgentInterruptKind.SubagentEvent, interrupt.Kind);
        var eventTurn = Kind(DysonAgentTurnKind.ParentEvent);

        // A drone that has not reported runs the event normally.
        Assert.False(drone.RefuseStaleParentEvent(eventTurn, interrupt.EventId));
        Assert.False(wait.IsCompleted);

        Assert.True((await drone.SubmitSubagentReportAsync("done")).IsSuccess);
        Assert.True(drone.RefuseStaleParentEvent(eventTurn, interrupt.EventId));

        var reply = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reply.IsError);
        Assert.Equal(DysonAgentSession.ParentReportedEventError, reply.Error);
    }

    [Fact]
    public async Task Over_limit_child_reporting_with_queued_harness_turns_runs_nothing_after_the_report()
    {
        var workDir = CreateWorkDir();
        try
        {
            const string reportArgs = """{\"summary\":\"done\"}""";
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    ToolCallChunk(0, "call_1", "SubmitSubagentReport", reportArgs),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":2000000,"completion_tokens":10}}"""),
                () => Sse(TextChunk("# Session summary: must not run")),
            ]);
            using var http = new HttpClient(handler);
            var (parent, child) = OpenAiParentAndChild(http, workDir);
            child.MaxTargetContextTokens = 1_000_000;
            child.EnqueuePendingTurn(DysonRethinkToolUsageFlow.CreateTurn());
            child.EnqueuePendingTurn(Kind(DysonAgentTurnKind.ChildReportReminder));
            child.EnqueuePendingTurn(DysonCompactionFlow.CreateFreshContinuationTurn(child));
            child.EnqueuePendingTurn(DysonFullSummarizeFlow.CreateTurn());

            var result = await child.PromptAsync("# Task\n\nchild work");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(1, handler.PostCount);
            Assert.Equal(DysonSessionStatus.Completed, child.Status);
            Assert.False(child.HasPendingTurn);
            Assert.True(parent.TryDequeueInterrupt(out var interrupt));
            Assert.Equal(DysonAgentInterruptKind.SubagentCompleted, interrupt.Kind);
            Assert.False(parent.TryDequeueInterrupt(out _));
            Assert.DoesNotContain(child.Turns, t => t.AgentTitle is "Paused for context compaction" or DysonCompactionFlow.FailedTitle);
            Assert.DoesNotContain(child.Turns, t => t.Kind == DysonAgentTurnKind.FullSummarize);
            Assert.True(child.IsCompactionPending);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    // ---------------- Fix B ----------------

    [Fact]
    public async Task ResumeCurrentTask_ends_the_turn_once_and_errors_never_end_it()
    {
        var session = new StubSession();
        session.ConfigureRootForTest();
        using var http = new HttpClient();
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, Path.GetTempPath(), http);

        var outside = await executor.ExecuteAsync(Call("r0", "ResumeCurrentTask", """{"rationale":"x"}"""));
        Assert.True(outside.IsError);
        Assert.False(outside.EndsCurrentTurn);

        session.AddTurnForTest(DysonRethinkToolUsageFlow.CreateTurn());
        var empty = await executor.ExecuteAsync(Call("r1", "ResumeCurrentTask", "{}"));
        Assert.True(empty.IsError);
        Assert.False(empty.EndsCurrentTurn);
        var badJson = await executor.ExecuteAsync(Call("r2", "ResumeCurrentTask", "{"));
        Assert.True(badJson.IsError);
        Assert.False(session.HasPendingTurn);

        var ok = await executor.ExecuteAsync(Call("r3", "ResumeCurrentTask", """{"rationale":"why","continuationInstructions":"finish X"}"""));
        Assert.False(ok.IsError, ok.Content);
        Assert.True(ok.EndsCurrentTurn);

        var again = await executor.ExecuteAsync(Call("r4", "ResumeCurrentTask", """{"rationale":"again"}"""));
        Assert.True(again.IsError);
        Assert.Contains("continuation already queued", again.Content, StringComparison.Ordinal);

        var queued = Assert.Single(DrainQueue(session));
        Assert.Equal(DysonAgentTurnKind.Normal, queued.Kind);
        Assert.Contains("Rationale: why", queued.Instruction, StringComparison.Ordinal);
        Assert.Contains("Continuation instructions: finish X", queued.Instruction, StringComparison.Ordinal);
    }

    [Fact]
    public void Rethink_turn_is_exempt_from_compaction_from_creation_and_its_continuation_is_not()
    {
        var session = new StubSession();
        var rethink = DysonRethinkToolUsageFlow.CreateTurn();
        Assert.False(rethink.CanTriggerSummarize);
        Assert.False(DysonCompactionFlow.CanCompact(session, rethink));
        Assert.True(DysonCompactionFlow.CanCompact(session, DysonRethinkToolUsageFlow.CreateResumeTurn("why", "finish X")));
    }

    [Fact]
    public void Context_warning_is_not_armed_on_a_rethink_turn()
    {
        var session = new StubSession { MaxTargetContextTokens = 100 };
        session.ReportLiveContextTokens(DysonRethinkToolUsageFlow.CreateTurn(), 90);
        Assert.DoesNotContain(session.SnapshotLog(), l => l.Contains("80% of limit", StringComparison.Ordinal));

        session.ReportLiveContextTokens(Normal("work"), 90);
        Assert.Contains(session.SnapshotLog(), l => l.Contains("80% of limit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scheduler_skips_later_stages_after_a_turn_ending_call()
    {
        var turn = new DysonAgentTurn();
        turn.ToolCalls.Add(Call("c0", "ResumeCurrentTask", "{}", stage: 0));
        turn.ToolCalls.Add(Call("c1", "ReadFile", "{}", stage: 1));
        turn.ToolCalls.Add(Call("c2", "Grep", "{}", stage: 2));
        var executed = new List<string>();

        var run = await DysonToolCallScheduler.RunStagedAsync(turn, (call, _) =>
        {
            executed.Add(call.CallId);
            return Task.FromResult(Result(call, ends: call.CallId == "c0"));
        });

        Assert.True(run.IsSuccess);
        Assert.Equal(["c0"], executed);
        Assert.Equal(3, turn.ResponseLog.Count);
        foreach (var id in new[] { "c1", "c2" })
        {
            var skipped = Assert.Single(turn.ResponseLog, r => r.CallId == id);
            Assert.True(skipped.IsError);
            Assert.Equal("Skipped: turn ended by ResumeCurrentTask.", skipped.Content);
            Assert.Equal(DysonToolCallStatus.Failed, turn.TrackedToolCalls.Single(t => t.Call.CallId == id).Status);
        }
    }

    [Fact]
    public async Task Scheduler_skips_undispatched_same_stage_siblings_but_lets_running_ones_finish()
    {
        // StartNewTurn ends the turn before the report sibling is dispatched: the report never runs and never
        // flips the summarize flag.
        var turn = new DysonAgentTurn();
        turn.ToolCalls.Add(Call("end", "StartNewTurn", "{}"));
        turn.ToolCalls.Add(Call("report", "SubmitSubagentReport", """{"summary":"x"}"""));
        var executed = new List<string>();
        await DysonToolCallScheduler.RunStagedAsync(turn, (call, _) =>
        {
            executed.Add(call.CallId);
            return Task.FromResult(Result(call, ends: true));
        });
        Assert.Equal(["end"], executed);
        Assert.True(turn.CanTriggerSummarize);
        Assert.Equal("Skipped: turn ended by StartNewTurn.", Assert.Single(turn.ResponseLog, r => r.CallId == "report").Content);

        // A sibling already running when the turn ends keeps its real result.
        var raced = new DysonAgentTurn();
        raced.ToolCalls.Add(Call("read", "ReadFile", "{}"));
        raced.ToolCalls.Add(Call("end", "StartNewTurn", "{}"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = DysonToolCallScheduler.RunStagedAsync(raced, async (call, _) =>
        {
            if (call.CallId == "read")
                await release.Task;
            return Result(call, ends: call.CallId == "end");
        });
        release.SetResult();
        await runTask;
        var read = Assert.Single(raced.ResponseLog, r => r.CallId == "read");
        Assert.False(read.IsError);
        Assert.Equal("ok", read.Content);
    }

    [Fact]
    public async Task Context_bookkeeping_still_runs_after_a_turn_ending_call()
    {
        var turn = new DysonAgentTurn();
        turn.ToolCalls.Add(Call("end", "ExpandThoughtProcess", "{}", stage: 0));
        turn.ToolCalls.Add(Call("drop", "DropTurnContext", "{}", stage: 0));
        turn.ToolCalls.Add(Call("todo", "UpdateTodo", "{}", stage: 1));
        turn.ToolCalls.Add(Call("read", "ReadFile", "{}", stage: 1));
        var executed = new List<string>();

        await DysonToolCallScheduler.RunStagedAsync(turn, (call, _) =>
        {
            lock (executed)
                executed.Add(call.CallId);
            return Task.FromResult(Result(call, ends: call.CallId == "end"));
        });

        Assert.Equal(["drop", "end", "todo"], executed.Order());
        Assert.Equal("Skipped: turn ended by ExpandThoughtProcess.", Assert.Single(turn.ResponseLog, r => r.CallId == "read").Content);
        Assert.Equal(4, turn.ResponseLog.Count);
    }

    [Fact]
    public async Task Ending_tools_error_instead_of_ending_when_the_reported_session_refuses_the_turn()
    {
        var (_, child) = ParentAndChild();
        using var http = new HttpClient();
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(child, Path.GetTempPath(), http);
        child.AddTurnForTest(DysonRethinkToolUsageFlow.CreateTurn());
        Assert.True((await child.SubmitSubagentReportAsync("done")).IsSuccess);

        foreach (var (name, args) in new[]
                 {
                     ("ResumeCurrentTask", """{"rationale":"why"}"""),
                     ("StartNewTurn", """{"promptInstructions":"next"}"""),
                     ("ExpandThoughtProcess", "{}"),
                 })
        {
            var result = await executor.ExecuteAsync(Call(name, name, args));
            Assert.True(result.IsError, name);
            Assert.False(result.EndsCurrentTurn, name);
            Assert.Contains("already submitted its report", result.Content, StringComparison.Ordinal);
        }

        Assert.False(child.HasPendingTurn);
    }

    [Fact]
    public async Task Failed_report_on_a_rethink_turn_keeps_summarize_disabled()
    {
        var turn = DysonRethinkToolUsageFlow.CreateTurn();
        turn.ToolCalls.Add(Call("r", "SubmitSubagentReport", """{"summary":"x"}"""));
        await DysonToolCallScheduler.RunStagedAsync(turn, (call, _) => Task.FromResult(Result(call, isError: true)));
        Assert.False(turn.CanTriggerSummarize);
    }

    [Fact]
    public async Task Resume_on_a_rethink_turn_ends_it_with_one_continuation_and_skips_later_stages()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    ToolCallChunk(0, "call_r", "ResumeCurrentTask", """{\"rationale\":\"why\",\"continuationInstructions\":\"finish X\",\"stage\":0}"""),
                    ToolCallChunk(1, "call_f", "ReadFile", """{\"path\":\"a.txt\",\"stage\":1}""")),
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            var rethink = DysonRethinkToolUsageFlow.CreateTurn();

            var result = await session.PromptHarnessTurnAsync(rethink);

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(1, handler.PostCount);
            Assert.Contains("ResumeCurrentTask was called; this turn ends.", rethink.AssistantText, StringComparison.Ordinal);
            Assert.Equal("Skipped: turn ended by ResumeCurrentTask.", Assert.Single(rethink.ResponseLog, r => r.CallId == "call_f").Content);
            var next = Assert.Single(DrainQueue(session));
            Assert.Equal(DysonAgentTurnKind.Normal, next.Kind);
            Assert.Contains("Rationale: why", next.Instruction, StringComparison.Ordinal);
            Assert.Contains("Continuation instructions: finish X", next.Instruction, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task Rethink_turn_over_the_limit_never_trips_or_summarizes()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    ToolCallChunk(0, "call_r", "ResumeCurrentTask", """{\"rationale\":\"why\"}"""),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":2000000,"completion_tokens":10}}"""),
                () => Sse(TextChunk("# Session summary: must not run")),
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 1_000_000;
            var rethink = DysonRethinkToolUsageFlow.CreateTurn();

            var result = await session.PromptHarnessTurnAsync(rethink);

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(1, handler.PostCount);
            Assert.False(session.IsCompactionPending);
            Assert.NotEqual("Paused for context compaction", rethink.AgentTitle);
            Assert.DoesNotContain(session.Turns, t => t.Kind == DysonAgentTurnKind.FullSummarize);
            Assert.DoesNotContain(session.SnapshotLog(), l => l.Contains("80% of limit", StringComparison.Ordinal));
            var next = Assert.Single(DrainQueue(session));
            Assert.Equal(DysonAgentTurnKind.Normal, next.Kind);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task Pending_trip_compacts_before_the_resume_continuation_and_keeps_its_instructions()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(TextChunk("# Session summary: rethink\\n\\n## Next\\nGo")),
                () => Sse(TextChunk("answered")),
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.RecordCompactionPending(Guid.NewGuid());

            var result = await session.PromptHarnessTurnAsync(DysonRethinkToolUsageFlow.CreateResumeTurn("why", "finish X"));

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Contains("Context compaction", handler.Bodies[0], StringComparison.Ordinal);
            Assert.Contains("Rationale: why", handler.Bodies[1], StringComparison.Ordinal);
            Assert.Contains("Continuation instructions: finish X", handler.Bodies[1], StringComparison.Ordinal);
            Assert.False(session.IsCompactionPending);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    // ---------------- helpers ----------------

    private static (StubSession Parent, StubSession Child) ParentAndChild()
    {
        var parent = new StubSession();
        var child = new StubSession(DysonAgentModes.Drone);
        parent.RegisterForTest(child);
        return (parent, child);
    }

    private static (OpenAiCompatibleAgentSession Parent, OpenAiCompatibleAgentSession Child) OpenAiParentAndChild(
        HttpClient http,
        string workDir)
    {
        var parent = CreateSession(http, workDir);
        var child = CreateSession(http, workDir);
        typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(child, 1);
        parent.RestoreRegisteredSubagent(child);
        return (parent, child);
    }

    private static List<DysonAgentTurn> DrainQueue(DysonAgentSession session)
    {
        var turns = new List<DysonAgentTurn>();
        while (session.TryDequeuePendingTurn(out var turn))
            turns.Add(turn);
        return turns;
    }

    private static DysonAgentTurn Normal(string instruction) => DysonAgentSession.CreateNormalTurn(instruction);

    private static DysonAgentTurn Inject(string body) =>
        Normal(DysonQueuedTurnAfterSummary.InjectedSubagentPromptPrefix + " Follow them.\n\n" + body);

    private static DysonAgentTurn Kind(DysonAgentTurnKind kind) =>
        new() { Kind = kind, Instruction = kind.ToString(), StartedUtc = DateTime.UtcNow };

    private static DysonToolCall Call(string id, string name, string args, int stage = 0) =>
        new() { CallId = id, ToolName = name, Stage = stage, ArgumentsJson = args };

    private static DysonToolCallResult Result(DysonToolCall call, bool ends = false, bool isError = false) =>
        new()
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = isError,
            Content = "ok",
            EndsCurrentTurn = ends,
        };

    private static OpenAiCompatibleAgentSession CreateSession(HttpClient http, string workDir) =>
        new(DysonAgentModes.Work, new DysonAgentSessionConfig(), CreateProvider(), http, workDir);

    private static OpenAiCompatibleAgentProvider CreateProvider()
    {
        var entity = new DysonModelProviderEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "test",
            ProviderKind = DysonProviderKinds.OpenAICompatible,
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = "sk-test",
            OpenAiApiMode = DysonOpenAiApiModes.Completions,
        };
        return new OpenAiCompatibleAgentProvider(
            entity,
            new DysonModelSlugEntity
            {
                Id = Guid.NewGuid(),
                ProviderId = entity.Id,
                Slug = "gpt-test",
                DisplayAlias = "gpt-test",
                Provider = entity,
            });
    }

    private static string TextChunk(string jsonEscapedText) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"{{{jsonEscapedText}}}"}}]}""";

    private static string ToolCallChunk(int index, string callId, string name, string args) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":{{{index}}},"id":"{{{callId}}}","type":"function","function":{"name":"{{{name}}}","arguments":"{{{args}}}"}}]},"finish_reason":"tool_calls"}]}""";

    private static HttpResponseMessage Sse(params string[] chunks)
    {
        var sb = new StringBuilder();
        foreach (var chunk in chunks)
            sb.Append("data: ").Append(chunk).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream"),
        };
    }

    private static string CreateWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dyson-plan552-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string workDir)
    {
        try
        {
            Directory.Delete(workDir, recursive: true);
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    private sealed class ScriptedHandler(IReadOnlyList<Func<HttpResponseMessage>> responses) : HttpMessageHandler
    {
        private int _index;

        public int PostCount { get; private set; }

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            PostCount++;
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return _index < responses.Count
                ? responses[_index++]()
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("no more scripted responses"),
                };
        }
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession(string mode = DysonAgentModes.Work) : DysonAgentSession(
        mode,
        new DysonAgentSessionConfig(),
        new StubProvider())
    {
        private readonly List<DysonAgentTurn> _prompted = [];

        public void RegisterForTest(DysonAgentSession child) => RegisterSubagent(child);

        public void ConfigureRootForTest() => ConfigureRootInterAgentTools();

        public void AddTurnForTest(DysonAgentTurn turn) => AddTurn(turn);

        public DysonAgentTurn[] PromptedSnapshot()
        {
            lock (_prompted)
                return [.. _prompted];
        }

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
        {
            lock (_prompted)
                _prompted.Add(turn);
            AddTurn(turn);
            return Task.FromResult(VoidResult<string>.Success);
        }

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
}
