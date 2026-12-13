using DysonHarness;

namespace Harness.Tests;

/// <summary>Root Meta Agent PostMessageReminder trigger: scope gates, walk-back, once per user turn.</summary>
public class DysonPostMessageReminderFlowTests
{
    private const string Posted = "PostConversationMessage";

    [Fact]
    public void Reported_case_without_a_post_gets_a_reminder()
    {
        var session = Meta();
        session.AddTurnForTest(User("how is it going?", "MessageMetaAgentDrone", "UpdateUserQuestion", "UpdateTodo"));

        Assert.True(DysonPostMessageReminderFlow.TryCreate(session, false, out var reminder));
        Assert.Equal(DysonAgentTurnKind.PostMessageReminder, reminder!.Kind);
        Assert.Equal(DysonPostMessageReminderFlow.Instruction, reminder.Instruction);
    }

    [Theory]
    [InlineData("PostConversationMessage")]
    [InlineData("PostUserQuestion")]
    [InlineData("RenderA2ui")]
    [InlineData("RequestSecureData")]
    public void A_completed_post_needs_no_reminder(string tool)
    {
        var session = Meta();
        session.AddTurnForTest(User("hi", tool));

        Assert.False(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void A_hud_only_turn_still_gets_a_reminder_but_a_chat_surface_does_not()
    {
        var hudOnly = Meta();
        hudOnly.AddTurnForTest(RenderTurn(DysonMetaHud.SurfaceId));
        Assert.True(DysonPostMessageReminderFlow.TryCreate(hudOnly, false, out _));

        var chat = Meta();
        chat.AddTurnForTest(RenderTurn("status"));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(chat, false, out _));
    }

    [Theory]
    [InlineData("MessageVoiceModeSidecar")]
    [InlineData("RenderHtmlVisualization")]
    [InlineData("RespondToSubagentEvent")]
    public void Non_post_tools_still_get_a_reminder(string tool)
    {
        var session = Meta();
        session.AddTurnForTest(User("hi", tool));

        Assert.True(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void A_failed_post_gets_a_reminder()
    {
        var session = Meta();
        session.AddTurnForTest(WithCalls(DysonAgentSession.CreateNormalTurn("hi"), (Posted, DysonToolCallStatus.Failed, false)));

        Assert.True(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void An_error_result_is_not_a_post()
    {
        var session = Meta();
        session.AddTurnForTest(WithCalls(
            DysonAgentSession.CreateNormalTurn("hi"),
            (Posted, DysonToolCallStatus.Completed, true)));

        Assert.True(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Theory]
    [InlineData(DysonAgentTurnKind.SubagentReportProcessing)]
    [InlineData(DysonAgentTurnKind.ParentEvent)]
    [InlineData(DysonAgentTurnKind.ShellExited)]
    [InlineData(DysonAgentTurnKind.ChildReportReminder)]
    [InlineData(DysonAgentTurnKind.TaskEndReflect)]
    public void Boundary_turns_get_no_reminder(DysonAgentTurnKind kind)
    {
        var session = Meta();
        session.AddTurnForTest(Done(new DysonAgentTurn { Kind = kind, Instruction = "x" }));

        Assert.False(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void Pipeline_turn_gets_no_reminder()
    {
        var session = Meta();
        session.AddTurnForTest(Done(DysonAgentSession.CreateNormalTurn(DysonInjectedUserComments.PipelineMarker + "\n\nCI green")));

        Assert.False(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void Scope_gates_block_the_reminder()
    {
        var work = new StubSession(DysonAgentModes.Work);
        work.AddTurnForTest(User("hi"));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(work, false, out _));

        var sidecar = new StubSession(DysonAgentModes.VoiceSidecar);
        sidecar.AddTurnForTest(User("hi"));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(sidecar, false, out _));

        var parent = Meta();
        var child = new StubSession(DysonAgentModes.MetaAgent);
        parent.RegisterForTest(child);
        child.AddTurnForTest(User("hi"));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(child, false, out _));

        var queued = Meta();
        queued.AddTurnForTest(User("hi"));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(queued, hasQueuedFollowUp: true, out _));

        var pending = Meta();
        pending.AddTurnForTest(User("hi"));
        pending.EnqueuePendingTurn(DysonAgentSession.CreateNormalTurn("next"));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(pending, false, out _));
    }

    [Fact]
    public void Interrupted_and_soft_paused_turns_get_no_reminder()
    {
        var interrupted = Meta();
        var turn = User("hi");
        turn.InterruptionReason = DysonTurnInterruptionReasons.ApplicationRestart;
        interrupted.AddTurnForTest(turn);
        Assert.False(DysonPostMessageReminderFlow.TryCreate(interrupted, false, out _));

        var paused = Meta();
        var pausedTurn = User("hi");
        pausedTurn.AgentTitle = OpenAiCompatibleAgentSession.ToolRoundsPausedTitle;
        paused.AddTurnForTest(pausedTurn);
        Assert.False(DysonPostMessageReminderFlow.TryCreate(paused, false, out _));

        // End-of-turn compaction after a soft pause: the paused turn is no longer the newest.
        var compacted = Meta();
        var pausedAnchor = User("hi");
        pausedAnchor.AgentTitle = OpenAiCompatibleAgentSession.ToolRoundsPausedTitle;
        compacted.AddTurnForTest(pausedAnchor);
        compacted.AddTurnForTest(Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.FullSummarize }));
        compacted.AddTurnForTest(Done(DysonCompactionFlow.CreateContinuationTurn()));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(compacted, false, out _));
    }

    [Fact]
    public void Once_per_user_turn_even_with_a_trailing_display_info()
    {
        var session = Meta();
        session.AddTurnForTest(User("hi"));
        session.AddTurnForTest(Done(DysonPostMessageReminderFlow.CreateTurn()));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(session, false, out _));

        session.AddTurnForTest(Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "x" }));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void A_trailing_display_info_is_stepped_over()
    {
        var session = Meta();
        session.AddTurnForTest(User("hi", "UpdateTodo"));
        session.AddTurnForTest(Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "x" }));

        Assert.True(DysonPostMessageReminderFlow.TryCreate(session, false, out _));
    }

    [Fact]
    public void Compaction_spans_the_user_turn()
    {
        var silent = Meta();
        silent.AddTurnForTest(User("hi"));
        silent.AddTurnForTest(Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.FullSummarize }));
        silent.AddTurnForTest(Done(DysonCompactionFlow.CreateContinuationTurn()));
        Assert.True(DysonPostMessageReminderFlow.TryCreate(silent, false, out _));

        var posted = Meta();
        posted.AddTurnForTest(User("hi", Posted));
        posted.AddTurnForTest(Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.FullSummarize }));
        posted.AddTurnForTest(Done(DysonCompactionFlow.CreateContinuationTurn()));
        Assert.False(DysonPostMessageReminderFlow.TryCreate(posted, false, out _));
    }

    [Fact]
    public void A_user_comment_makes_a_report_turn_a_user_turn()
    {
        var comment = Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.SubagentReportProcessing, Instruction = "r" });
        comment.RestoreReasoningLog([new DysonReasoningSegment(DysonReasoningSegmentKind.UserComment, "status?", 0)]);
        var session = Meta();
        session.AddTurnForTest(comment);
        Assert.True(DysonPostMessageReminderFlow.TryCreate(session, false, out _));

        var pipeline = Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.SubagentReportProcessing, Instruction = "r" });
        pipeline.RestoreReasoningLog([
            new DysonReasoningSegment(
                DysonReasoningSegmentKind.UserComment, "ci", 0, Marker: DysonInjectedUserComments.PipelineMarker)]);
        var other = Meta();
        other.AddTurnForTest(pipeline);
        Assert.False(DysonPostMessageReminderFlow.TryCreate(other, false, out _));
    }

    [Fact]
    public async Task Reminder_after_a_user_turn_still_lets_task_end_reflection_fire()
    {
        Assert.True(DysonTaskLifecycleFlow.IsTaskEndReflectionTriggerKind(DysonAgentTurnKind.PostMessageReminder));

        var session = Meta();
        Assert.True((await session.CreateTodoAsync("t1", "Open")).IsSuccess);
        session.AddTurnForTest(User("hi"));
        session.AddTurnForTest(Done(DysonPostMessageReminderFlow.CreateTurn()));

        Assert.Equal(
            DysonTaskLifecycleKind.TaskEndReflectionRequired,
            session.EvaluateTaskLifecycle(hasActiveDescendant: false).Kind);
    }

    private static StubSession Meta() => new(DysonAgentModes.MetaAgent);

    private static DysonAgentTurn User(string text, params string[] tools) =>
        WithCalls(
            DysonAgentSession.CreateNormalTurn(text),
            [.. tools.Select(t => (t, DysonToolCallStatus.Completed, false))]);

    private static DysonAgentTurn Done(DysonAgentTurn turn) => WithCalls(turn);

    /// <summary>A user turn whose only call is a completed RenderA2ui on <paramref name="surfaceId"/>.</summary>
    private static DysonAgentTurn RenderTurn(string surfaceId)
    {
        var turn = DysonAgentSession.CreateNormalTurn("hi");
        turn.ToolCalls.Add(new DysonToolCall
        {
            CallId = "r0",
            ToolName = "RenderA2ui",
            Stage = 0,
            ArgumentsJson = DysonMetaHudTests.HudArgs(surfaceId),
        });
        turn.RestoreTrackedCalls([
            new DysonPersistedTrackedToolCall
            {
                CallId = "r0",
                Status = DysonToolCallStatus.Completed,
                Result = new DysonToolCallResult { CallId = "r0", ToolName = "RenderA2ui", Stage = 0, IsError = false },
            },
        ]);
        turn.CompletedUtc = DateTime.UtcNow;
        return turn;
    }

    private static DysonAgentTurn WithCalls(
        DysonAgentTurn turn,
        params (string Tool, DysonToolCallStatus Status, bool IsError)[] calls)
    {
        var rows = new List<DysonPersistedTrackedToolCall>();
        for (var i = 0; i < calls.Length; i++)
        {
            var id = $"c{i}";
            turn.ToolCalls.Add(new DysonToolCall { CallId = id, ToolName = calls[i].Tool, Stage = 0 });
            rows.Add(new DysonPersistedTrackedToolCall
            {
                CallId = id,
                Status = calls[i].Status,
                Result = new DysonToolCallResult
                {
                    CallId = id,
                    ToolName = calls[i].Tool,
                    Stage = 0,
                    IsError = calls[i].IsError || calls[i].Status == DysonToolCallStatus.Failed,
                },
            });
        }

        turn.RestoreTrackedCalls(rows);
        turn.CompletedUtc = DateTime.UtcNow;
        return turn;
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession(string mode) : DysonAgentSession(
        mode,
        new DysonAgentSessionConfig(),
        new StubProvider())
    {
        public void AddTurnForTest(DysonAgentTurn turn) => AddTurn(turn);

        public void RegisterForTest(DysonAgentSession child) => RegisterSubagent(child);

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
}
