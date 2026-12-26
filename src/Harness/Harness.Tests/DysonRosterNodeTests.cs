using DysonHarness;
using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>
/// Typed roster (<see cref="DysonAgentSession.GetChildRosterAsync"/>): live nodes carry latest step and todo counts,
/// persisted-only nodes do not, and the roster JSON keeps its old shape.
/// </summary>
public class DysonRosterNodeTests
{
    [Fact]
    public async Task Live_child_exposes_todo_counts_and_latest_step_while_persisted_child_has_none()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);

        var rootId = await CreateAsync(sessions, 0, null, DysonAgentModes.MetaAgent, "root", DysonSessionStatus.Active);
        var liveId = await CreateAsync(sessions, 1, rootId, DysonAgentModes.MetaAgentDrone, "live", DysonSessionStatus.Active);
        // Top level is live-only; persisted rows show up as descendants of a live node.
        var persistedId = await CreateAsync(sessions, 2, liveId, DysonAgentModes.Drone, "persisted", DysonSessionStatus.Completed);
        Assert.False((await sessions.AppendLogAsync(DysonSessionLogPayload.CreateEntry(
            persistedId,
            DysonSessionLogKind.SessionStatusChanged,
            new DysonSessionLogSessionStatusChanged(DysonSessionStatus.Completed, "persisted report")))).IsError);

        var root = new StubSession(DysonAgentModes.MetaAgent, sessions, rootId);
        var live = new StubSession(DysonAgentModes.MetaAgentDrone, sessions, liveId);
        root.RegisterForTest(live);
        live.RestoreTodos(
        [
            Todo(1, DysonSessionTodoStatus.Complete),
            Todo(2, DysonSessionTodoStatus.Complete),
            Todo(3, DysonSessionTodoStatus.Ongoing),
            Todo(4, DysonSessionTodoStatus.Pending),
        ]);

        // No turns yet: no latest step.
        var noTurns = await root.GetChildRosterAsync(includeReports: true, loadPersistedReports: true);
        Assert.Null(noTurns[0].LatestStep);

        var turn = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal };
        turn.AppendReasoningRound(0, "# Loading required topic files\n\nbody", null, includeInterimText: false);
        live.AddTurnForTest(turn);

        var roster = await root.GetChildRosterAsync(includeReports: true, loadPersistedReports: false);
        var liveNode = Assert.Single(roster);
        Assert.Equal(liveId, liveNode.PersistenceId);
        Assert.Equal(2, liveNode.TodoDone);
        Assert.Equal(4, liveNode.TodoTotal);
        Assert.Equal("Loading required topic files", liveNode.LatestStep);

        var persisted = Assert.Single(liveNode.Children);
        Assert.Equal(persistedId, persisted.PersistenceId);
        Assert.Equal(DysonSessionStatus.Completed, persisted.Status);
        Assert.Null(persisted.ModelLabel);
        Assert.Null(persisted.LatestStep);
        Assert.Equal(0, persisted.TodoDone);
        Assert.Equal(0, persisted.TodoTotal);
        Assert.Null(persisted.LastReport);
        Assert.Null(persisted.FinishedAt);

        // Persisted reports are loaded only when asked for.
        var withReports = await root.GetChildRosterAsync(includeReports: true, loadPersistedReports: true);
        Assert.Equal("persisted report", withReports[0].Children[0].LastReport);
        var noReportsRequested = await root.GetChildRosterAsync(includeReports: false, loadPersistedReports: true);
        Assert.Null(noReportsRequested[0].Children[0].LastReport);
    }

    [Fact]
    public async Task Roster_json_does_not_expose_live_only_fields()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);

        var rootId = await CreateAsync(sessions, 0, null, DysonAgentModes.MetaAgent, "root", DysonSessionStatus.Active);
        var liveId = await CreateAsync(sessions, 1, rootId, DysonAgentModes.MetaAgentDrone, "live", DysonSessionStatus.Active);

        var root = new StubSession(DysonAgentModes.MetaAgent, sessions, rootId);
        var live = new StubSession(DysonAgentModes.MetaAgentDrone, sessions, liveId);
        root.RegisterForTest(live);
        live.RestoreTodos([Todo(1, DysonSessionTodoStatus.Complete)]);
        var turn = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal };
        turn.AppendReasoningRound(0, "# A step\n\nbody", null, includeInterimText: false);
        live.AddTurnForTest(turn);

        foreach (var includeReports in new[] { false, true })
        {
            var json = await root.FormatChildRosterJsonAsync(includeReports);
            Assert.DoesNotContain("latestStep", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("todoDone", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("todoTotal", json, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static DysonSessionTodo Todo(int sequence, DysonSessionTodoStatus status) => new()
    {
        Id = Guid.NewGuid(),
        TaskCode = $"t{sequence}",
        DisplayName = $"Todo {sequence}",
        Status = status,
        Sequence = sequence,
    };

    private static async Task<Guid> CreateAsync(
        IDysonSessionRepository sessions,
        int runtimeId,
        Guid? parentId,
        string mode,
        string title,
        DysonSessionStatus status)
    {
        var created = await sessions.CreateSessionAsync(new DysonSessionCreateRequest
        {
            RuntimeId = runtimeId,
            ParentSessionId = parentId,
            AgentMode = mode,
            Title = title,
            SystemPromptSnapshot = title,
            Status = status,
        });
        Assert.False(created.IsError, created.IsError ? created.Error : null);
        return created.Value;
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession : DysonAgentSession
    {
        public StubSession(string mode, IDysonSessionRepository store, Guid persistenceId)
            : base(mode, new DysonAgentSessionConfig(), new StubProvider())
        {
            SessionStore = store;
            SetPersistenceId(persistenceId);
        }

        public void RegisterForTest(DysonAgentSession child) => RegisterSubagent(child);

        public void AddTurnForTest(DysonAgentTurn turn) => AddTurn(turn);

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
