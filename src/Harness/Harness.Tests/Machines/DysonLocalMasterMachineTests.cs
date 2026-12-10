using DysonHarness;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests.Machines;

/// <summary>The local master machine is a projection of the in-process facade: same DTOs, no behaviour of its own.</summary>
public class DysonLocalMasterMachineTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly DysonSessionEventPublisher _publisher;
        private readonly Dictionary<Guid, DysonAgentSession> _sessions = [];

        public DysonDbAccessor Accessor { get; }
        public DysonMessageBus Bus { get; } = new();
        public DysonSessionRuntimeRegistry Registry { get; }
        public DysonRemoteSessionFacade Facade { get; }
        public DysonLocalMasterMachine Machine { get; }
        public IDysonSessionRepository Sessions { get; }
        public Guid WorkDirectoryId { get; private set; }
        public Guid RootId { get; private set; }

        private Fixture()
        {
            Accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            var accessor = Accessor;
            var services = new ServiceCollection();
            services.AddScoped<IDysonSessionRepository>(_ => DysonTempDb.Sessions(accessor));
            services.AddScoped<IDysonPlanRepository>(_ => DysonTempDb.Plans(accessor));
            services.AddScoped<IDysonWorkDirectoryRepository>(_ => DysonTempDb.WorkDirectories(accessor));
            services.AddScoped<IDysonMetaScratchFileRepository>(_ => DysonTempDb.ScratchFiles(accessor));
            _services = services.BuildServiceProvider();
            Sessions = DysonTempDb.Sessions(accessor);
            _publisher = new DysonSessionEventPublisher(Bus);
            Registry = new DysonSessionRuntimeRegistry(new ScopeFactory(this));
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            Facade = new DysonRemoteSessionFacade(scopes, Registry, Bus);
            Machine = new DysonLocalMasterMachine(Facade, scopes, Bus);
        }

        /// <summary>Persists a child of <paramref name="parentId"/> and serves it from the loader (hydrated when the parent loads).</summary>
        public async Task<Guid> AddSessionAsync(Guid? parentId, string mode, int runtimeId = 1)
        {
            var created = await Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = runtimeId,
                ParentSessionId = parentId,
                AgentMode = mode,
                Title = "child",
                SystemPromptSnapshot = "x",
                WorkDirectoryId = WorkDirectoryId,
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            _sessions[created.Value] = new StubSession(mode, Sessions, created.Value, runtimeId);
            return created.Value;
        }

        /// <summary>Links a stub session under a stub parent in the live tree (what hydration does for children that survive recovery).</summary>
        public void Link(Guid parentId, Guid childId) => _sessions[parentId].RestoreRegisteredSubagent(_sessions[childId]);

        public static async Task<Fixture> StartAsync()
        {
            var f = new Fixture();
            f.WorkDirectoryId = await DysonMetaAgentRootsTests.NewWorkDirectoryAsync(f.Accessor);
            var created = await f.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = 0,
                AgentMode = DysonAgentModes.MetaAgent,
                Title = "meta",
                SystemPromptSnapshot = "meta",
                WorkDirectoryId = f.WorkDirectoryId,
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            f.RootId = created.Value;
            f._sessions[f.RootId] = new StubSession(DysonAgentModes.MetaAgent, f.Sessions, f.RootId);
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            _publisher.Dispose();
            await _services.DisposeAsync();
            Bus.Dispose();
            _connection.Dispose();
        }

        private sealed class ScopeFactory(Fixture owner) : IDysonSessionRuntimeScopeFactory
        {
            public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default)
            {
                var runtime = new DysonSessionRuntime(
                    new DysonTempDb.MutableSubjectContext(subjectId),
                    owner.Sessions,
                    new Loader(owner),
                    owner._publisher);
                return Task.FromResult(Result<RuntimeScopeLease, string>.AsValue(new RuntimeScopeLease(subjectId, runtime)));
            }
        }

        private sealed class Loader(Fixture owner) : IDysonAgentSessionRuntimeFactory
        {
            public Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
                DysonAgentSessionRuntimeCreateRequest request, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
                Guid sessionId, CancellationToken cancellationToken = default) =>
                Task.FromResult(owner._sessions.TryGetValue(sessionId, out var session)
                    ? Result<DysonAgentSessionRuntimeLease, string>.AsValue(
                        new DysonAgentSessionRuntimeLease(session, static () => ValueTask.CompletedTask))
                    : Result<DysonAgentSessionRuntimeLease, string>.AsError("Session not found."));
        }
    }

    [Fact]
    public async Task ListWorkDirectories_returns_the_facade_dtos()
    {
        await using var f = await Fixture.StartAsync();

        var viaMachine = await f.Machine.ListWorkDirectoriesAsync();
        var direct = await f.Facade.ListWorkDirectoriesAsync();

        Assert.True(viaMachine.IsSuccess, viaMachine.IsError ? viaMachine.Error : null);
        Assert.Equal(direct.Value, viaMachine.Value);
        Assert.Contains(viaMachine.Value, w => w.Id == f.WorkDirectoryId);
    }

    [Fact]
    public async Task Local_machine_is_connected_with_every_capability()
    {
        await using var f = await Fixture.StartAsync();

        Assert.True(f.Machine.Id.IsLocal);
        Assert.False(f.Machine.IsRemote);
        Assert.Equal(DysonMachineConnectionState.Connected, f.Machine.State);
        Assert.Equal(DysonMachineCapabilities.All, f.Machine.Capabilities);
    }

    [Fact]
    public async Task OpenMeta_binds_the_meta_root_and_GetConversation_matches_the_facade()
    {
        await using var f = await Fixture.StartAsync();

        var opened = await f.Machine.OpenMetaAsync(f.WorkDirectoryId);

        Assert.True(opened.IsSuccess, opened.IsError ? opened.Error : null);
        await using var channel = opened.Value;
        Assert.Equal(f.RootId, channel.SessionId);
        Assert.Equal(f.WorkDirectoryId, channel.WorkDirectoryId);

        var viaChannel = await channel.GetConversationAsync(channel.SessionId, null, null, DysonRemoteSessionFacade.DefaultConversationLimit, default);
        var direct = await f.Facade.GetConversationAsync(f.RootId);
        Assert.True(viaChannel.IsSuccess, viaChannel.IsError ? viaChannel.Error : null);
        Assert.Equal(direct.Value.HasMore, viaChannel.Value.HasMore);
        Assert.Equal(direct.Value.Turns, viaChannel.Value.Turns);

        var agents = await channel.ListAgentsAsync(default);
        var directAgents = await f.Facade.ListMetaAgentsAsync(f.RootId);
        Assert.True(agents.IsSuccess, agents.IsError ? agents.Error : null);
        Assert.Equal(directAgents.Value.Agents, agents.Value.Agents);
    }

    [Fact]
    public async Task ListPlans_matches_the_facade_and_scratch_is_newest_first()
    {
        await using var f = await Fixture.StartAsync();
        var plans = DysonTempDb.Plans(f.Accessor);
        Assert.True((await plans.CreateAsync(f.WorkDirectoryId, DysonPlanKind.MetaPlan, "Plan A", "# a", null)).IsSuccess);
        Assert.True((await plans.CreateAsync(f.WorkDirectoryId, DysonPlanKind.MetaPlan, "Plan B", "# b", null)).IsSuccess);
        var scratch = DysonTempDb.ScratchFiles(f.Accessor);
        var older = await scratch.CreateAsync(f.WorkDirectoryId, "older", "one");
        await Task.Delay(20);
        var newer = await scratch.CreateAsync(f.WorkDirectoryId, "newer", "three");
        Assert.True(older.IsSuccess && newer.IsSuccess);

        await using var channel = (await f.Machine.OpenMetaAsync(f.WorkDirectoryId)).Value;
        var viaChannel = await channel.ListPlansAsync(default);
        var direct = await f.Facade.ListPlansAsync(f.WorkDirectoryId);
        var listed = await channel.ListScratchAsync(default);

        Assert.True(viaChannel.IsSuccess, viaChannel.IsError ? viaChannel.Error : null);
        Assert.Equal(direct.Value, viaChannel.Value);
        Assert.Equal(2, viaChannel.Value.Count);
        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal([newer.Value, older.Value], listed.Value.Select(s => s.Id).ToArray());
        Assert.Equal(5, listed.Value[0].Chars);
        Assert.Equal(DateTimeKind.Utc, listed.Value[0].UpdatedUtc.Kind);
    }

    [Fact]
    public async Task GetTodos_projects_the_session_todo_rows_and_StopAgent_refuses_the_root_and_unknown_ids()
    {
        await using var f = await Fixture.StartAsync();
        var created = await f.Sessions.CreateTodoAsync(new DysonSessionTodoCreateRequest
        {
            SessionId = f.RootId,
            TaskCode = "T1",
            DisplayName = "first",
            Status = DysonSessionTodoStatus.Ongoing,
            Comments = ["note"],
        });
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        await using var channel = (await f.Machine.OpenMetaAsync(f.WorkDirectoryId)).Value;

        var todos = await channel.GetTodosAsync(f.RootId, default);
        var stopUnknown = await channel.StopAgentAsync(Guid.NewGuid(), default);
        var stopRoot = await channel.StopAgentAsync(f.RootId, default);

        Assert.True(todos.IsSuccess, todos.IsError ? todos.Error : null);
        var todo = Assert.Single(todos.Value);
        Assert.Equal(("T1", "first", "Ongoing"), (todo.TaskCode, todo.DisplayName, todo.Status));
        Assert.Equal(["note"], todo.Comments);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, stopUnknown.Error);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaDescendantError, stopRoot.Error);
    }

    [Fact]
    public async Task GetSessionTodos_allows_descendants_and_refuses_sessions_outside_a_meta_tree()
    {
        await using var f = await Fixture.StartAsync();
        var child = await f.AddSessionAsync(f.RootId, DysonAgentModes.Work);
        var grandchild = await f.AddSessionAsync(child, DysonAgentModes.Work, runtimeId: 2);
        var plain = await f.AddSessionAsync(null, DysonAgentModes.Work, runtimeId: 0);
        Assert.True((await f.Sessions.CreateTodoAsync(new DysonSessionTodoCreateRequest
        {
            SessionId = grandchild, TaskCode = "G1", DisplayName = "deep", Comments = [],
        })).IsSuccess);

        var viaGrandchild = await f.Facade.GetSessionTodosAsync(grandchild);
        var viaPlain = await f.Facade.GetSessionTodosAsync(plain);
        var viaUnknown = await f.Facade.GetSessionTodosAsync(Guid.NewGuid());

        Assert.True(viaGrandchild.IsSuccess, viaGrandchild.IsError ? viaGrandchild.Error : null);
        Assert.Equal("G1", Assert.Single(viaGrandchild.Value).TaskCode);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaDescendantError, viaPlain.Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, viaUnknown.Error);

        var fixture = DysonRemoteToolCallsTests.Load<List<TodoDto>>("hub-session-todos.json", out var node);
        Assert.Equal(["Complete", "Ongoing"], fixture.Select(t => t.Status));
        DysonRemoteToolCallsTests.AssertSameKeys(
            node.AsArray()[1]!, System.Text.Json.JsonSerializer.SerializeToNode(viaGrandchild.Value[0], DysonRemoteToolCallsTests.HubJson)!);
        var args = DysonRemoteToolCallsTests.Parse("hub-stop-agent-args.json").AsArray();
        Assert.True(Guid.TryParse(args[0]!.GetValue<string>(), out _));
        Assert.Single(args);
    }

    [Fact]
    public async Task StopAgent_stops_a_live_descendant_subtree_and_persists_Stopped()
    {
        await using var f = await Fixture.StartAsync();
        await using var channel = (await f.Machine.OpenMetaAsync(f.WorkDirectoryId)).Value;
        // First load runs restart recovery (Active descendants become Interrupted), so add the children afterwards and link them live.
        Assert.True((await f.Facade.GetSessionTodosAsync(f.RootId)).IsSuccess);
        var child = await f.AddSessionAsync(f.RootId, DysonAgentModes.Work);
        var grandchild = await f.AddSessionAsync(child, DysonAgentModes.Work, runtimeId: 2);
        f.Link(f.RootId, child);
        f.Link(child, grandchild);

        var stopped = await channel.StopAgentAsync(child, default);
        var again = await channel.StopAgentAsync(child, default);

        Assert.True(stopped.IsSuccess, stopped.IsError ? stopped.Error : null);
        Assert.True(again.IsSuccess);
        Assert.Equal(DysonSessionStatus.Stopped, (await f.Sessions.GetFullSessionAsync(child)).Value.Session.Status);
        Assert.Equal(DysonSessionStatus.Stopped, (await f.Sessions.GetFullSessionAsync(grandchild)).Value.Session.Status);
        Assert.Equal(DysonSessionStatus.Active, (await f.Sessions.GetFullSessionAsync(f.RootId)).Value.Session.Status);
    }

    [Fact]
    public async Task Files_list_the_work_root_like_the_facade()
    {
        await using var f = await Fixture.StartAsync();
        var root = (await DysonTempDb.WorkDirectories(f.Accessor).GetAsync(f.WorkDirectoryId)).Value.AbsolutePath;
        await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "hello");
        Directory.CreateDirectory(Path.Combine(root, "sub"));

        var viaMachine = await f.Machine.Files.ListAsync(f.WorkDirectoryId, "", default);
        var direct = await f.Facade.ListWorkDirectoryEntriesAsync(f.WorkDirectoryId, "");
        var read = await f.Machine.Files.ReadAsync(f.WorkDirectoryId, "a.txt", default);

        Assert.True(viaMachine.IsSuccess, viaMachine.IsError ? viaMachine.Error : null);
        Assert.Equal(direct.Value.Entries, viaMachine.Value.Entries);
        Assert.Equal(["a.txt", "sub"], viaMachine.Value.Entries.Select(e => e.Name).Order().ToArray());
        Assert.True(read.IsSuccess, read.IsError ? read.Error : null);
        Assert.Equal("hello", read.Value.Text);
    }

    [Fact]
    public async Task Files_open_media_streams_a_byte_range()
    {
        await using var f = await Fixture.StartAsync();
        var root = (await DysonTempDb.WorkDirectories(f.Accessor).GetAsync(f.WorkDirectoryId)).Value.AbsolutePath;
        await File.WriteAllBytesAsync(Path.Combine(root, "clip.mp3"), Enumerable.Range(0, 100).Select(i => (byte)i).ToArray());
        var read = await f.Machine.Files.ReadAsync(f.WorkDirectoryId, "clip.mp3", default);
        Assert.True(read.IsSuccess, read.IsError ? read.Error : null);
        Assert.NotNull(read.Value.MediaToken);

        await using var partial = (await f.Machine.Files.OpenMediaAsync(read.Value.MediaToken!, "bytes=10-19", null, default)).Value;
        using var copy = new MemoryStream();
        await partial.Body.CopyToAsync(copy);
        await using var whole = (await f.Machine.Files.OpenMediaAsync(read.Value.MediaToken!, null, null, default)).Value;
        var missing = await f.Machine.Files.OpenMediaAsync("nope", null, null, default);

        Assert.Equal(206, partial.StatusCode);
        Assert.Equal("bytes 10-19/100", partial.ContentRange);
        Assert.Equal(Enumerable.Range(10, 10).Select(i => (byte)i).ToArray(), copy.ToArray());
        Assert.Equal(200, whole.StatusCode);
        Assert.Equal(100, whole.ContentLength);
        Assert.True(missing.IsError);
    }

    [Fact]
    public async Task Registry_resolves_local_and_rejects_an_unknown_remote()
    {
        await using var f = await Fixture.StartAsync();
        var registry = new DysonMasterMachineRegistry(f.Machine);

        var local = registry.Get(DysonMachineId.Local);
        var unknown = registry.Get(DysonMachineId.Remote(Guid.NewGuid()));

        Assert.True(local.IsSuccess);
        Assert.Same(f.Machine, local.Value);
        Assert.True(unknown.IsError);
        Assert.Equal(DysonMasterMachineRegistry.UnknownMachineError, unknown.Error);
        Assert.Same(f.Machine, Assert.Single(registry.Connected));
    }

    [Fact]
    public async Task Registry_registers_a_remote_machine_and_follows_its_state()
    {
        await using var f = await Fixture.StartAsync();
        var registry = new DysonMasterMachineRegistry(f.Machine);
        var fake = new FakeRemote(Guid.NewGuid());
        var changes = 0;
        registry.Changed += () => changes++;

        Assert.True(registry.Register(fake).IsSuccess);
        Assert.Equal(2, registry.Connected.Count);
        fake.Set(DysonMachineConnectionState.Offline);
        Assert.Single(registry.Connected);
        Assert.Equal(2, changes);
        Assert.Same(fake, registry.Get(fake.Id).Value);
        Assert.True(registry.Register(f.Machine).IsError);

        Assert.True(registry.Unregister(fake.Id.PeerId).IsSuccess);
        Assert.Equal(3, changes);
        Assert.True(registry.Get(fake.Id).IsError);
        Assert.True(registry.Unregister(fake.Id.PeerId).IsError);
        fake.Set(DysonMachineConnectionState.Connected);
        Assert.Equal(3, changes); // unregistered: its state no longer raises Changed
    }

    [Fact]
    public void MachineId_round_trips_through_text()
    {
        var peer = Guid.NewGuid();

        Assert.Equal("local", DysonMachineId.Local.ToString());
        Assert.Equal(DysonMachineId.Local, DysonMachineId.Parse("LOCAL").Value);
        Assert.Equal(DysonMachineId.Remote(peer), DysonMachineId.Parse(DysonMachineId.Remote(peer).ToString()).Value);
        Assert.True(DysonMachineId.Parse("nonsense").IsError);
        Assert.True(DysonMachineId.Parse(Guid.Empty.ToString()).IsError);
        Assert.True(DysonMachineId.Remote(Guid.Empty).IsLocal);
    }

    private sealed class FakeRemote(Guid peerId) : IDysonMasterMachine
    {
        public DysonMachineId Id { get; } = DysonMachineId.Remote(peerId);
        public string DisplayName => "fake";
        public bool IsRemote => true;
        public DysonMachineCapabilities Capabilities => DysonMachineCapabilities.None;
        public DysonMachineConnectionState State { get; private set; } = DysonMachineConnectionState.Connected;
        public event Action<DysonMachineConnectionState>? StateChanged;
        public IDysonWorkDirectoryBrowser Files => throw new NotSupportedException();

        public void Set(DysonMachineConnectionState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }

        public Task<Result<IReadOnlyList<WorkDirectoryDto>, string>> ListWorkDirectoriesAsync(CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IDysonMetaAgentChannel, string>> OpenMetaAsync(Guid workDirectoryId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession : DysonAgentSession
    {
        public StubSession(string mode, IDysonSessionRepository store, Guid persistenceId, int runtimeId = 0)
            : base(mode, new DysonAgentSessionConfig(), new StubProvider())
        {
            SessionStore = store;
            SetPersistenceId(persistenceId);
            Id = runtimeId;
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

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(string prompt, CancellationToken cancellationToken = default)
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
