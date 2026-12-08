using DysonHarness;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>
/// ponytail: one root Meta Agent per work directory for NEW creates (in-process gate + SQLite write
/// transaction); legacy duplicates stay untouched and resolve through one deterministic selector.
/// </summary>
public class DysonMetaAgentRootsTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Meta Agent", "Work")]
    [InlineData("meta agent", "Work")]
    [InlineData("Meta Agent Drone", "Work")]
    [InlineData("Voice Mode Meta Sidecar", "Work")]
    [InlineData("Explore", "Work")]
    [InlineData("Drone", "Work")]
    [InlineData(null, "Work")]
    [InlineData("  ", "Work")]
    [InlineData("Plan", "Plan")]
    [InlineData("Ask", "Ask")]
    [InlineData("Work", "Work")]
    [InlineData("Bug Review", "Bug Review")]
    [InlineData("Security Review", "Security Review")]
    [InlineData("reviewer:custom", "reviewer:custom")]
    public void ForNewRootSession_never_yields_a_meta_or_spawn_only_mode(string? input, string expected) =>
        Assert.Equal(expected, DysonAgentModes.ForNewRootSession(input));

    [Fact]
    public void SelectCurrent_breaks_equal_timestamps_by_id_regardless_of_input_order()
    {
        var a = Summary(Guid.Parse("00000000-0000-0000-0000-000000000001"), T0, T0);
        var b = Summary(Guid.Parse("00000000-0000-0000-0000-000000000002"), T0, T0);
        var c = Summary(Guid.Parse("00000000-0000-0000-0000-000000000003"), T0, T0);

        Assert.Equal(c.Id, DysonMetaAgentRoots.SelectCurrent([a, b, c])!.Id);
        Assert.Equal(c.Id, DysonMetaAgentRoots.SelectCurrent([c, a, b])!.Id);
        Assert.Equal(c.Id, DysonMetaAgentRoots.SelectCurrent([b, c, a])!.Id);

        // Created breaks an activity tie before the id does.
        var newer = Summary(Guid.Parse("00000000-0000-0000-0000-000000000000"), T0.AddDays(1), T0);
        Assert.Equal(newer.Id, DysonMetaAgentRoots.SelectCurrent([a, newer, c])!.Id);
    }

    [Fact]
    public async Task GetOrCreate_parallel_callers_share_one_persisted_root()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wd = await NewWorkDirectoryAsync(accessor);

        var creates = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            DysonMetaAgentRoots.GetOrCreateAsync(sessions, wd, async ct =>
            {
                Interlocked.Increment(ref creates);
                await Task.Delay(30, ct);
                return await sessions.CreateSessionAsync(MetaRequest(wd), ct);
            }))));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.IsError ? r.Error : null));
        Assert.Equal(1, creates);
        Assert.Single(results.Select(r => r.Value.Id).Distinct());
        Assert.Equal(1, results.Count(r => r.Value.Created));
        Assert.Equal(1, await CountMetaRootsAsync(sessions, wd));
    }

    [Fact]
    public async Task GetOrCreate_isolates_work_directories()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wdA = await NewWorkDirectoryAsync(accessor);
        var wdB = await NewWorkDirectoryAsync(accessor);

        var a = await DysonMetaAgentRoots.GetOrCreateAsync(sessions, wdA, ct => sessions.CreateSessionAsync(MetaRequest(wdA), ct));
        var b = await DysonMetaAgentRoots.GetOrCreateAsync(sessions, wdB, ct => sessions.CreateSessionAsync(MetaRequest(wdB), ct));

        Assert.True(a.IsSuccess && b.IsSuccess);
        Assert.NotEqual(a.Value.Id, b.Value.Id);
        Assert.True(a.Value.Created && b.Value.Created);
    }

    [Fact]
    public async Task Storage_guard_ignores_other_subjects_and_non_meta_rows()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wd = await NewWorkDirectoryAsync(accessor);

        await SeedAsync(accessor, wd, "someone-else", DysonAgentModes.MetaAgent, T0, T0);
        await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.Work, T0, T0);
        await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgentDrone, T0, T0);

        var created = await sessions.CreateSessionAsync(MetaRequest(wd));
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);

        // Same subject + wd is now refused, a child Meta row (parent set) is not a root and is not guarded.
        var second = await sessions.CreateSessionAsync(MetaRequest(wd));
        Assert.True(second.IsError);
        Assert.Equal(DysonSessionPolicy.MetaRootExistsMessage, second.Error);
    }

    [Fact]
    public async Task Storage_guard_allows_exactly_one_parallel_root_meta_create_across_repository_instances()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var wd = await NewWorkDirectoryAsync(accessor);
            var repoA = DysonTempDb.Sessions(accessor);
            var repoB = DysonTempDb.Sessions(accessor);

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
                (i % 2 == 0 ? repoA : repoB).CreateSessionAsync(MetaRequest(wd)))));

            Assert.Equal(1, results.Count(r => r.IsSuccess));
            Assert.All(
                results.Where(r => r.IsError),
                r => Assert.Equal(DysonSessionPolicy.MetaRootExistsMessage, r.Error));
            Assert.Equal(1, await CountMetaRootsAsync(repoA, wd));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
        }
    }

    [Fact]
    public async Task GetOrCreate_returns_winner_when_storage_reports_root_exists()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wd = await NewWorkDirectoryAsync(accessor);

        // Simulates another process inserting between our find and our create.
        Guid? winner = null;
        var result = await DysonMetaAgentRoots.GetOrCreateAsync(sessions, wd, async ct =>
        {
            var other = await sessions.CreateSessionAsync(MetaRequest(wd), ct);
            winner = other.Value;
            return await sessions.CreateSessionAsync(MetaRequest(wd), ct);
        });

        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
        Assert.Equal(winner, result.Value.Id);
        Assert.False(result.Value.Created);
    }

    [Fact]
    public async Task GetOrCreate_cancelled_while_queued_releases_the_gate()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wd = await NewWorkDirectoryAsync(accessor);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = DysonMetaAgentRoots.GetOrCreateAsync(sessions, wd, async ct =>
        {
            entered.SetResult();
            await release.Task;
            return await sessions.CreateSessionAsync(MetaRequest(wd), ct);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cts = new CancellationTokenSource();
        var queued = DysonMetaAgentRoots.GetOrCreateAsync(
            sessions, wd, ct => sessions.CreateSessionAsync(MetaRequest(wd), ct), cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);

        // Pre-cancelled token never takes the gate either.
        using var already = new CancellationTokenSource();
        await already.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DysonMetaAgentRoots.GetOrCreateAsync(
            sessions, wd, ct => sessions.CreateSessionAsync(MetaRequest(wd), ct), already.Token));

        release.SetResult();
        var first = await holder;
        Assert.True(first.IsSuccess && first.Value.Created);

        var after = await DysonMetaAgentRoots.GetOrCreateAsync(
            sessions, wd, ct => sessions.CreateSessionAsync(MetaRequest(wd), ct));
        Assert.True(after.IsSuccess, after.IsError ? after.Error : null);
        Assert.Equal(first.Value.Id, after.Value.Id);
        Assert.False(after.Value.Created);
    }

    [Fact]
    public async Task GetOrCreate_cancelled_inside_create_releases_the_gate()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wd = await NewWorkDirectoryAsync(accessor);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DysonMetaAgentRoots.GetOrCreateAsync(
            sessions, wd, _ => throw new OperationCanceledException()));

        var after = await DysonMetaAgentRoots.GetOrCreateAsync(
            sessions, wd, ct => sessions.CreateSessionAsync(MetaRequest(wd), ct));
        Assert.True(after.IsSuccess && after.Value.Created);
    }

    [Fact]
    public async Task Legacy_duplicate_roots_are_reused_not_merged_or_touched()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var sessions = DysonTempDb.Sessions(accessor);
        var wd = await NewWorkDirectoryAsync(accessor);

        var oldest = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0, T0.AddDays(1), "old");
        var middle = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0.AddDays(1), T0.AddDays(2), "middle");
        var newest = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0.AddDays(2), T0.AddDays(3), "newest");
        var child = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgentDrone, T0, T0.AddDays(9), "drone", parent: oldest);
        foreach (var id in new[] { oldest, middle, newest })
            await AddTurnAsync(accessor, id, $"turn of {id:N}");

        var before = await SnapshotAsync(accessor);

        var creates = 0;
        var result = await DysonMetaAgentRoots.GetOrCreateAsync(sessions, wd, async ct =>
        {
            Interlocked.Increment(ref creates);
            return await sessions.CreateSessionAsync(MetaRequest(wd), ct);
        });

        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
        Assert.Equal(newest, result.Value.Id);
        Assert.False(result.Value.Created);
        Assert.Equal(0, creates);
        Assert.Equal(before, await SnapshotAsync(accessor));
        Assert.Equal(3, await CountMetaRootsAsync(sessions, wd));
        Assert.NotEqual(Guid.Empty, child);

        // A direct raw create is still refused (legacy rows count as "exists") and changes nothing.
        var raw = await sessions.CreateSessionAsync(MetaRequest(wd));
        Assert.Equal(DysonSessionPolicy.MetaRootExistsMessage, raw.Error);
        Assert.Equal(before, await SnapshotAsync(accessor));
    }

    [Fact]
    public async Task Remote_ListSessions_returns_work_roots_and_only_the_current_meta_root()
    {
        using var fixture = new DysonRemoteServiceFixture();
        var accessor = fixture.Accessor;
        var wd = await NewWorkDirectoryAsync(accessor);
        var work1 = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.Work, T0, T0.AddDays(5));
        var work2 = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.Plan, T0, T0.AddDays(1));
        await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0, T0.AddDays(2));
        var current = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0.AddDays(1), T0.AddDays(3));
        await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0.AddDays(-1), T0.AddDays(-1));
        var before = await SnapshotAsync(accessor);

        await using var registry = new DysonSessionRuntimeRegistry(new NoLoadScopeFactory(DysonTempDb.Sessions(accessor)));
        var facade = new DysonRemoteSessionFacade(fixture.Services.GetRequiredService<IServiceScopeFactory>(), registry);

        var listed = await facade.ListSessionsAsync(wd);
        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal([work1, current, work2], listed.Value.Select(s => s.Id).ToArray());
        Assert.Single(listed.Value, s => s.IsMetaAgent);

        // Same answer as the desktop selector, and stable across calls.
        var desktop = DysonMetaAgentRoots.SelectCurrent((await DysonTempDb.Sessions(accessor).ListSessionsAsync(wd)).Value);
        Assert.Equal(desktop!.Id, listed.Value.Single(s => s.IsMetaAgent).Id);
        var again = await facade.ListSessionsAsync(wd);
        Assert.Equal(listed.Value.Select(s => s.Id), again.Value.Select(s => s.Id));

        // Hiding older roots from the list never mutates them.
        Assert.Equal(before, await SnapshotAsync(accessor));
    }

    [Fact]
    public async Task Remote_ListSessions_keeps_an_idle_meta_root_and_a_lone_work_list()
    {
        using var fixture = new DysonRemoteServiceFixture();
        var accessor = fixture.Accessor;
        var wd = await NewWorkDirectoryAsync(accessor);
        var meta = await SeedAsync(accessor, wd, DysonSubjects.Local, DysonAgentModes.MetaAgent, T0, T0);

        await using var registry = new DysonSessionRuntimeRegistry(new NoLoadScopeFactory(DysonTempDb.Sessions(accessor)));
        var facade = new DysonRemoteSessionFacade(fixture.Services.GetRequiredService<IServiceScopeFactory>(), registry);

        var listed = await facade.ListSessionsAsync(wd);
        var only = Assert.Single(listed.Value);
        Assert.Equal(meta, only.Id);
        Assert.True(only.IsMetaAgent);
        Assert.False(only.IsBusy);
    }

    private sealed class NoLoadScopeFactory(IDysonSessionRepository sessions) : IDysonSessionRuntimeScopeFactory
    {
        public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            var runtime = new DysonSessionRuntime(
                new DysonTempDb.MutableSubjectContext(subjectId), sessions, new NoFactory());
            return Task.FromResult(Result<RuntimeScopeLease, string>.AsValue(new RuntimeScopeLease(subjectId, runtime)));
        }
    }

    private sealed class NoFactory : IDysonAgentSessionRuntimeFactory
    {
        public Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
            DysonAgentSessionRuntimeCreateRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
            Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // ---- helpers ---------------------------------------------------------------------------

    internal static DysonSessionCreateRequest MetaRequest(Guid wd) => new()
    {
        AgentMode = DysonAgentModes.MetaAgent,
        WorkDirectoryId = wd,
        Title = "Meta",
        SystemPromptSnapshot = "test",
    };

    internal static DysonSessionSummary Summary(Guid id, DateTime created, DateTime activity) => new()
    {
        Id = id,
        AgentMode = DysonAgentModes.MetaAgent,
        CreatedUtc = created,
        LastActivityUtc = activity,
    };

    internal static async Task<Guid> NewWorkDirectoryAsync(DysonDbAccessor accessor, string subject = DysonSubjects.Local)
    {
        var root = Path.Combine(Path.GetTempPath(), $"dyson-meta-roots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var wd = await DysonTempDb.WorkDirectories(accessor, DysonTempDb.Subject(subject)).CreateAsync(root, "WD");
        Assert.True(wd.IsSuccess, wd.IsError ? wd.Error : null);
        return wd.Value;
    }

    internal static async Task<int> CountMetaRootsAsync(DysonSessionRepository sessions, Guid wd)
    {
        var list = await sessions.ListSessionsAsync(wd, rootsOnly: true);
        return list.Value.Count(s => DysonSessionPolicy.IsMetaAgent(s.AgentMode));
    }

    /// <summary>Inserts a row directly, bypassing the repository guard (legacy / other-subject data).</summary>
    internal static async Task<Guid> SeedAsync(
        DysonDbAccessor accessor,
        Guid wd,
        string subject,
        string mode,
        DateTime created,
        DateTime activity,
        string? title = null,
        Guid? parent = null)
    {
        var id = Guid.NewGuid();
        await accessor.RunAsync(async (db, ct) =>
        {
            db.Sessions.Add(new DysonSessionEntity
            {
                Id = id,
                SubjectId = subject,
                AgentMode = mode,
                WorkDirectoryId = wd,
                ParentSessionId = parent,
                Title = title,
                SystemPromptSnapshot = "seed",
                CreatedUtc = created,
                UpdatedUtc = activity,
                LastActivityUtc = activity,
            });
            await db.SaveChangesAsync(ct);
        });
        return id;
    }

    private static Task AddTurnAsync(DysonDbAccessor accessor, Guid sessionId, string text) =>
        accessor.RunAsync(async (db, ct) =>
        {
            db.Turns.Add(new DysonTurnEntity
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                Sequence = 1,
                Kind = DysonAgentTurnKind.Normal,
                Instruction = text,
                ToolStateJson = "{}",
                CreatedUtc = T0,
            });
            await db.SaveChangesAsync(ct);
        });

    /// <summary>Every session and turn row, flattened to comparable text.</summary>
    internal static Task<string> SnapshotAsync(DysonDbAccessor accessor) =>
        accessor.RunAsync(async (db, ct) =>
        {
            var sessions = await db.Sessions.AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);
            var turns = await db.Turns.AsNoTracking().OrderBy(t => t.Id).ToListAsync(ct);
            return string.Join(
                "\n",
                sessions.Select(s => $"S|{s.Id}|{s.ParentSessionId}|{s.AgentMode}|{s.Title}|{s.CreatedUtc:O}|{s.LastActivityUtc:O}|{s.Status}")
                    .Concat(turns.Select(t => $"T|{t.Id}|{t.SessionId}|{t.Instruction}")));
        });

    private static void TryDelete(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(path + suffix); } catch { /* best effort */ }
        }
    }
}
