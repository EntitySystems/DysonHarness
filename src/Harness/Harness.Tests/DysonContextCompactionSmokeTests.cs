using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

using DysonHarness;

using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>
/// Live context compactor over the OpenAI-compatible Completions tool loop: live counter, both trip points,
/// the continuation guard, bus and null-bus trip paths, sub-agent exclusions, the post-compaction chip value,
/// the durable pending marker (restart, prompt-start read, failed summary), end-of-turn compaction, and the
/// untrimmed summary.
/// Limits are in <c>DysonDropContextTests</c> / <c>DysonMetaAgentContextCapTests</c>; the reasoning setting in
/// <c>OpenAiToolRoundReplayTests</c>.
/// </summary>
public class DysonContextCompactionSmokeTests
{
    [Fact]
    public async Task TripBeforeSend_NoBus_PausesSummarizesAndQueuesContinuation()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([() => Sse(TextChunk("# Session summary: smoke\\n\\n## Goal\\nKeep going"))]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 50;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, session.Turns.Count);
            Assert.Equal("Paused for context compaction", session.Turns[0].AgentTitle);
            Assert.True(result.IsSuccess, result.IsError ? result.Error + " | logs: " + string.Join(" || ", session.SnapshotLog()) : "");
            Assert.Contains("Keep going", session.Turns[1].AssistantText, StringComparison.Ordinal);
            Assert.True(session.TryDequeuePendingTurn(out var next));
            Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
            Assert.Equal(0, session.LiveContextTokens);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task TripAfterResponse_Bus_RunsToolsThenCompactsOnce()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    ToolCallChunk("call_1", "NoSuchSmokeTool", "{}"),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":2000000,"completion_tokens":10}}"""),
                () => Sse(TextChunk("# Session summary: smoke\\n\\n## Next\\nResume")),
            ]);
            using var http = new HttpClient(handler);
            using var bus = new DysonMessageBus();
            var session = CreateSession(http, workDir, bus);
            var persistenceId = Guid.NewGuid();
            SetPersistenceId(session, persistenceId);
            session.MaxTargetContextTokens = 1_000_000;

            var limitEvents = new List<DysonSessionContextLimitReachedEvent>();
            var tokenEvents = new List<DysonSessionContextTokensChangedEvent>();
            using var limitSub = bus.Subscribe<DysonSessionContextLimitReachedEvent>(
                DysonBusScopes.Wildcard, limitEvents.Add).Value;
            using var tokenSub = bus.Subscribe<DysonSessionContextTokensChangedEvent>(
                DysonBusScopes.Wildcard, tokenEvents.Add).Value;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            var interrupted = session.Turns[0];
            Assert.Single(interrupted.ToolCalls);
            Assert.Equal("Paused for context compaction", interrupted.AgentTitle);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, session.Turns[^1].Kind);
            var trip = Assert.Single(limitEvents);
            Assert.Equal(persistenceId, trip.PersistenceId);
            Assert.Equal(interrupted.Id, trip.TurnId);
            Assert.Contains(tokenEvents, e => e.Tokens == 2_000_010);
            Assert.True(session.TryDequeuePendingTurn(out var next));
            Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task SummaryOverModelWindow_FallsBackToTrimmedSummarizer()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"error":{"code":"context_length_exceeded","message":"This model's maximum context length is 100 tokens."}}""",
                        Encoding.UTF8,
                        "application/json"),
                },
                () => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"id":"s1","choices":[{"index":0,"message":{"role":"assistant","content":"Fallback summary body"}}]}""",
                        Encoding.UTF8,
                        "application/json"),
                },
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 50;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Contains("do the thing", handler.Bodies[1], StringComparison.Ordinal);
            Assert.Contains("under about 35,000 tokens", handler.Bodies[1], StringComparison.Ordinal);
            var summary = session.Turns[^1];
            Assert.Equal(DysonAgentTurnKind.FullSummarize, summary.Kind);
            Assert.Contains("Fallback summary body", summary.AssistantText, StringComparison.Ordinal);
            Assert.True(session.TryDequeuePendingTurn(out _));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task LiveCounter_GrowsEveryHopWithInFlightRounds_AndUsesProviderUsage()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(ToolCallChunk("call_1", "NoSuchSmokeTool", "{}")),
                () => Sse(ToolCallChunk("call_2", "NoSuchSmokeTool", "{}")),
                () => Sse(
                    TextChunk("done"),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":900,"completion_tokens":7}}"""),
            ]);
            using var http = new HttpClient(handler);
            using var bus = new DysonMessageBus();
            var session = CreateSession(http, workDir, bus);
            SetPersistenceId(session, Guid.NewGuid());
            session.MaxTargetContextTokens = 0;
            var tokens = new List<int>();
            using var sub = bus.Subscribe<DysonSessionContextTokensChangedEvent>(
                DysonBusScopes.Wildcard, e => tokens.Add(e.Tokens)).Value;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(3, handler.PostCount);
            Assert.Contains("call_1", handler.Bodies[2], StringComparison.Ordinal);
            Assert.Contains("call_2", handler.Bodies[2], StringComparison.Ordinal);
            // Three requests and three responses; every hop before the usage-backed reply grows.
            Assert.Equal(6, tokens.Count);
            for (var i = 1; i < tokens.Count - 1; i++)
                Assert.True(tokens[i] > tokens[i - 1], $"hop {i}: {tokens[i]} <= {tokens[i - 1]}");
            Assert.Equal(907, tokens[^1]);
            Assert.Single(session.Turns);
            Assert.False(session.TryDequeuePendingTurn(out _));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task TripBeforeSend_HostApplyExcludesEarlierTurnsAndPublishesPostCompactionSize()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(TextChunk("first done")),
                () => Sse(TextChunk("# Session summary: smoke\\n\\n## Next\\nResume")),
            ]);
            using var http = new HttpClient(handler);
            using var bus = new DysonMessageBus();
            var session = CreateSession(http, workDir, bus);
            SetPersistenceId(session, Guid.NewGuid());
            session.MaxTargetContextTokens = 0;
            Assert.True((await session.PromptAsync("# Task\n\nfirst")).IsSuccess);

            session.MaxTargetContextTokens = 50;
            var result = await session.PromptAsync("# Task\n\nsecond");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Equal(3, session.Turns.Count);
            var summary = session.Turns[^1];
            Assert.Equal(DysonAgentTurnKind.FullSummarize, summary.Kind);
            Assert.True(session.TryDequeuePendingTurn(out var next));
            Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));

            var before = session.EstimateOutgoingContextTokens();
            var published = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = bus.Subscribe<DysonSessionContextTokensChangedEvent>(
                DysonBusScopes.Wildcard, e => published.TrySetResult(e.Tokens)).Value;

            // What the root host does after the prompt returns with FullSummarize last.
            var dropped = DysonFullSummarizeFlow.ApplyAfterCompletion(session, summary);

            Assert.Equal(new[] { session.Turns[0].Id, session.Turns[1].Id }, dropped.Select(t => t.Id));
            Assert.False(summary.IsExcludedFromContext);
            var after = await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(session.EstimateOutgoingContextTokens(), after);
            Assert.True(after < before, $"post-compaction {after} must be under pre-compaction {before}");
            Assert.Equal(after, session.LiveContextTokens);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task CompactionContinuation_SendsFirstRequestOverLimit_TripsAfterFirstToolRound()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(ToolCallChunk("call_1", "NoSuchSmokeTool", "{}")),
                () => Sse(TextChunk("# Session summary: smoke\\n\\n## Next\\nResume")),
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 50;

            var result = await session.PromptHarnessTurnAsync(DysonCompactionFlow.CreateContinuationTurn());

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Contains("Resume the interrupted task", handler.Bodies[0], StringComparison.Ordinal);
            Assert.Contains("Context compaction", handler.Bodies[1], StringComparison.Ordinal);
            var continuation = session.Turns[0];
            Assert.Single(continuation.ToolCalls);
            Assert.Equal("Paused for context compaction", continuation.AgentTitle);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, session.Turns[1].Kind);
            Assert.True(session.TryDequeuePendingTurn(out var next));
            Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
            Assert.Single(session.SnapshotLog(), l => l.Contains("over the limit before its first tool round", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public void CanCompact_ExcludesExploreAndSummary_ContinuationOnlyAfterAToolRound()
    {
        using var http = new HttpClient();
        var work = CreateSession(http, Path.GetTempPath());
        var explore = CreateSession(http, Path.GetTempPath(), mode: DysonAgentModes.Explore);
        var normal = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
        var continuation = DysonCompactionFlow.CreateContinuationTurn();

        Assert.True(DysonCompactionFlow.CanCompact(work, normal));
        Assert.False(DysonCompactionFlow.CanCompact(explore, normal));
        Assert.False(DysonCompactionFlow.CanCompact(work, DysonCompactionFlow.CreateSummaryTurn(DysonAgentModes.Work)));
        Assert.False(DysonCompactionFlow.CanCompact(work, continuation));
        continuation.ToolRoundCallCounts.Add(1);
        Assert.True(DysonCompactionFlow.CanCompact(work, continuation));
        Assert.False(DysonCompactionFlow.IsCompactionContinuation(
            DysonAgentSession.CreateNormalTurn(DysonCompactionFlow.ContinuationInstruction)));

        // A continuation with an appended todo block is still the compaction continuation (loop guard).
        var withTodos = DysonCompactionFlow.ContinuationInstruction + "\n\nYour todo list when this resume was queued:";
        var todoContinuation = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Continuation,
            Instruction = withTodos,
            StartedUtc = DateTime.UtcNow,
        };
        Assert.True(DysonCompactionFlow.IsCompactionContinuation(todoContinuation));
        Assert.False(DysonCompactionFlow.CanCompact(work, todoContinuation));
        Assert.False(DysonCompactionFlow.IsCompactionContinuation(DysonAgentSession.CreateNormalTurn(withTodos)));
    }

    [Fact]
    public void CanCompact_respects_CanTriggerSummarize()
    {
        using var http = new HttpClient();
        var work = CreateSession(http, Path.GetTempPath());
        work.MaxTargetContextTokens = 1_000;
        var reporting = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow, CanTriggerSummarize = false };
        Assert.False(DysonCompactionFlow.CanCompact(work, reporting));

        // A flagged turn never trips.
        work.ReportLiveContextTokens(reporting, 5_000);
        Assert.False(work.IsCompactionPending);
        Assert.False(work.IsCompactionRequested(reporting));

        // A trip recorded before the flag flipped stays pending, but the safe points no longer stop for it.
        var tripped = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
        work.ReportLiveContextTokens(tripped, 6_000);
        Assert.True(work.IsCompactionRequested(tripped));
        tripped.CanTriggerSummarize = false;
        Assert.False(work.IsCompactionRequested(tripped));
        Assert.True(work.IsCompactionPending);
    }

    [Fact]
    public async Task Root_meta_agent_continuation_has_no_todo_block_but_meta_agent_drone_does()
    {
        using var http = new HttpClient();
        var root = CreateSession(http, Path.GetTempPath(), mode: DysonAgentModes.MetaAgent);
        var drone = CreateSession(http, Path.GetTempPath(), mode: DysonAgentModes.MetaAgentDrone);
        foreach (var s in new DysonAgentSession[] { root, drone })
        {
            var created = await s.CreateTodoAsync("t1", "Ship it", DysonSessionTodoStatus.Ongoing);
            Assert.True(created.IsSuccess, created.IsError ? created.Error : "");
            DysonCompactionFlow.QueueFreshContinuationIfNeeded(s, resume: true);
        }

        Assert.True(root.TryDequeuePendingTurn(out var rootTurn));
        Assert.True(drone.TryDequeuePendingTurn(out var droneTurn));

        Assert.Equal(DysonCompactionFlow.ContinuationInstruction, rootTurn.Instruction);
        Assert.DoesNotContain("[t1]", rootTurn.Instruction, StringComparison.Ordinal);
        Assert.StartsWith(DysonCompactionFlow.ContinuationInstruction, droneTurn.Instruction, StringComparison.Ordinal);
        Assert.Contains("In progress:", droneTurn.Instruction, StringComparison.Ordinal);
        Assert.Contains("- [t1] Ship it", droneTurn.Instruction, StringComparison.Ordinal);
        Assert.True(DysonCompactionFlow.IsCompactionContinuation(rootTurn));
        Assert.True(DysonCompactionFlow.IsCompactionContinuation(droneTurn));
        Assert.True(droneTurn.AfterSummaryResume);
    }

    [Fact]
    public void ReportLiveContextTokens_BusHandlerTripsOncePerTurn_NullBusSetsFlag_OffNever()
    {
        using var http = new HttpClient();
        using var bus = new DysonMessageBus();
        var session = CreateSession(http, Path.GetTempPath(), bus);
        SetPersistenceId(session, Guid.NewGuid());
        session.MaxTargetContextTokens = 100;
        var trips = new List<DysonSessionContextLimitReachedEvent>();
        using var sub = bus.Subscribe<DysonSessionContextLimitReachedEvent>(DysonBusScopes.Wildcard, trips.Add).Value;
        using var watch = session.WatchContextLimit();
        Assert.NotNull(watch);
        var turn = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };

        session.ReportLiveContextTokens(turn, 100);
        Assert.False(session.IsCompactionRequested(turn));
        session.ReportLiveContextTokens(turn, 150);
        Assert.True(session.IsCompactionRequested(turn));
        session.ReportLiveContextTokens(turn, 400);
        Assert.Equal(turn.Id, Assert.Single(trips).TurnId);
        Assert.Equal(150, trips[0].Tokens);
        Assert.Equal(100, trips[0].Limit);

        var off = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
        session.MaxTargetContextTokens = 0;
        session.ReportLiveContextTokens(off, 10_000_000);
        Assert.False(session.IsCompactionRequested(off));
        Assert.Single(trips);

        var noBus = CreateSession(http, Path.GetTempPath());
        noBus.MaxTargetContextTokens = 100;
        Assert.Null(noBus.WatchContextLimit());
        var direct = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
        noBus.ReportLiveContextTokens(direct, 150);
        Assert.True(noBus.IsCompactionRequested(direct));
    }

    [Theory]
    [InlineData(DysonAgentModes.Work, 0)]
    [InlineData(DysonAgentModes.Explore, 50)]
    public async Task LimitOffOrExplore_NeverCompacts(string mode, int limit)
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([() => Sse(TextChunk("done"))]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir, mode: mode);
            session.MaxTargetContextTokens = limit;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(1, handler.PostCount);
            var turn = Assert.Single(session.Turns);
            Assert.NotEqual("Paused for context compaction", turn.AgentTitle);
            Assert.False(session.TryDequeuePendingTurn(out _));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task SubagentCompaction_ExcludesEarlierTurnsAndRaisesTurnUpdatedForPersistence()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
                [() => Sse(TextChunk("# Session summary: child\\n\\n## Next\\nResume"))]);
            using var http = new HttpClient(handler);
            var parent = CreateSession(http, workDir);
            var child = CreateSession(http, workDir);
            typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(child, 1);
            parent.RestoreRegisteredSubagent(child);
            Assert.Same(parent, child.Parent);
            child.MaxTargetContextTokens = 50;
            var updated = new List<DysonAgentTurn>();
            child.TurnUpdated += (_, t) => updated.Add(t);

            var result = await child.PromptAsync("# Task\n\nchild work");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            var interrupted = child.Turns[0];
            var summary = child.Turns[^1];
            Assert.Equal(DysonAgentTurnKind.FullSummarize, summary.Kind);
            Assert.True(interrupted.IsExcludedFromContext);
            Assert.False(summary.IsExcludedFromContext);
            Assert.Equal(new[] { interrupted.Id, summary.Id }, updated.Select(t => t.Id));
            Assert.True(DysonTurnPersistence.ToEntity(interrupted, Guid.NewGuid(), 0).IsExcludedFromContext);
            Assert.True(child.TryDequeuePendingTurn(out var next));
            Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task Child_with_active_worker_finishes_plain_reply_without_report_nudge()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([() => Sse(TextChunk("Waiting for my worker."))]);
            using var http = new HttpClient(handler);
            var parent = CreateSession(http, workDir, mode: DysonAgentModes.MetaAgent);
            var drone = CreateSession(http, workDir, mode: DysonAgentModes.MetaAgentDrone);
            var worker = CreateSession(http, workDir, mode: DysonAgentModes.Drone);
            typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(drone, 1);
            typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(worker, 1);
            parent.RestoreRegisteredSubagent(drone);
            drone.RestoreRegisteredSubagent(worker);

            var result = await drone.PromptAsync("# Task\n\ncoordinate");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(1, handler.PostCount);
            Assert.Equal("Waiting for my worker.", drone.Turns[^1].AssistantText);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public void ReportLiveContextTokens_SetsFlagWithoutSubscriberAndWithThrowingHandler()
    {
        using var http = new HttpClient();
        using var bus = new DysonMessageBus();

        var unsubscribed = CreateSession(http, Path.GetTempPath(), bus);
        SetPersistenceId(unsubscribed, Guid.NewGuid());
        unsubscribed.MaxTargetContextTokens = 100;
        var first = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
        unsubscribed.ReportLiveContextTokens(first, 150);
        Assert.True(unsubscribed.IsCompactionRequested(first));

        var throwing = CreateSession(http, Path.GetTempPath(), bus);
        var persistenceId = Guid.NewGuid();
        SetPersistenceId(throwing, persistenceId);
        throwing.MaxTargetContextTokens = 100;
        using var sub = bus.Subscribe<DysonSessionContextLimitReachedEvent>(
            DysonBusScopes.Session(persistenceId),
            _ => throw new InvalidOperationException("handler boom")).Value;
        var second = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
        throwing.ReportLiveContextTokens(second, 150);
        Assert.True(throwing.IsCompactionRequested(second));
    }

    [Fact]
    public async Task Trip_PersistsMarker_RestartLoadsIt_AndCompactsBeforeFirstSend()
    {
        var workDir = CreateWorkDir();
        var (accessor, dbPath) = DysonTempDb.OpenFileAccessor();
        try
        {
            var store = DysonTempDb.Sessions(accessor);
            var sessionId = await CreateSessionRowAsync(store);
            using (var deadHttp = new HttpClient(new ScriptedHandler([])))
            {
                // Process 1 trips mid-turn, then dies before it can pause.
                var before = await LoadAsync(store, sessionId, deadHttp, workDir);
                before.MaxTargetContextTokens = 100;
                var tripped = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, StartedUtc = DateTime.UtcNow };
                before.ReportLiveContextTokens(tripped, 150);
                await before.CompactionMarkerWrites;
                Assert.Equal(tripped.Id, (await store.GetCompactionPendingTurnIdAsync(sessionId)).Value);
            }

            var handler = new ScriptedHandler(
            [
                () => Sse(TextChunk("# Session summary: restart\\n\\n## Next\\nAnswer the prompt")),
                () => Sse(TextChunk("answered")),
            ]);
            using var http = new HttpClient(handler);
            var after = await LoadAsync(store, sessionId, http, workDir);
            Assert.True(after.IsCompactionPending);
            after.MaxTargetContextTokens = 0;

            var result = await after.PromptAsync("# Task\n\nnext prompt");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Contains("Context compaction", handler.Bodies[0], StringComparison.Ordinal);
            Assert.DoesNotContain("next prompt", handler.Bodies[0], StringComparison.Ordinal);
            Assert.Contains("next prompt", handler.Bodies[1], StringComparison.Ordinal);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, after.Turns[0].Kind);
            Assert.Equal("answered", after.Turns[1].AssistantText);
            Assert.False(after.TryDequeuePendingTurn(out _));
            Assert.False(after.IsCompactionPending);
            await after.CompactionMarkerWrites;
            Assert.Null((await store.GetCompactionPendingTurnIdAsync(sessionId)).Value);
        }
        finally
        {
            TryDelete(workDir);
            TryDeleteDb(dbPath);
        }
    }

    [Fact]
    public async Task PromptStart_ReadsDbMarkerNotInMemory_AndCompactsFirst()
    {
        var workDir = CreateWorkDir();
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        try
        {
            var store = DysonTempDb.Sessions(accessor);
            var sessionId = await CreateSessionRowAsync(store);
            var handler = new ScriptedHandler(
            [
                () => Sse(TextChunk("# Session summary: db\\n\\n## Next\\nGo")),
                () => Sse(TextChunk("answered")),
            ]);
            using var http = new HttpClient(handler);
            var session = await LoadAsync(store, sessionId, http, workDir);
            session.MaxTargetContextTokens = 0;
            Assert.False(session.IsCompactionPending);
            var written = await store.UpdateSessionMetaAsync(new DysonSessionMetaUpdate
            {
                SessionId = sessionId,
                UpdateCompactionPending = true,
                CompactionPendingTurnId = Guid.NewGuid(),
            });
            Assert.True(written.IsSuccess);

            var result = await session.PromptAsync("# Task\n\nnext prompt");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Contains("Context compaction", handler.Bodies[0], StringComparison.Ordinal);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, session.Turns[0].Kind);
            await session.CompactionMarkerWrites;
            Assert.Null((await store.GetCompactionPendingTurnIdAsync(sessionId)).Value);
        }
        finally
        {
            await connection.DisposeAsync();
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task FinalReplyOverLimit_CompactsAtTurnEnd_WithoutContinuation()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    TextChunk("# Done\\n\\nAll finished"),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":2000000,"completion_tokens":10}}"""),
                () => Sse(TextChunk("# Session summary: done\\n\\n## Status\\nFinished")),
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 1_000_000;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Equal(2, session.Turns.Count);
            Assert.Equal("Done", session.Turns[0].AgentTitle);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, session.Turns[1].Kind);
            Assert.False(session.TryDequeuePendingTurn(out _));
            Assert.False(session.IsCompactionPending);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task EndsCurrentTurnOverLimit_Compacts_AndReplacesQueuedTurnWithOneContinuation()
    {
        var workDir = CreateWorkDir();
        try
        {
            // ToolCallChunk interpolates verbatim into the SSE delta JSON: arguments arrive pre-escaped.
            const string startNewTurnArgs = """{\"promptInstructions\":\"next step\"}""";
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    ToolCallChunk("call_1", "StartNewTurn", startNewTurnArgs),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":2000000,"completion_tokens":10}}"""),
                () => Sse(TextChunk("# Session summary: ended\\n\\n## Next\\nnext step")),
            ]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 1_000_000;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.NotEqual("Paused for context compaction", session.Turns[0].AgentTitle);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, session.Turns[^1].Kind);
            // Root apply runs after the prompt returns. The queued StartNewTurn is dropped and
            // exactly one fresh compaction continuation replaces it.
            var dropped = DysonFullSummarizeFlow.ApplyAfterCompletion(session, session.Turns[^1]);
            Assert.NotEmpty(dropped);
            DysonCompactionFlow.QueueFreshContinuationIfNeeded(session, resume: false);
            Assert.True(session.TryDequeuePendingTurn(out var next));
            Assert.NotEqual("next step", next.Instruction);
            Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
            Assert.False(session.TryDequeuePendingTurn(out _));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task Accepted_submit_over_limit_does_not_summarize_at_turn_end()
    {
        var workDir = CreateWorkDir();
        try
        {
            const string reportArgs = """{\"summary\":\"done\"}""";
            var handler = new ScriptedHandler(
            [
                () => Sse(
                    ToolCallChunk("call_1", "SubmitSubagentReport", reportArgs),
                    """{"id":"c1","choices":[],"usage":{"prompt_tokens":2000000,"completion_tokens":10}}"""),
                () => Sse(TextChunk("# Session summary: must not run")),
            ]);
            using var http = new HttpClient(handler);
            var parent = CreateSession(http, workDir);
            var child = CreateSession(http, workDir);
            typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(child, 1);
            parent.RestoreRegisteredSubagent(child);
            child.MaxTargetContextTokens = 1_000_000;

            var result = await child.PromptAsync("# Task\n\nchild work");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(1, handler.PostCount);
            Assert.DoesNotContain(child.Turns, t => t.Kind == DysonAgentTurnKind.FullSummarize);
            Assert.Equal(DysonSessionStatus.Completed, child.Status);
            // The trip ran before the tool; its marker is kept for the next real prompt.
            Assert.True(child.IsCompactionPending);
            Assert.False(child.Turns[0].CanTriggerSummarize);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public void KeepAfterSummary_keeps_injects_users_and_external_events()
    {
        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterSummary(Normal(
            DysonQueuedTurnAfterSummary.InjectedSubagentPromptPrefix + " Follow them.\n\nkeep going")));
        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.SubagentReportProcessing)));
        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.ShellExited)));
        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.ParentEvent)));
        Assert.True(DysonQueuedTurnAfterSummary.KeepAfterSummary(Normal("please also rename the button")));
        var startNewTurn = Normal("next step");
        startNewTurn.FromStartNewTurn = true;
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(startNewTurn));

        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.RethinkToolUsage)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Normal(DysonRethinkToolUsageFlow.ResumeInstruction)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Normal(DysonExpandThoughtProcess.ContinuationPrompt)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Normal(DysonBeginBuildPlanFlow.ContinuationPrompt)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.TaskCompletionConfirm)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.ReportSummary)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.BugReview)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.ChildReportReminder)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.PostMessageReminder)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(DysonCompactionFlow.CreateContinuationTurn()));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.ExpandThoughtProcess)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.BeginBuildPlan)));
        Assert.False(DysonQueuedTurnAfterSummary.KeepAfterSummary(Kind(DysonAgentTurnKind.FullSummarize)));
    }

    private static DysonAgentTurn Normal(string instruction) => DysonAgentSession.CreateNormalTurn(instruction);

    private static DysonAgentTurn Kind(DysonAgentTurnKind kind) =>
        new()
        {
            Kind = kind,
            Instruction = kind.ToString(),
            StartedUtc = DateTime.UtcNow,
        };

    [Fact]
    public async Task LongSummary_IsNotTrimmed_AndInstructionCarriesTheGuideline()
    {
        var workDir = CreateWorkDir();
        try
        {
            var body = new string('x', 10_000);
            var handler = new ScriptedHandler([() => Sse(TextChunk("# Session summary: long\\n\\n" + body))]);
            using var http = new HttpClient(handler);
            var session = CreateSession(http, workDir);
            session.MaxTargetContextTokens = 50;

            var result = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Contains("under about 35,000 tokens (roughly 140,000 characters)", handler.Bodies[0], StringComparison.Ordinal);
            Assert.DoesNotContain("6,000", handler.Bodies[0], StringComparison.Ordinal);
            var summary = session.Turns[^1];
            DysonFullSummarizeFlow.ApplyAfterCompletion(session, summary);
            Assert.Equal(10_000, summary.AssistantText!.Count(c => c == 'x'));
            Assert.Contains("35,000 tokens", DysonTurnSummarizerPrompt.CompactionSystem, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task FailedSummary_KeepsMarker_SurfacesError_NextPromptRetries()
    {
        var workDir = CreateWorkDir();
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        try
        {
            var store = DysonTempDb.Sessions(accessor);
            var sessionId = await CreateSessionRowAsync(store);
            var handler = new ScriptedHandler(
            [
                () => new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """{"error":{"code":"invalid_request","message":"summary rejected"}}""",
                        Encoding.UTF8,
                        "application/json"),
                },
                () => Sse(TextChunk("# Session summary: retry\\n\\n## Next\\nGo")),
                () => Sse(TextChunk("answered")),
            ]);
            using var http = new HttpClient(handler);
            var session = await LoadAsync(store, sessionId, http, workDir);
            session.MaxTargetContextTokens = 50;

            var failed = await session.PromptAsync("# Task\n\ndo the thing");

            Assert.True(failed.IsError);
            Assert.Contains(DysonCompactionFlow.FailedTitle, failed.Error, StringComparison.Ordinal);
            Assert.Equal("Paused for context compaction", session.Turns[0].AgentTitle);
            var failedSummary = session.Turns[1];
            Assert.Equal(DysonCompactionFlow.FailedTitle, failedSummary.AgentTitle);
            Assert.True(failedSummary.IsExcludedFromContext);
            Assert.False(session.TryDequeuePendingTurn(out _));
            Assert.True(session.IsCompactionPending);
            await session.CompactionMarkerWrites;
            Assert.Equal(session.Turns[0].Id, (await store.GetCompactionPendingTurnIdAsync(sessionId)).Value);

            session.MaxTargetContextTokens = 0;
            var retried = await session.PromptAsync("# Task\n\nretry");

            Assert.True(retried.IsSuccess, retried.IsError ? retried.Error : "");
            Assert.Equal(3, handler.PostCount);
            Assert.Contains("Context compaction", handler.Bodies[1], StringComparison.Ordinal);
            Assert.DoesNotContain("summary request failed", handler.Bodies[1], StringComparison.Ordinal);
            Assert.Equal(DysonAgentTurnKind.FullSummarize, session.Turns[2].Kind);
            Assert.False(session.Turns[2].IsExcludedFromContext);
            Assert.Equal("answered", session.Turns[3].AssistantText);
            await session.CompactionMarkerWrites;
            Assert.Null((await store.GetCompactionPendingTurnIdAsync(sessionId)).Value);
        }
        finally
        {
            await connection.DisposeAsync();
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task TwoPausedTurns_ProduceOneSummaryAndOneContinuation()
    {
        using var http = new HttpClient(new ScriptedHandler([]));
        var session = CreateSession(http, Path.GetTempPath());
        var turns = TurnHistory(session);
        var a = Normal("report processing");
        var b = Normal("parent inject");
        turns.Add(a);
        turns.Add(b);

        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<VoidResult<string>> RunSummary(DysonAgentTurn summary, CancellationToken _)
        {
            Interlocked.Increment(ref calls);
            turns.Add(summary);
            started.SetResult();
            await release.Task;
            return VoidResult<string>.Success;
        }

        var runA = DysonCompactionFlow.RunAsync(session, a, resume: true, RunSummary, CancellationToken.None);
        await started.Task;
        Assert.True(session.IsSummaryInFlight);
        var runB = DysonCompactionFlow.RunAsync(session, b, resume: true, RunSummary, CancellationToken.None);
        Assert.False(runB.IsCompleted);
        Assert.Equal(1, calls);

        release.SetResult();
        var resultA = await runA;
        var resultB = await runB;

        Assert.True(resultA.IsSuccess, resultA.IsError ? resultA.Error : "");
        Assert.True(resultB.IsSuccess, resultB.IsError ? resultB.Error : "");
        Assert.Equal(1, calls);
        Assert.Single(session.Turns, t => t.Kind == DysonAgentTurnKind.FullSummarize);
        Assert.Contains(session.SnapshotLog(), l => l.Contains("summary already in flight", StringComparison.Ordinal));
        Assert.True(session.TryDequeuePendingTurn(out var next));
        Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
        Assert.False(session.TryDequeuePendingTurn(out _));
        Assert.False(session.IsSummaryInFlight);
        Assert.False(session.IsCompactionPending);
    }

    [Fact]
    public async Task AttachedPausedTurn_ResumesThroughOwnersContinuation()
    {
        using var http = new HttpClient(new ScriptedHandler([]));
        var session = CreateSession(http, Path.GetTempPath());
        var ended = Normal("ended over the limit");
        var paused = Normal("paused");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<VoidResult<string>> RunSummary(DysonAgentTurn _, CancellationToken __)
        {
            await release.Task;
            return VoidResult<string>.Success;
        }

        // Owner did not pause (root, no continuation of its own); the attached caller did.
        var owner = DysonCompactionFlow.RunAsync(session, ended, resume: false, RunSummary, CancellationToken.None);
        var attached = DysonCompactionFlow.RunAsync(session, paused, resume: true, RunSummary, CancellationToken.None);
        release.SetResult();
        Assert.True((await owner).IsSuccess);
        Assert.True((await attached).IsSuccess);

        Assert.True(session.TryDequeuePendingTurn(out var next));
        Assert.True(next.AfterSummaryResume);
        Assert.False(session.TryDequeuePendingTurn(out _));
    }

    [Fact]
    public async Task SummaryFailure_PropagatesToAttachedCaller()
    {
        using var http = new HttpClient(new ScriptedHandler([]));
        var session = CreateSession(http, Path.GetTempPath());
        var a = Normal("a");
        var b = Normal("b");
        var calls = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<VoidResult<string>> Fail(DysonAgentTurn _, CancellationToken __)
        {
            Interlocked.Increment(ref calls);
            await release.Task;
            return VoidResult<string>.AsError("provider down");
        }

        var runA = DysonCompactionFlow.RunAsync(session, a, resume: true, Fail, CancellationToken.None);
        var runB = DysonCompactionFlow.RunAsync(session, b, resume: true, Fail, CancellationToken.None);
        release.SetResult();
        var resultA = await runA;
        var resultB = await runB;

        Assert.True(resultA.IsError);
        Assert.True(resultB.IsError);
        Assert.Same(resultA, resultB);
        Assert.Contains("provider down", resultA.Error, StringComparison.Ordinal);
        Assert.Equal(1, calls);
        Assert.False(session.TryDequeuePendingTurn(out _));
        Assert.True(session.IsCompactionPending);
        Assert.False(session.IsSummaryInFlight);

        var retried = await DysonCompactionFlow.RunAsync(
            session,
            endedTurn: null,
            resume: false,
            (_, _) => Task.FromResult(VoidResult<string>.Success),
            CancellationToken.None);
        Assert.True(retried.IsSuccess);
        Assert.False(session.IsCompactionPending);
    }

    [Fact]
    public void QueueFreshContinuation_DoesNotDuplicate()
    {
        using var http = new HttpClient(new ScriptedHandler([]));
        var session = CreateSession(http, Path.GetTempPath());

        DysonCompactionFlow.QueueFreshContinuationIfNeeded(session, resume: true);
        DysonCompactionFlow.QueueFreshContinuationIfNeeded(session, resume: true);

        Assert.True(session.TryDequeuePendingTurn(out var next));
        Assert.True(DysonCompactionFlow.IsCompactionContinuation(next));
        Assert.False(session.TryDequeuePendingTurn(out _));
    }

    [Fact]
    public void TurnRanSince_SkipsAConcurrentTurnStillInFlight()
    {
        using var http = new HttpClient(new ScriptedHandler([]));
        var session = CreateSession(http, Path.GetTempPath());
        var turns = TurnHistory(session);
        turns.Add(Normal("before"));
        var before = session.Turns.Count;
        var ran = Normal("ran");
        var concurrent = Normal("still running");
        turns.Add(ran);
        turns.Add(concurrent);

        using (session.BeginInFlightPrompt(concurrent))
        {
            Assert.True(session.TryGetTurnRanSince(before, out var last));
            Assert.Same(ran, last);
        }

        Assert.True(session.TryGetTurnRanSince(before, out var newest));
        Assert.Same(concurrent, newest);
        Assert.True(session.TryGetTurnRanSince(session.Turns.Count, out var unchanged));
        Assert.Same(concurrent, unchanged);
    }

    private static List<DysonAgentTurn> TurnHistory(DysonAgentSession session) =>
        (List<DysonAgentTurn>)typeof(DysonAgentSession)
            .GetProperty("TurnHistory", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session)!;

    [Fact]
    public async Task SlugDefaultContextChange_UpdatesLiveSessionWithoutInterrupting()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        using var http = new HttpClient(new ScriptedHandler([]));
        using var bus = new DysonMessageBus();
        var slugId = Guid.NewGuid();
        var otherSlugId = Guid.NewGuid();
        var session = CreateSession(http, Path.GetTempPath(), bus, provider: CreateProvider(slugId, 200_000));
        var other = CreateSession(http, Path.GetTempPath(), bus, provider: CreateProvider(otherSlugId, 200_000));
        // CreateAsync copies this; the constructor does not.
        session.SlugDefaultMaxTargetContextTokens = 200_000;
        other.SlugDefaultMaxTargetContextTokens = 200_000;
        await using var runtime = new DysonSessionRuntime(
            DysonFixedLocalSubjectContext.Instance,
            sessions,
            new ContextChangeFactory(sessions, session, other),
            bus: bus);
        var workDirectoryId = Guid.NewGuid();
        var loaded = await runtime.CreateRootAsync(new DysonAgentSessionRuntimeCreateRequest
        {
            AgentMode = DysonAgentModes.Work,
            WorkDirectoryId = workDirectoryId,
        });
        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : "");
        var otherLoaded = await runtime.CreateRootAsync(new DysonAgentSessionRuntimeCreateRequest
        {
            AgentMode = DysonAgentModes.Work,
            WorkDirectoryId = workDirectoryId,
        });
        Assert.True(otherLoaded.IsSuccess, otherLoaded.IsError ? otherLoaded.Error : "");
        Assert.Same(session, loaded.Value);
        Assert.Same(other, otherLoaded.Value);

        var limits = new List<DysonSessionContextLimitReachedEvent>();
        using var limitSub = bus.Subscribe<DysonSessionContextLimitReachedEvent>(
            DysonBusScopes.Wildcard, limits.Add).Value;
        var status = session.Status;
        var turns = session.Turns.Count;

        bus.Publish(
            DysonBusScopes.Wildcard,
            new DysonSlugDefaultMaxTargetContextChangedEvent(slugId, 300_000));
        Assert.Equal(300_000, session.ResolveEffectiveMaxTargetContextTokens());
        Assert.Equal(status, session.Status);
        Assert.Equal(turns, session.Turns.Count);
        Assert.Empty(limits);

        bus.Publish(
            DysonBusScopes.Wildcard,
            new DysonSlugDefaultMaxTargetContextChangedEvent(slugId, 100_000));
        Assert.Equal(100_000, session.ResolveEffectiveMaxTargetContextTokens());
        Assert.Equal(status, session.Status);
        Assert.Equal(turns, session.Turns.Count);
        Assert.Empty(limits);
        Assert.Equal(200_000, other.ResolveEffectiveMaxTargetContextTokens());

        session.MaxTargetContextTokens = 50_000;
        bus.Publish(
            DysonBusScopes.Wildcard,
            new DysonSlugDefaultMaxTargetContextChangedEvent(slugId, 400_000));
        Assert.Equal(50_000, session.ResolveEffectiveMaxTargetContextTokens());
        Assert.Equal(400_000, session.SlugDefaultMaxTargetContextTokens);
        Assert.Equal(
            400_000,
            ((OpenAiCompatibleAgentProvider)session.Provider).DefaultMaxTargetContextTokens);
        Assert.Equal(200_000, other.SlugDefaultMaxTargetContextTokens);
    }

    private sealed class ContextChangeFactory(
        IDysonSessionRepository store,
        OpenAiCompatibleAgentSession first,
        OpenAiCompatibleAgentSession second) : IDysonAgentSessionRuntimeFactory
    {
        private int _created;

        public async Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
            DysonAgentSessionRuntimeCreateRequest request,
            CancellationToken cancellationToken = default)
        {
            var session = Interlocked.Increment(ref _created) == 1 ? first : second;
            var created = await store.CreateSessionAsync(
                new DysonSessionCreateRequest
                {
                    AgentMode = request.AgentMode,
                    SystemPromptSnapshot = "",
                },
                cancellationToken);
            if (created.IsError)
                return Result<DysonAgentSessionRuntimeLease, string>.AsError(created.Error);

            SetPersistenceId(session, created.Value);
            return Result<DysonAgentSessionRuntimeLease, string>.AsValue(
                new DysonAgentSessionRuntimeLease(session, () => ValueTask.CompletedTask));
        }

        public Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
            Guid sessionId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result<DysonAgentSessionRuntimeLease, string>.AsError("not used"));
    }

    [Fact]
    public void ContextLengthClassifier()
    {
        Assert.True(OpenAiCompatibleHttp.IsContextLengthError("OpenAI API 400 Bad Request: {\"code\":\"context_length_exceeded\"}"));
        Assert.True(OpenAiCompatibleHttp.IsContextLengthError("OpenAI API 400: prompt is too long: 210000 tokens > 200000 maximum"));
        Assert.False(OpenAiCompatibleHttp.IsContextLengthError("OpenAI API 503 Service Unavailable: upstream"));
        Assert.False(OpenAiCompatibleHttp.IsContextLengthError(null));
    }

    private static void SetPersistenceId(DysonAgentSession session, Guid persistenceId) =>
        typeof(DysonAgentSession)
            .GetMethod("SetPersistenceId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(session, [persistenceId]);

    private static OpenAiCompatibleAgentSession CreateSession(
        HttpClient http,
        string workDir,
        DysonMessageBus? bus = null,
        string mode = DysonAgentModes.Work,
        OpenAiCompatibleAgentProvider? provider = null) =>
        new(
            mode,
            new DysonAgentSessionConfig { Bus = bus },
            provider ?? CreateProvider(),
            http,
            workDir);

    private static OpenAiCompatibleAgentProvider CreateProvider(Guid? slugId = null, int? defaultContext = null)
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
                Id = slugId ?? Guid.NewGuid(),
                ProviderId = entity.Id,
                Slug = "gpt-test",
                DisplayAlias = "gpt-test",
                Provider = entity,
                DefaultMaxTargetContextTokens = defaultContext,
            });
    }

    private static async Task<Guid> CreateSessionRowAsync(IDysonSessionRepository store)
    {
        var created = await store.CreateSessionAsync(new DysonSessionCreateRequest
        {
            AgentMode = DysonAgentModes.Work,
            SystemPromptSnapshot = "",
        });
        Assert.True(created.IsSuccess, created.IsError ? created.Error : "");
        return created.Value;
    }

    /// <summary>Session activate: hydrate from the DB row (same path as resume / restart).</summary>
    private static async Task<OpenAiCompatibleAgentSession> LoadAsync(
        IDysonSessionRepository store,
        Guid sessionId,
        HttpClient http,
        string workDir)
    {
        var loaded = await OpenAiCompatibleAgentSession.LoadAsync(
            store,
            sessionId,
            CreateProvider(),
            http,
            workDir,
            new DysonAgentSessionConfig(),
            appendResumeLog: false);
        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : "");
        return loaded.Value;
    }

    private static void TryDeleteDb(string path)
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                // best-effort temp cleanup
            }
        }
    }

    private static string TextChunk(string jsonEscapedText) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"{{{jsonEscapedText}}}"}}]}""";

    private static string ToolCallChunk(string callId, string name, string args) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"{{{callId}}}","type":"function","function":{"name":"{{{name}}}","arguments":"{{{args}}}"}}]},"finish_reason":"tool_calls"}]}""";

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
        var dir = Path.Combine(Path.GetTempPath(), "dyson-compaction-" + Guid.NewGuid().ToString("N"));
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
}
