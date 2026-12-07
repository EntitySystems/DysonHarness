using System.Text.Json;

using DysonHarness;
using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>
/// Restart restore of a Meta Agent tree: <see cref="DysonAgentSession.HydratePersistedChildrenAsync"/> relinks
/// drone / worker / review / explore children with parents, statuses and last reports, never reuses a persisted
/// subagent id, is idempotent, and does not re-report a restart-interrupted child to a terminal drone.
/// </summary>
public class DysonMetaDroneRestoreTests
{
    private const string DroneReport = "drone report";
    private const string WorkerReport = "worker report";
    private const string ExploreReport = "explore failed";

    [Fact]
    public async Task Restore_rebuilds_drone_children_with_parent_links_status_and_reports()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var tree = await SeedAsync(sessions);

        var root = await RestoreRootAsync(sessions, tree.RootId);
        var hydrated = await root.HydratePersistedChildrenAsync(Loader(sessions), null);
        Assert.True(hydrated.IsSuccess, hydrated.IsError ? hydrated.Error : null);

        Assert.True(root.TryGetSubagent(1, out var drone));
        Assert.Equal(tree.DroneId, drone.PersistenceId);
        Assert.Same(root, drone.Parent);
        Assert.True(drone.TryGetSubagent(1, out var worker));
        Assert.True(drone.TryGetSubagent(2, out var review));
        Assert.True(drone.TryGetSubagent(3, out var explore));
        Assert.Equal(tree.WorkerId, worker.PersistenceId);
        Assert.Same(drone, worker.Parent);
        Assert.Same(drone, review.Parent);
        Assert.Same(drone, explore.Parent);

        Assert.Equal(DysonSessionStatus.Completed, drone.Status);
        Assert.Equal(DysonSessionStatus.Completed, worker.Status);
        Assert.Equal(DysonSessionStatus.Interrupted, review.Status);
        Assert.Equal(DysonSessionStatus.Failed, explore.Status);
        Assert.Equal(DroneReport, drone.LastReportSummary);
        Assert.Equal(WorkerReport, worker.LastReportSummary);
        Assert.Equal(ExploreReport, explore.LastReportSummary);

        using var doc = JsonDocument.Parse(await root.FormatChildRosterJsonAsync(includeReports: true));
        var top = Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal(DroneReport, top.GetProperty("lastReport").GetString());
        var nested = top.GetProperty("children").EnumerateArray().ToArray();
        Assert.Equal(3, nested.Length);
        Assert.Equal(WorkerReport, nested[0].GetProperty("lastReport").GetString());
        Assert.Equal("Interrupted", nested[1].GetProperty("status").GetString());
        Assert.Equal(ExploreReport, nested[2].GetProperty("lastReport").GetString());

        // Restart re-report guard: the drone is Completed, so the Interrupted review is not re-reported to it.
        Assert.False(drone.TryDequeueInterrupt(out _));
    }

    [Fact]
    public async Task Restored_parent_allocates_next_id_past_persisted_children()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var tree = await SeedAsync(sessions);

        var root = await RestoreRootAsync(sessions, tree.RootId);
        Assert.True((await root.HydratePersistedChildrenAsync(Loader(sessions), null)).IsSuccess);
        Assert.True(root.TryGetSubagent(1, out var drone));
        var fresh = new StubSession(DysonAgentModes.Explore);
        Assert.IsType<StubSession>(drone).RegisterForTest(fresh);
        Assert.Equal(4, fresh.Id);

        // The id is bumped even when the highest-id child (Explore, 3) fails to load.
        var failedRoot = await RestoreRootAsync(sessions, tree.RootId);
        var failed = await failedRoot.HydratePersistedChildrenAsync(Loader(sessions, failId: tree.ExploreId), null);
        Assert.True(failed.IsError);
        Assert.False(string.IsNullOrWhiteSpace(failed.Error));
        Assert.True(failedRoot.TryGetSubagent(1, out var failedDrone));
        Assert.False(failedDrone.TryGetSubagent(3, out _));
        var next = new StubSession(DysonAgentModes.Explore);
        Assert.IsType<StubSession>(failedDrone).RegisterForTest(next);
        Assert.Equal(4, next.Id);
    }

    [Theory]
    [InlineData(DysonSessionStatus.Completed)]
    [InlineData(DysonSessionStatus.Failed)]
    [InlineData(DysonSessionStatus.Blocked)]
    [InlineData(DysonSessionStatus.Interrupted)]
    [InlineData(DysonSessionStatus.Stopped)]
    public async Task RestoreFromPersisted_keeps_last_report_for_every_terminal_status(DysonSessionStatus status)
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var id = await CreateAsync(sessions, 1, null, DysonAgentModes.Drone, "child", status);
        await LogStatusAsync(sessions, id, status, "the report");

        var session = new StubSession(DysonAgentModes.Drone, sessions);
        session.RestoreForTest((await sessions.GetFullSessionAsync(id)).Value);

        Assert.Equal("the report", session.LastReportSummary);
        var terminal = await session.WaitForTerminalAsync();
        Assert.Equal(status, terminal.Status);
        Assert.Equal("the report", terminal.Summary);
    }

    [Fact]
    public async Task Hydrate_is_idempotent()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var tree = await SeedAsync(sessions);

        var root = await RestoreRootAsync(sessions, tree.RootId);
        var calls = new List<Guid>();
        var loader = Loader(sessions, calls);
        Assert.True((await root.HydratePersistedChildrenAsync(loader, null)).IsSuccess);
        Assert.Equal(4, calls.Count);
        Assert.True(root.TryGetSubagent(1, out var drone));

        var again = await root.HydratePersistedChildrenAsync(loader, null);
        Assert.True(again.IsSuccess, again.IsError ? again.Error : null);
        Assert.Equal(4, calls.Count);
        Assert.Single(root.SubSessions);
        Assert.Equal(3, drone.SubSessions.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_child_under_active_root_is_reported_once_only_when_the_watch_runs(bool runReportWatch)
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out SqliteConnection conn);
        using var _keepAlive = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var rootId = await CreateAsync(sessions, 0, null, DysonAgentModes.MetaAgent, "root", DysonSessionStatus.Active);
        var droneId = await CreateAsync(sessions, 1, rootId, DysonAgentModes.MetaAgentDrone, "drone", DysonSessionStatus.Active);
        // Duplicate RuntimeId written before the next-id bump existed: skipped without loading.
        var duplicateId = await CreateAsync(sessions, 1, rootId, DysonAgentModes.Explore, "duplicate", DysonSessionStatus.Completed);
        Assert.True((await new DysonSessionRecoveryService(sessions).RecoverAsync()).IsSuccess);

        var root = await RestoreRootAsync(sessions, rootId);
        var calls = new List<Guid>();
        var hydrated = await root.HydratePersistedChildrenAsync(Loader(sessions, calls), null, runReportWatch);
        Assert.True(hydrated.IsSuccess, hydrated.IsError ? hydrated.Error : null);
        Assert.DoesNotContain(duplicateId, calls);
        Assert.True(root.TryGetSubagent(1, out var drone));
        Assert.Equal(droneId, drone.PersistenceId);
        Assert.Equal(DysonSessionStatus.Interrupted, drone.Status);
        Assert.Equal(DysonChildReportWatch.ApplicationRestartReason, drone.LastReportSummary);

        Assert.Equal(runReportWatch, root.TryDequeueInterrupt(out var failed));
        if (runReportWatch)
            Assert.Equal(DysonAgentInterruptKind.SubagentFailed, failed.Kind);

        // A second (UI) hydrate after a runtime-only load reports once; a repeat does not re-report.
        Assert.True((await root.HydratePersistedChildrenAsync(Loader(sessions), null)).IsSuccess);
        Assert.Equal(!runReportWatch, root.TryDequeueInterrupt(out _));
        Assert.True((await root.HydratePersistedChildrenAsync(Loader(sessions), null)).IsSuccess);
        Assert.False(root.TryDequeueInterrupt(out _));
    }

    private sealed record Tree(Guid RootId, Guid DroneId, Guid WorkerId, Guid ReviewId, Guid ExploreId);

    /// <summary>Meta root → drone (Completed) → worker (Completed), Bug Review (Active → Interrupted by recovery), Explore (Failed).</summary>
    private static async Task<Tree> SeedAsync(IDysonSessionRepository sessions)
    {
        var rootId = await CreateAsync(sessions, 0, null, DysonAgentModes.MetaAgent, "root", DysonSessionStatus.Active);
        var droneId = await CreateAsync(sessions, 1, rootId, DysonAgentModes.MetaAgentDrone, "drone", DysonSessionStatus.Completed);
        var workerId = await CreateAsync(sessions, 1, droneId, DysonAgentModes.Drone, "worker", DysonSessionStatus.Completed);
        var reviewId = await CreateAsync(sessions, 2, droneId, DysonAgentModes.BugReview, "review", DysonSessionStatus.Active);
        var exploreId = await CreateAsync(sessions, 3, droneId, DysonAgentModes.Explore, "explore", DysonSessionStatus.Failed);
        await LogStatusAsync(sessions, droneId, DysonSessionStatus.Completed, DroneReport);
        await LogStatusAsync(sessions, workerId, DysonSessionStatus.Completed, WorkerReport);
        await LogStatusAsync(sessions, exploreId, DysonSessionStatus.Failed, ExploreReport);

        var recovered = await new DysonSessionRecoveryService(sessions).RecoverAsync();
        Assert.True(recovered.IsSuccess, recovered.IsError ? recovered.Error : null);
        var review = (await sessions.GetFullSessionAsync(reviewId)).Value;
        Assert.Equal(DysonSessionStatus.Interrupted, review.Session.Status);
        return new Tree(rootId, droneId, workerId, reviewId, exploreId);
    }

    private static async Task<StubSession> RestoreRootAsync(IDysonSessionRepository sessions, Guid rootId)
    {
        var root = new StubSession(DysonAgentModes.MetaAgent, sessions);
        root.RestoreForTest((await sessions.GetFullSessionAsync(rootId)).Value);
        return root;
    }

    private static Func<Guid, CancellationToken, Task<Result<DysonAgentSession, string>>> Loader(
        IDysonSessionRepository sessions,
        List<Guid>? calls = null,
        Guid? failId = null) =>
        async (id, ct) =>
        {
            calls?.Add(id);
            if (id == failId)
                return Result<DysonAgentSession, string>.AsError("load failed");

            var full = await sessions.GetFullSessionAsync(id, ct);
            if (full.IsError)
                return Result<DysonAgentSession, string>.AsError(full.Error);

            var child = new StubSession(full.Value.Session.AgentMode, sessions);
            child.RestoreForTest(full.Value);
            return Result<DysonAgentSession, string>.AsValue(child);
        };

    private static async Task LogStatusAsync(
        IDysonSessionRepository sessions,
        Guid sessionId,
        DysonSessionStatus status,
        string reason)
    {
        var appended = await sessions.AppendLogAsync(DysonSessionLogPayload.CreateEntry(
            sessionId,
            DysonSessionLogKind.SessionStatusChanged,
            new DysonSessionLogSessionStatusChanged(status, reason)));
        Assert.False(appended.IsError, appended.IsError ? appended.Error : null);
    }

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
        public StubSession(string mode, IDysonSessionRepository? store = null)
            : base(mode, new DysonAgentSessionConfig(), new StubProvider())
        {
            SessionStore = store;
        }

        public void RestoreForTest(DysonPersistedSession state) => RestoreFromPersisted(state);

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
