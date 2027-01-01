using DysonHarness;
using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>
/// ponytail: runtime owns factory leases + PersistenceId graph; no UI focus.
/// </summary>
public class DysonSessionRuntimeTests
{
    [Fact]
    public async Task CreateRoot_registers_session_and_raises_graph_change()
    {
        await using var harness = await Harness.CreateAsync();

        DysonRuntimeChange? seen = null;
        harness.Runtime.Changed += (_, change) => seen = change;

        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        Assert.NotEqual(Guid.Empty, created.Value.PersistenceId);
        Assert.True(harness.Runtime.TryGetSession(created.Value.PersistenceId, out var found));
        Assert.Same(created.Value, found);
        Assert.Equal(1, harness.Factory.CreateCalls);
        Assert.NotNull(seen);
        Assert.Equal(DysonRuntimeChangeKind.SessionGraph, seen.Kind);
        Assert.Equal(created.Value.PersistenceId, seen.SessionId);
        Assert.Equal(harness.SubjectId, seen.SubjectId);
    }

    [Fact]
    public async Task LoadSession_reuses_live_instance_without_second_factory_call()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);

        var loaded = await harness.Runtime.LoadSessionAsync(created.Value.PersistenceId);
        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : null);
        Assert.Same(created.Value, loaded.Value);
        Assert.Equal(1, harness.Factory.CreateCalls);
        Assert.Equal(0, harness.Factory.LoadCalls);
    }

    [Fact]
    public async Task LoadSession_cold_loads_and_tracks_parent_id()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var rootId = created.Value.PersistenceId;

        var childRow = await harness.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            ParentSessionId = rootId,
            AgentMode = DysonAgentModes.Explore,
            Title = "child",
            SystemPromptSnapshot = "child",
        });
        Assert.True(childRow.IsSuccess, childRow.IsError ? childRow.Error : null);

        await harness.Runtime.DisposeAsync();
        await using var reloaded = new DysonSessionRuntime(
            new DysonTempDb.MutableSubjectContext(harness.SubjectId),
            harness.Sessions,
            harness.Factory);

        var loadedChild = await reloaded.LoadSessionAsync(childRow.Value);
        Assert.True(loadedChild.IsSuccess, loadedChild.IsError ? loadedChild.Error : null);
        Assert.Equal(1, harness.Factory.LoadCalls);
        Assert.True(reloaded.TryGetParentSessionId(childRow.Value, out var parentId));
        Assert.Equal(rootId, parentId);
        Assert.False(reloaded.TryGetSession(rootId, out _));
    }

    [Fact]
    public async Task LoadSessionAsync_registers_grandchildren()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var rootId = created.Value.PersistenceId;

        var childRow = await harness.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            ParentSessionId = rootId,
            AgentMode = DysonAgentModes.Explore,
            Title = "child",
            SystemPromptSnapshot = "child",
        });
        Assert.True(childRow.IsSuccess, childRow.IsError ? childRow.Error : null);
        var grandchildRow = await harness.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            ParentSessionId = childRow.Value,
            AgentMode = DysonAgentModes.Explore,
            Title = "grandchild",
            SystemPromptSnapshot = "grandchild",
        });
        Assert.True(grandchildRow.IsSuccess, grandchildRow.IsError ? grandchildRow.Error : null);

        await harness.Runtime.DisposeAsync();
        await using var reloaded = new DysonSessionRuntime(
            new DysonTempDb.MutableSubjectContext(harness.SubjectId),
            harness.Sessions,
            harness.Factory);

        var loaded = await reloaded.LoadSessionAsync(rootId);
        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : null);
        Assert.True(reloaded.TryGetSession(childRow.Value, out _));
        Assert.True(reloaded.TryGetSession(grandchildRow.Value, out _));
        Assert.True(reloaded.TryGetParentSessionId(grandchildRow.Value, out var parentId));
        Assert.Equal(childRow.Value, parentId);
    }

    [Fact]
    public async Task Turn_log_todo_and_tool_events_persist()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);

        var session = Assert.IsType<StubSession>(created.Value);
        var turn = DysonAgentSession.CreateNormalTurn("scan the tree");
        turn.ToolCalls.Add(new DysonToolCall
        {
            CallId = "grep-1",
            ToolName = "Grep",
            Stage = 0,
            ArgumentsJson = """{"pattern":"foo"}""",
        });
        session.AddTurnForTest(turn);
        turn.PrepareTrackedCalls();
        session.AppendLog("hello from runtime");
        var todo = await session.CreateTodoAsync("alpha", "One");
        Assert.True(todo.IsSuccess, todo.IsError ? todo.Error : null);

        await harness.Runtime.FlushPersistenceAsync();

        var full = await harness.Sessions.GetFullSessionAsync(session.PersistenceId);
        Assert.True(full.IsSuccess, full.IsError ? full.Error : null);
        var persisted = Assert.Single(full.Value.Turns);
        Assert.Equal(turn.Id, persisted.Id);
        Assert.Equal("scan the tree", persisted.Instruction);
        Assert.Contains(
            full.Value.Logs,
            log => log.Kind == nameof(DysonSessionLogKind.TurnStarted));
        Assert.Contains(
            full.Value.Logs,
            log => log.Kind == nameof(DysonSessionLogKind.LogLine)
                && log.PayloadJson.Contains("hello from runtime", StringComparison.Ordinal));
        Assert.Contains(
            full.Value.Logs,
            log => log.Kind == nameof(DysonSessionLogKind.ToolCallQueued));
        Assert.Contains(full.Value.Todos, t => t.TaskCode == "alpha");
    }

    [Fact]
    public async Task Subject_B_cannot_load_or_see_subject_A_session()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;

        var subjectB = Guid.NewGuid().ToString("D");
        var sessionsB = DysonTempDb.Sessions(harness.Accessor, new DysonTempDb.MutableSubjectContext(subjectB));
        var factoryB = new RecordingSessionFactory(sessionsB);
        await using var runtimeB = new DysonSessionRuntime(
            new DysonTempDb.MutableSubjectContext(subjectB),
            sessionsB,
            factoryB);

        var loaded = await runtimeB.LoadSessionAsync(sessionId);
        Assert.True(loaded.IsError);
        Assert.Contains("not found", loaded.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(runtimeB.TryGetSession(sessionId, out _));
        Assert.True(harness.Runtime.TryGetSession(sessionId, out _));
    }

    [Fact]
    public async Task Delete_unregisters_disposes_lease_and_removes_row()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;

        var deleted = await harness.Runtime.DeleteSessionAsync(sessionId);
        Assert.True(deleted.IsSuccess, deleted.IsError ? deleted.Error : null);
        Assert.Equal(1, harness.Factory.DisposeCalls);
        Assert.False(harness.Runtime.TryGetSession(sessionId, out _));

        var full = await harness.Sessions.GetFullSessionAsync(sessionId);
        Assert.True(full.IsError);
        Assert.Contains("not found", full.Error, StringComparison.OrdinalIgnoreCase);

        var reload = await harness.Runtime.LoadSessionAsync(sessionId);
        Assert.True(reload.IsError);
    }

    [Fact]
    public async Task ReleaseWorkDirectoryMetaTrees_unregisters_idle_meta_root_and_keeps_row()
    {
        await using var harness = await Harness.CreateAsync();
        var wd = Guid.NewGuid();
        var created = await harness.Runtime.CreateRootAsync(new DysonAgentSessionRuntimeCreateRequest
        {
            AgentMode = DysonAgentModes.MetaAgent,
            WorkDirectoryId = wd,
        });
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        // The recording factory does not persist WorkDirectoryId; link the row directly.
        await harness.Accessor.RunAsync(async (db, ct) =>
        {
            db.WorkDirectories.Add(new DysonWorkDirectoryEntity
            {
                Id = wd,
                SubjectId = harness.SubjectId,
                Name = "release-test",
                AbsolutePath = Path.Combine(Path.GetTempPath(), wd.ToString("N")),
                CreatedUtc = DateTime.UtcNow,
                LastOpenedUtc = DateTime.UtcNow,
            });
            var row = await db.Sessions.FindAsync([sessionId], ct);
            row!.WorkDirectoryId = wd;
            await DysonDbAccessor.SaveChangesAsync(db, ct);
        });

        var released = await harness.Runtime.ReleaseWorkDirectoryMetaTreesAsync(wd);

        Assert.True(released.IsSuccess, released.IsError ? released.Error : null);
        Assert.False(harness.Runtime.TryGetSession(sessionId, out _));
        Assert.Equal(1, harness.Factory.DisposeCalls);
        Assert.True((await harness.Sessions.GetFullSessionAsync(sessionId)).IsSuccess);
    }

    [Fact]
    public async Task Spawned_child_is_registered_after_persistence_id_assigned()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var parent = Assert.IsType<StubSession>(created.Value);

        var childId = Guid.NewGuid();
        var child = parent.SpawnChildForTest(childId);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline && !harness.Runtime.TryGetSession(childId, out _))
            await Task.Delay(25);

        Assert.True(harness.Runtime.TryGetSession(childId, out var mapped));
        Assert.Same(child, mapped);
        Assert.True(harness.Runtime.TryGetParentSessionId(childId, out var parentId));
        Assert.Equal(parent.PersistenceId, parentId);

        var ran = false;
        var prompted = await harness.Runtime.ExecutePromptAsync(
            child,
            (_, _) =>
            {
                ran = true;
                return Task.FromResult(VoidResult<string>.Success);
            });
        Assert.True(prompted.IsSuccess, prompted.IsError ? prompted.Error : null);
        Assert.True(ran);
    }

    [Fact]
    public async Task ExecutePrompt_child_no_report_reaches_the_watch_hold_then_remind()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var parent = Assert.IsType<StubSession>(created.Value);
        var childRow = await harness.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            AgentMode = DysonAgentModes.Work,
            Title = "child",
            SystemPromptSnapshot = "runtime-core",
        });
        Assert.True(childRow.IsSuccess, childRow.IsError ? childRow.Error : null);
        var child = parent.SpawnChildForTest(childRow.Value);
        child.BindStore(harness.Sessions);
        var worker = child.SpawnUnpersistedChildForTest();

        Task<VoidResult<string>> NoReport(DysonAgentSession live, CancellationToken _)
        {
            Assert.IsType<StubSession>(live).AddTurnForTest(DysonAgentSession.CreateNormalTurn("work"));
            return Task.FromResult(new VoidResult<string>(DysonChildReportWatch.PromptEndedWithoutReportReason));
        }

        var held = await harness.Runtime.ExecutePromptAsync(child, NoReport);
        Assert.True(held.IsError);
        Assert.Equal(DysonChildReportWatch.PromptEndedWithoutReportReason, held.Error);
        Assert.Equal(0, child.ChildReportRemindersSent);
        Assert.False(child.HasPendingTurn);

        Assert.True(worker.TryMarkTerminal(DysonSessionStatus.Completed, "done"));
        await harness.Runtime.ExecutePromptAsync(child, NoReport);
        Assert.Equal(1, child.ChildReportRemindersSent);
        Assert.True(child.TryDequeuePendingTurn(out var reminder));
        Assert.Equal(DysonAgentTurnKind.ChildReportReminder, reminder.Kind);
    }

    [Fact]
    public async Task Delete_parent_does_not_rematerialize_child_spawned_before_persistence_id()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var parent = Assert.IsType<StubSession>(created.Value);
        var parentId = parent.PersistenceId;

        var child = parent.SpawnUnpersistedChildForTest();
        var deleted = await harness.Runtime.DeleteSessionAsync(parentId);
        Assert.True(deleted.IsSuccess, deleted.IsError ? deleted.Error : null);

        var childId = Guid.NewGuid();
        child.SetPersistenceIdForTest(childId);

        // Longer than one poller tick; the late PersistenceId must not rematerialize the child.
        await Task.Delay(100);

        Assert.False(harness.Runtime.TryGetSession(parentId, out _));
        Assert.False(harness.Runtime.TryGetSession(childId, out _));
        Assert.False(harness.Runtime.TryGetParentSessionId(childId, out _));

        var prompted = await harness.Runtime.ExecutePromptAsync(
            child,
            (_, _) => Task.FromResult(VoidResult<string>.Success));
        Assert.True(prompted.IsError);
        Assert.Contains("not registered", prompted.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Dispose_is_idempotent_and_releases_leases()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);

        await harness.Runtime.DisposeAsync();
        await harness.Runtime.DisposeAsync();

        Assert.Equal(1, harness.Factory.DisposeCalls);
        Assert.False(harness.Runtime.TryGetSession(created.Value.PersistenceId, out _));
        var after = await harness.Runtime.GetSessionAsync(created.Value.PersistenceId);
        Assert.True(after.IsError);
        Assert.Contains("disposed", after.Error, StringComparison.OrdinalIgnoreCase);

        var recreate = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(recreate.IsError);
        Assert.Contains("disposed", recreate.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecutePrompt_serializes_concurrent_calls_on_same_session()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;

        var inFlight = 0;
        var maxInFlight = 0;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<VoidResult<string>> Run(DysonAgentSession _, CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref inFlight);
            int snapshot;
            do
            {
                snapshot = Volatile.Read(ref maxInFlight);
                if (current <= snapshot)
                    break;
            } while (Interlocked.CompareExchange(ref maxInFlight, current, snapshot) != snapshot);

            firstEntered.TrySetResult();
            try
            {
                await Task.Delay(60, cancellationToken).ConfigureAwait(false);
                return VoidResult<string>.Success;
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }

        var first = harness.Runtime.ExecutePromptAsync(session, Run);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var second = harness.Runtime.ExecutePromptAsync(session, Run);
        var results = await Task.WhenAll(first, second);

        Assert.All(results, result => Assert.True(result.IsSuccess, result.IsError ? result.Error : null));
        Assert.Equal(1, maxInFlight);
        Assert.False(harness.Runtime.IsBusy(session.PersistenceId));
    }

    [Fact]
    public async Task CancelPrompt_cancels_in_flight_execution()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busySeen = false;
        harness.Runtime.Changed += (_, change) =>
        {
            if (change.Kind == DysonRuntimeChangeKind.Busy && change.SessionId == session.PersistenceId)
                busySeen = true;
        };

        var execution = harness.Runtime.ExecutePromptAsync(
            session,
            async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return VoidResult<string>.Success;
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(harness.Runtime.IsBusy(session.PersistenceId));

        var cancelled = harness.Runtime.CancelPrompt(session.PersistenceId);
        Assert.True(cancelled.IsSuccess, cancelled.IsError ? cancelled.Error : null);

        var result = await execution;
        Assert.True(result.IsError);
        Assert.Contains("cancelled", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(harness.Runtime.IsBusy(session.PersistenceId));
        Assert.True(busySeen);
    }

    [Fact]
    public async Task HasLivePrompt_is_true_while_second_prompt_waits_on_gate()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;
        var sessionId = session.PersistenceId;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<VoidResult<string>> Run(DysonAgentSession _, CancellationToken cancellationToken)
        {
            firstEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return VoidResult<string>.Success;
        }

        var first = harness.Runtime.ExecutePromptAsync(session, Run);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(harness.Runtime.IsBusy(sessionId));
        Assert.True(harness.Runtime.HasLivePrompt(sessionId));

        var second = harness.Runtime.ExecutePromptAsync(session, Run);
        Assert.False(second.IsCompleted);
        Assert.True(harness.Runtime.HasLivePrompt(sessionId));

        var cancelled = harness.Runtime.CancelPrompt(sessionId);
        Assert.True(cancelled.IsSuccess, cancelled.IsError ? cancelled.Error : null);

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(results, result =>
        {
            Assert.True(result.IsError);
            Assert.Contains("cancelled", result.Error, StringComparison.OrdinalIgnoreCase);
        });
        Assert.False(harness.Runtime.HasLivePrompt(sessionId));
        Assert.False(harness.Runtime.IsBusy(sessionId));
    }

    [Fact]
    public async Task Dispose_cancels_and_awaits_in_flight_prompt_before_releasing_lease()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = harness.Runtime.ExecutePromptAsync(
            session,
            async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                    return VoidResult<string>.Success;
                }
                catch (OperationCanceledException)
                {
                    observedCancel.TrySetResult();
                    return VoidResult<string>.AsError("Prompt was cancelled.");
                }
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, harness.Factory.DisposeCalls);

        await harness.Runtime.DisposeAsync();

        Assert.True(observedCancel.Task.IsCompleted);
        var result = await execution;
        Assert.True(result.IsError);
        Assert.Contains("cancelled", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, harness.Factory.DisposeCalls);
        Assert.False(harness.Runtime.IsBusy(session.PersistenceId));
    }

    [Fact]
    public async Task ExecutePrompt_persists_unfinished_turns_after_success()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = Assert.IsType<StubSession>(created.Value);

        var result = await harness.Runtime.ExecutePromptAsync(
            session,
            (live, _) =>
            {
                var turn = DysonAgentSession.CreateNormalTurn("persist me");
                turn.AssistantText = "done";
                Assert.IsType<StubSession>(live).AddTurnForTest(turn);
                return Task.FromResult(VoidResult<string>.Success);
            });

        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
        var liveTurn = Assert.Single(session.Turns);
        Assert.NotNull(liveTurn.CompletedUtc);

        await harness.Runtime.FlushPersistenceAsync();

        var full = await harness.Sessions.GetFullSessionAsync(session.PersistenceId);
        Assert.True(full.IsSuccess, full.IsError ? full.Error : null);
        var persisted = Assert.Single(full.Value.Turns);
        Assert.Equal(liveTurn.Id, persisted.Id);
        Assert.Equal("persist me", persisted.Instruction);
        Assert.Equal("done", persisted.AssistantText);
        Assert.NotNull(persisted.CompletedUtc);
        Assert.Contains(
            full.Value.Logs,
            log => log.Kind == nameof(DysonSessionLogKind.AgentReply)
                && log.PayloadJson.Contains("done", StringComparison.Ordinal));
        Assert.Contains(
            full.Value.Logs,
            log => log.Kind == nameof(DysonSessionLogKind.TurnCompleted));
    }

    [Fact]
    public async Task ExecutePrompt_full_summarize_drops_and_persists_earlier_turns()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = Assert.IsType<StubSession>(created.Value);

        var earlier = DysonAgentSession.CreateNormalTurn("old work");
        earlier.AssistantText = "facts";
        var first = await harness.Runtime.ExecutePromptAsync(
            session,
            (live, _) =>
            {
                Assert.IsType<StubSession>(live).AddTurnForTest(earlier);
                return Task.FromResult(VoidResult<string>.Success);
            });
        Assert.True(first.IsSuccess, first.IsError ? first.Error : null);
        Assert.NotNull(earlier.CompletedUtc);

        var summary = DysonFullSummarizeFlow.CreateTurn();
        const int longSummary = 9_000;
        summary.AssistantText = new string('x', longSummary);
        var second = await harness.Runtime.ExecutePromptAsync(
            session,
            (live, _) =>
            {
                Assert.IsType<StubSession>(live).AddTurnForTest(summary);
                return Task.FromResult(VoidResult<string>.Success);
            });
        Assert.True(second.IsSuccess, second.IsError ? second.Error : null);
        Assert.True(earlier.IsExcludedFromContext);
        Assert.False(summary.IsExcludedFromContext);
        Assert.Equal(longSummary, summary.AssistantText!.Length);
        Assert.NotNull(summary.CompletedUtc);

        await harness.Runtime.FlushPersistenceAsync();

        var full = await harness.Sessions.GetFullSessionAsync(session.PersistenceId);
        Assert.True(full.IsSuccess, full.IsError ? full.Error : null);
        var persistedEarlier = Assert.Single(full.Value.Turns, t => t.Id == earlier.Id);
        Assert.True(persistedEarlier.IsExcludedFromContext);
        var persistedSummary = Assert.Single(full.Value.Turns, t => t.Id == summary.Id);
        Assert.False(persistedSummary.IsExcludedFromContext);
        Assert.Equal(DysonAgentTurnKind.FullSummarize, persistedSummary.Kind);
        Assert.Equal(longSummary, persistedSummary.AssistantText!.Length);
    }

    [Fact]
    public async Task Summary_drops_stale_fifo_items_keeps_inject_and_session_continuation()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = Assert.IsType<StubSession>(created.Value);
        var sessionId = session.PersistenceId;

        var inject = DysonAgentSession.CreateNormalTurn(
            DysonQueuedTurnAfterSummary.InjectedSubagentPromptPrefix + " Follow them.\n\nkeep this");
        var rethink = DysonRethinkToolUsageFlow.CreateTurn();
        var startNew = DysonAgentSession.CreateNormalTurn("next step");
        startNew.FromStartNewTurn = true;
        Assert.True(harness.Runtime.EnqueuePrompt(sessionId, rethink).IsSuccess);
        Assert.True(harness.Runtime.EnqueuePrompt(sessionId, startNew).IsSuccess);
        Assert.True(harness.Runtime.EnqueuePrompt(sessionId, DysonCompactionFlow.CreateContinuationTurn()).IsSuccess);
        Assert.True(harness.Runtime.EnqueuePrompt(sessionId, inject).IsSuccess);
        Assert.Equal(4, harness.Runtime.GetQueuedPromptCount(sessionId));

        var earlier = DysonAgentSession.CreateNormalTurn("old work");
        var summary = DysonFullSummarizeFlow.CreateTurn();
        summary.AssistantText = "# Session summary: queue";
        var ran = await harness.Runtime.ExecutePromptAsync(
            session,
            (live, _) =>
            {
                var stub = Assert.IsType<StubSession>(live);
                stub.AddTurnForTest(earlier);
                stub.AddTurnForTest(summary);
                return Task.FromResult(VoidResult<string>.Success);
            });
        Assert.True(ran.IsSuccess, ran.IsError ? ran.Error : null);

        // FIFO lost the stale rethink, StartNewTurn and old continuation, and kept the inject.
        // The one fresh continuation is queued on the session, for the host drain to copy in.
        Assert.Equal(1, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.True(harness.Runtime.TryDequeuePrompt(sessionId, out var kept));
        Assert.Same(inject, kept.Turn);
        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.True(session.TryDequeuePendingTurn(out var fresh));
        Assert.True(fresh.AfterSummaryResume);
        Assert.True(DysonCompactionFlow.IsCompactionContinuation(fresh));
        Assert.False(session.TryDequeuePendingTurn(out _));
    }

    [Fact]
    public async Task Prompt_queue_is_fifo_and_preserves_turn_identity()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        var first = DysonAgentSession.CreateNormalTurn("first");
        var second = DysonAgentSession.CreateNormalTurn("second");
        var queueChanges = new List<DysonRuntimeChange>();
        harness.Runtime.Changed += (_, change) =>
        {
            if (change.Kind == DysonRuntimeChangeKind.Queue)
                queueChanges.Add(change);
        };

        var missing = harness.Runtime.EnqueuePrompt(Guid.NewGuid(), first);
        Assert.True(missing.IsError);
        Assert.Contains("not registered", missing.Error, StringComparison.OrdinalIgnoreCase);

        var enqueuedFirst = harness.Runtime.EnqueuePrompt(sessionId, first);
        var enqueuedSecond = harness.Runtime.EnqueuePrompt(sessionId, second);
        Assert.True(enqueuedFirst.IsSuccess, enqueuedFirst.IsError ? enqueuedFirst.Error : null);
        Assert.True(enqueuedSecond.IsSuccess, enqueuedSecond.IsError ? enqueuedSecond.Error : null);
        Assert.Equal(2, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.True(harness.Runtime.TryPeekPrompt(sessionId, out var peeked));
        Assert.Same(first, peeked.Turn);
        Assert.Same(enqueuedFirst.Value, peeked);

        Assert.True(harness.Runtime.TryDequeuePrompt(sessionId, out var dequeuedFirst));
        Assert.Same(first, dequeuedFirst.Turn);
        Assert.Same(enqueuedFirst.Value, dequeuedFirst);
        Assert.True(harness.Runtime.TryDequeuePrompt(sessionId, out var dequeuedSecond));
        Assert.Same(second, dequeuedSecond.Turn);
        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.False(harness.Runtime.TryDequeuePrompt(sessionId, out _));
        Assert.False(harness.Runtime.TryPeekPrompt(sessionId, out _));
        Assert.Equal(4, queueChanges.Count);
        Assert.All(queueChanges, change => Assert.Equal(sessionId, change.SessionId));
    }

    [Fact]
    public async Task EnqueuePrompt_rejects_task_end_reflect_and_does_not_queue()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;

        var enqueued = harness.Runtime.EnqueuePrompt(
            sessionId,
            DysonTaskLifecycleFlow.CreateTaskEndReflectTurn());
        Assert.True(enqueued.IsError);
        Assert.Contains("TaskEndReflect", enqueued.Error, StringComparison.Ordinal);
        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
    }

    [Fact]
    public async Task Prompt_queue_copies_file_paths_immutably()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        var turn = DysonAgentSession.CreateNormalTurn("with files");
        var paths = new List<string> { "a.txt", "b.txt" };

        var enqueued = harness.Runtime.EnqueuePrompt(sessionId, turn, paths);
        Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Error : null);
        paths[0] = "mutated.txt";
        paths.Add("c.txt");

        Assert.True(harness.Runtime.TryPeekPrompt(sessionId, out var peeked));
        Assert.Equal(["a.txt", "b.txt"], peeked.FilePaths);
        Assert.Equal(["a.txt", "b.txt"], enqueued.Value.FilePaths);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)peeked.FilePaths)[0] = "x.txt");
        Assert.Same(turn, peeked.Turn);
    }

    [Fact]
    public async Task Prompt_queue_clears_on_session_delete()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        var turn = DysonAgentSession.CreateNormalTurn("delete me");
        var queueSeen = false;
        harness.Runtime.Changed += (_, change) =>
        {
            if (change.Kind == DysonRuntimeChangeKind.Queue && change.SessionId == sessionId)
                queueSeen = true;
        };

        var enqueued = harness.Runtime.EnqueuePrompt(sessionId, turn);
        Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Error : null);
        Assert.Equal(1, harness.Runtime.GetQueuedPromptCount(sessionId));

        var deleted = await harness.Runtime.DeleteSessionAsync(sessionId);
        Assert.True(deleted.IsSuccess, deleted.IsError ? deleted.Error : null);
        Assert.True(queueSeen);
        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.False(harness.Runtime.TryPeekPrompt(sessionId, out _));
        Assert.False(harness.Runtime.TryDequeuePrompt(sessionId, out _));
    }

    [Fact]
    public async Task Prompt_queue_clears_on_runtime_dispose()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        var turn = DysonAgentSession.CreateNormalTurn("dispose me");

        var enqueued = harness.Runtime.EnqueuePrompt(sessionId, turn);
        Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Error : null);

        await harness.Runtime.DisposeAsync();

        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.False(harness.Runtime.TryPeekPrompt(sessionId, out _));
        Assert.False(harness.Runtime.TryDequeuePrompt(sessionId, out _));
        var after = harness.Runtime.EnqueuePrompt(sessionId, turn);
        Assert.True(after.IsError);
        Assert.Contains("disposed", after.Error, StringComparison.OrdinalIgnoreCase);
        var discarded = harness.Runtime.DiscardQueuedPrompts(sessionId);
        Assert.True(discarded.IsError);
        Assert.Contains("disposed", discarded.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Prompt_queue_survives_circuit_detach_without_coupling()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        var turn = DysonAgentSession.CreateNormalTurn("stay queued");
        var circuitChanges = new List<DysonRuntimeChange>();
        EventHandler<DysonRuntimeChange> circuit = (_, change) => circuitChanges.Add(change);
        harness.Runtime.Changed += circuit;

        var enqueued = harness.Runtime.EnqueuePrompt(sessionId, turn, ["keep.txt"]);
        Assert.True(enqueued.IsSuccess, enqueued.IsError ? enqueued.Error : null);
        Assert.Contains(circuitChanges, change => change.Kind == DysonRuntimeChangeKind.Queue);

        harness.Runtime.Changed -= circuit;

        Assert.Equal(1, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.True(harness.Runtime.TryPeekPrompt(sessionId, out var peeked));
        Assert.Same(turn, peeked.Turn);
        Assert.Equal(["keep.txt"], peeked.FilePaths);
        Assert.False(harness.Runtime.IsBusy(sessionId));

        DysonRuntimeChange? afterReconnect = null;
        EventHandler<DysonRuntimeChange> reattached = (_, change) => afterReconnect = change;
        harness.Runtime.Changed += reattached;
        var discarded = harness.Runtime.DiscardQueuedPrompts(sessionId);
        harness.Runtime.Changed -= reattached;

        Assert.True(discarded.IsSuccess, discarded.IsError ? discarded.Error : null);
        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
        Assert.NotNull(afterReconnect);
        Assert.Equal(DysonRuntimeChangeKind.Queue, afterReconnect.Kind);
        Assert.Equal(sessionId, afterReconnect.SessionId);
        Assert.Equal(1, circuitChanges.Count(change => change.Kind == DysonRuntimeChangeKind.Queue));
    }

    [Fact]
    public async Task InterruptWithPrompt_puts_turn_first_and_cancels_running_prompt_only()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;
        var sessionId = session.PersistenceId;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<VoidResult<string>> Run(DysonAgentSession _, CancellationToken cancellationToken)
        {
            firstEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return VoidResult<string>.Success;
        }

        var earlier = harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("earlier"));
        var later = harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("later"));
        Assert.True(earlier.IsSuccess, earlier.IsError ? earlier.Error : null);
        Assert.True(later.IsSuccess, later.IsError ? later.Error : null);

        var first = harness.Runtime.ExecutePromptAsync(session, Run);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(harness.Runtime.IsBusy(sessionId));

        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = harness.Runtime.ExecutePromptAsync(
            session,
            async (_, cancellationToken) =>
            {
                secondEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return VoidResult<string>.Success;
            });
        Assert.False(second.IsCompleted);

        var voice = harness.Runtime.InterruptWithPrompt(sessionId, DysonAgentSession.CreateNormalTurn("voice"));
        Assert.True(voice.IsSuccess, voice.IsError ? voice.Error : null);

        var firstResult = await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(firstResult.IsError);
        Assert.Equal(DysonSessionRuntime.PromptSupersededError, firstResult.Error);
        // The gate-waiter was not cancelled: it takes the released gate and runs.
        await secondEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(second.IsCompleted);

        var queued = harness.Runtime.GetQueuedPrompts(sessionId);
        Assert.Equal(3, queued.Count);
        Assert.Same(voice.Value, queued[0]);
        Assert.Same(earlier.Value, queued[1]);
        Assert.Same(later.Value, queued[2]);

        var cancelled = harness.Runtime.CancelPrompt(sessionId);
        Assert.True(cancelled.IsSuccess, cancelled.IsError ? cancelled.Error : null);
        var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(secondResult.IsError);
        Assert.Contains("cancelled", secondResult.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(DysonSessionRuntime.PromptSupersededError, secondResult.Error);
    }

    [Fact]
    public async Task InterruptWithPrompt_while_summarizing_does_not_cancel()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;
        var sessionId = session.PersistenceId;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = harness.Runtime.ExecutePromptAsync(
            session,
            async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return VoidResult<string>.Success;
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var summarizeId = Guid.NewGuid();
        Assert.True(session.TryBeginSummarizeTurn(summarizeId));

        var voice = harness.Runtime.InterruptWithPrompt(sessionId, DysonAgentSession.CreateNormalTurn("voice"));
        Assert.True(voice.IsSuccess, voice.IsError ? voice.Error : null);
        await Task.Delay(100);
        Assert.False(execution.IsCompleted);

        var queued = harness.Runtime.GetQueuedPrompts(sessionId);
        var head = Assert.Single(queued);
        Assert.Same(voice.Value, head);

        session.EndSummarizeTurn(summarizeId);

        var cancelled = harness.Runtime.CancelPrompt(sessionId);
        Assert.True(cancelled.IsSuccess, cancelled.IsError ? cancelled.Error : null);
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsError);
        Assert.Contains("cancelled", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(DysonSessionRuntime.PromptSupersededError, result.Error);
    }

    [Fact]
    public async Task TryRemovePrompt_removes_only_matching_id()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;
        var first = harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("first"));
        var second = harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("second"));
        var third = harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("third"));
        Assert.True(first.IsSuccess && second.IsSuccess && third.IsSuccess);

        Assert.True(harness.Runtime.TryRemovePrompt(sessionId, second.Value.Id));
        var queued = harness.Runtime.GetQueuedPrompts(sessionId);
        Assert.Equal(2, queued.Count);
        Assert.Same(first.Value, queued[0]);
        Assert.Same(third.Value, queued[1]);
        Assert.False(harness.Runtime.TryRemovePrompt(sessionId, second.Value.Id));

        Assert.True(harness.Runtime.TryDequeuePrompt(sessionId, out var dequeued));
        Assert.Same(first.Value, dequeued);
        Assert.False(harness.Runtime.TryRemovePrompt(sessionId, first.Value.Id));
        Assert.True(harness.Runtime.TryRemovePrompt(sessionId, third.Value.Id));
        Assert.Equal(0, harness.Runtime.GetQueuedPromptCount(sessionId));
    }

    [Fact]
    public async Task CancelPrompt_still_returns_cancelled_not_superseded()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = created.Value;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var execution = harness.Runtime.ExecutePromptAsync(
            session,
            async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return VoidResult<string>.Success;
            });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var cancelled = harness.Runtime.CancelPrompt(session.PersistenceId);
        Assert.True(cancelled.IsSuccess, cancelled.IsError ? cancelled.Error : null);

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.IsError);
        Assert.Contains("cancelled", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(DysonSessionRuntime.PromptSupersededError, result.Error);
    }

    [Fact]
    public async Task Factory_error_is_returned_as_result()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Factory.FailNextCreate = "provider missing";

        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsError);
        Assert.Equal("provider missing", created.Error);
        Assert.Equal("provider missing", harness.Runtime.LastError);
        Assert.Equal(1, harness.Factory.CreateCalls);
        Assert.Equal(0, harness.Factory.DisposeCalls);
    }

    [Fact]
    public async Task Registration_is_safe_against_duplicate_factory_lease()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);

        var duplicate = await harness.Factory.LoadAsync(created.Value.PersistenceId);
        Assert.True(duplicate.IsSuccess, duplicate.IsError ? duplicate.Error : null);
        Assert.NotSame(created.Value, duplicate.Value.Session);

        var adopted = await harness.Runtime.LoadSessionAsync(created.Value.PersistenceId);
        Assert.True(adopted.IsSuccess, adopted.IsError ? adopted.Error : null);
        Assert.Same(created.Value, adopted.Value);
        await duplicate.Value.DisposeAsync();
        Assert.Equal(1, harness.Factory.DisposeCalls);
    }

    [Fact]
    public async Task AdoptLiveSession_voice_target_is_the_focused_instance_and_a_twin_cannot_start_a_turn()
    {
        await using var harness = await Harness.CreateAsync();
        var row = await harness.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 0,
            AgentMode = DysonAgentModes.Work,
            Title = "focused",
            SystemPromptSnapshot = "focused",
        });
        Assert.True(row.IsSuccess, row.IsError ? row.Error : null);

        var focused = new StubSession();
        focused.BindStore(harness.Sessions);
        focused.SetPersistenceIdForTest(row.Value);

        var adopted = harness.Runtime.AdoptLiveSession(focused);
        Assert.True(adopted.IsSuccess, adopted.IsError ? adopted.Error : null);
        Assert.Same(focused, adopted.Value);
        Assert.True(harness.Runtime.TryGetSession(focused.PersistenceId, out var found));
        Assert.True(ReferenceEquals(focused, found));

        var loaded = await harness.Runtime.LoadSessionAsync(focused.PersistenceId);
        Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : null);
        Assert.Same(focused, loaded.Value);
        Assert.Equal(0, harness.Factory.LoadCalls);

        var twin = new StubSession();
        twin.BindStore(harness.Sessions);
        twin.SetPersistenceIdForTest(focused.PersistenceId);

        var rejected = harness.Runtime.AdoptLiveSession(twin);
        Assert.True(rejected.IsSuccess, rejected.IsError ? rejected.Error : null);
        Assert.Same(focused, rejected.Value);
        Assert.True(harness.Runtime.TryGetSession(focused.PersistenceId, out var still));
        Assert.Same(focused, still);

        var prompted = await harness.Runtime.ExecutePromptAsync(
            twin,
            (_, _) => Task.FromResult(VoidResult<string>.Success));
        Assert.True(prompted.IsError);
        Assert.Null(twin.InFlightPromptTurn);
    }

    [Fact]
    public async Task ExecutePrompt_defers_while_background_run_active_then_runs_after_detach()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = Assert.IsType<StubSession>(created.Value);
        var runs = 0;
        Task<VoidResult<string>> Run(DysonAgentSession _, CancellationToken __)
        {
            runs++;
            return Task.FromResult(VoidResult<string>.Success);
        }

        using var runCts = new CancellationTokenSource();
        session.AttachRunForTest(runCts);
        var idle = session.WaitForBackgroundRunIdleAsync(CancellationToken.None);

        var deferred = await harness.Runtime.ExecutePromptAsync(session, Run);
        Assert.True(deferred.IsError);
        Assert.Equal(DysonSessionRuntime.PromptDeferredError, deferred.Error);
        Assert.Equal(0, runs);
        Assert.False(idle.IsCompleted);

        session.DetachRunForTest(runCts);
        await idle.WaitAsync(TimeSpan.FromSeconds(2));

        var ran = await harness.Runtime.ExecutePromptAsync(session, Run);
        Assert.True(ran.IsSuccess, ran.IsError ? ran.Error : null);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task ExecutePrompt_defers_when_a_run_attaches_while_it_waits_for_the_gate()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = Assert.IsType<StubSession>(created.Value);
        var runs = 0;

        await session.EnterPromptGateAsync(CancellationToken.None);
        var pending = harness.Runtime.ExecutePromptAsync(session, (_, _) =>
        {
            runs++;
            return Task.FromResult(VoidResult<string>.Success);
        });
        Assert.False(pending.IsCompleted);

        using var runCts = new CancellationTokenSource();
        session.AttachRunForTest(runCts);
        session.ExitPromptGate();

        var deferred = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(DysonSessionRuntime.PromptDeferredError, deferred.Error);
        Assert.Equal(0, runs);
        session.DetachRunForTest(runCts);
    }

    [Fact]
    public async Task Voice_sidecar_drain_requeues_a_deferred_turn_at_the_head()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var session = Assert.IsType<StubSession>(created.Value);
        var first = DysonAgentSession.CreateNormalTurn("first");
        var second = DysonAgentSession.CreateNormalTurn("second");
        Assert.True(harness.Runtime.EnqueuePrompt(session.PersistenceId, first).IsSuccess);
        Assert.True(harness.Runtime.EnqueuePrompt(session.PersistenceId, second).IsSuccess);

        using var runCts = new CancellationTokenSource();
        session.AttachRunForTest(runCts);
        var drained = await harness.Runtime.DrainVoiceSidecarPromptsAsync(session, CancellationToken.None);

        Assert.True(drained.IsSuccess, drained.IsError ? drained.Error : null);
        var queued = harness.Runtime.GetQueuedPrompts(session.PersistenceId);
        Assert.Equal([first.Id, second.Id], queued.Select(q => q.Turn.Id));

        Assert.True(harness.Runtime.DiscardQueuedPrompts(session.PersistenceId).IsSuccess);
        session.DetachRunForTest(runCts);
    }

    [Fact]
    public async Task EnqueuePrompt_at_head_goes_first_and_keeps_the_rest_in_order()
    {
        await using var harness = await Harness.CreateAsync();
        var created = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var sessionId = created.Value.PersistenceId;

        Assert.True(harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("a")).IsSuccess);
        Assert.True(harness.Runtime.EnqueuePrompt(sessionId, DysonAgentSession.CreateNormalTurn("b")).IsSuccess);
        Assert.True(harness.Runtime.EnqueuePrompt(
            sessionId, DysonAgentSession.CreateNormalTurn("deferred"), atHead: true).IsSuccess);

        Assert.Equal(
            ["deferred", "a", "b"],
            harness.Runtime.GetQueuedPrompts(sessionId).Select(p => p.Turn.Instruction));
    }

    [Fact]
    public async Task Reported_session_refuses_automatic_fifo_turns_and_other_sessions_are_untouched()
    {
        await using var harness = await Harness.CreateAsync();
        var reported = await harness.Runtime.CreateRootAsync(RootRequest());
        var other = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(reported.IsSuccess && other.IsSuccess);
        var reportedId = reported.Value.PersistenceId;
        var otherId = other.Value.PersistenceId;

        Assert.True(reported.Value.TryAcceptSubagentReport(DysonSessionStatus.Completed, "x"));

        var refused = harness.Runtime.EnqueuePrompt(reportedId, DysonRethinkToolUsageFlow.CreateTurn());
        Assert.True(refused.IsError);
        Assert.Equal(DysonSessionRuntime.ReportAcceptedDroppedError, refused.Error);
        Assert.True(harness.Runtime.EnqueuePrompt(reportedId, DysonAgentSession.CreateNormalTurn("user")).IsSuccess);
        Assert.Equal(1, harness.Runtime.GetQueuedPromptCount(reportedId));

        Assert.True(harness.Runtime.EnqueuePrompt(otherId, DysonRethinkToolUsageFlow.CreateTurn()).IsSuccess);
        Assert.Equal(1, harness.Runtime.GetQueuedPromptCount(otherId));
    }

    [Fact]
    public async Task Restored_reported_child_blocks_automatic_turns_until_reopen()
    {
        await using var harness = await Harness.CreateAsync();
        var root = await harness.Runtime.CreateRootAsync(RootRequest());
        Assert.True(root.IsSuccess, root.IsError ? root.Error : null);
        var childRow = await harness.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = 1,
            ParentSessionId = root.Value.PersistenceId,
            AgentMode = DysonAgentModes.Drone,
            Title = "child",
            SystemPromptSnapshot = "child",
            Status = DysonSessionStatus.Completed,
        });
        Assert.True(childRow.IsSuccess, childRow.IsError ? childRow.Error : null);
        var full = await harness.Sessions.GetFullSessionAsync(childRow.Value);
        Assert.True(full.IsSuccess, full.IsError ? full.Error : null);

        var child = new StubSession();
        child.RestoreForTest(full.Value);

        Assert.False(child.EnqueuePendingTurn(DysonRethinkToolUsageFlow.CreateTurn()));
        Assert.True(child.TryReopenForNewParentTask());
        Assert.True(child.EnqueuePendingTurn(DysonRethinkToolUsageFlow.CreateTurn()));
    }

    private static DysonAgentSessionRuntimeCreateRequest RootRequest() =>
        new()
        {
            AgentMode = DysonAgentModes.Work,
            WorkDirectoryId = Guid.NewGuid(),
        };

    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Harness(
            SqliteConnection connection,
            DysonDbAccessor accessor,
            IDysonSessionRepository sessions,
            RecordingSessionFactory factory,
            DysonSessionRuntime runtime,
            string subjectId)
        {
            _connection = connection;
            Accessor = accessor;
            Sessions = sessions;
            Factory = factory;
            Runtime = runtime;
            SubjectId = subjectId;
        }

        public DysonDbAccessor Accessor { get; }
        public IDysonSessionRepository Sessions { get; }
        public RecordingSessionFactory Factory { get; }
        public DysonSessionRuntime Runtime { get; }
        public string SubjectId { get; }

        public static Task<Harness> CreateAsync()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
            var subjectId = Guid.NewGuid().ToString("D");
            var sessions = DysonTempDb.Sessions(accessor, new DysonTempDb.MutableSubjectContext(subjectId));
            var factory = new RecordingSessionFactory(sessions);
            var runtime = new DysonSessionRuntime(
                new DysonTempDb.MutableSubjectContext(subjectId),
                sessions,
                factory);
            return Task.FromResult(new Harness(connection, accessor, sessions, factory, runtime, subjectId));
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync().ConfigureAwait(false);
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class RecordingSessionFactory(IDysonSessionRepository sessions) : IDysonAgentSessionRuntimeFactory
    {
        public int CreateCalls;
        public int LoadCalls;
        public int DisposeCalls;
        public string? FailNextCreate;

        public async Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
            DysonAgentSessionRuntimeCreateRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref CreateCalls);
            if (FailNextCreate is { } error)
            {
                FailNextCreate = null;
                return Result<DysonAgentSessionRuntimeLease, string>.AsError(error);
            }

            var created = await sessions.CreateSessionAsync(
                    new DysonSessionCreateRequest
                    {
                        RuntimeId = 0,
                        AgentMode = request.AgentMode,
                        Title = "runtime-root",
                        SystemPromptSnapshot = "runtime-core",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (created.IsError)
                return Result<DysonAgentSessionRuntimeLease, string>.AsError(created.Error);

            var session = new StubSession();
            session.BindStore(sessions);
            session.SetPersistenceIdForTest(created.Value);
            return Result<DysonAgentSessionRuntimeLease, string>.AsValue(Wrap(session));
        }

        public async Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
            Guid sessionId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref LoadCalls);
            var full = await sessions.GetFullSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (full.IsError)
                return Result<DysonAgentSessionRuntimeLease, string>.AsError(full.Error);

            var session = new StubSession();
            session.BindStore(sessions);
            session.RestoreForTest(full.Value);
            return Result<DysonAgentSessionRuntimeLease, string>.AsValue(Wrap(session));
        }

        private DysonAgentSessionRuntimeLease Wrap(DysonAgentSession session) =>
            new(
                session,
                () =>
                {
                    Interlocked.Increment(ref DisposeCalls);
                    return ValueTask.CompletedTask;
                });
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession() : DysonAgentSession(
        DysonAgentModes.Work,
        new DysonAgentSessionConfig(),
        new StubProvider())
    {
        public void BindStore(IDysonSessionRepository store) => SessionStore = store;

        public void SetPersistenceIdForTest(Guid persistenceId) => SetPersistenceId(persistenceId);

        public void RestoreForTest(DysonPersistedSession state) => RestoreFromPersisted(state);

        public void AddTurnForTest(DysonAgentTurn turn) => AddTurn(turn);

        public void AttachRunForTest(CancellationTokenSource runCts) => AttachBackgroundRun(runCts);

        public void DetachRunForTest(CancellationTokenSource runCts) => DetachBackgroundRun(runCts);

        public StubSession SpawnChildForTest(Guid persistenceId)
        {
            var child = SpawnUnpersistedChildForTest();
            child.SetPersistenceIdForTest(persistenceId);
            return child;
        }

        public StubSession SpawnUnpersistedChildForTest()
        {
            var child = new StubSession();
            RegisterSubagent(child);
            return child;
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
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
