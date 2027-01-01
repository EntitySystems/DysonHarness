using System.Text.Json;
using System.Text.Json.Nodes;
using DysonHarness;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>
/// Remote Meta panel facade: agent tree projection, plan list/detail, and the throttled live feed
/// (real <see cref="DysonSessionEventPublisher"/> on the runtime, so session events reach the bus the same way as in the app).
/// </summary>
public class DysonRemoteMetaPanelTests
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
        public IDysonSessionRepository Sessions { get; }
        public Guid WorkDirectoryId { get; private set; }
        public Guid RootId { get; private set; }
        public Guid Drone1 { get; private set; }
        public Guid Drone2 { get; private set; }
        public Guid LiveGrandchild { get; private set; }
        public Guid PersistedGrandchild { get; private set; }
        public Guid WorkSessionId { get; private set; }
        public StubSession Root { get; private set; } = null!;
        public StubSession Drone1Session { get; private set; } = null!;
        public StubSession Drone2Session { get; private set; } = null!;
        public StubSession GrandchildSession { get; private set; } = null!;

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
            Facade = new DysonRemoteSessionFacade(_services.GetRequiredService<IServiceScopeFactory>(), Registry, Bus);
        }

        public static async Task<Fixture> StartAsync(
            DysonAgentProvider? rootProvider = null, DysonAgentProvider? drone2Provider = null)
        {
            var f = new Fixture();
            f.WorkDirectoryId = await DysonMetaAgentRootsTests.NewWorkDirectoryAsync(f.Accessor);

            f.RootId = await f.CreateRowAsync(0, null, DysonAgentModes.MetaAgent, "meta");
            f.Drone1 = await f.CreateRowAsync(1, f.RootId, DysonAgentModes.MetaAgentDrone, "drone one");
            f.Drone2 = await f.CreateRowAsync(2, f.RootId, DysonAgentModes.MetaAgentDrone, "drone two");
            f.LiveGrandchild = await f.CreateRowAsync(1, f.Drone1, DysonAgentModes.Drone, "live worker");
            f.PersistedGrandchild = await f.CreateRowAsync(2, f.Drone1, DysonAgentModes.Explore, "persisted worker");
            f.WorkSessionId = await f.CreateRowAsync(0, null, DysonAgentModes.Work, "work");

            f.Root = f.Track(new StubSession(DysonAgentModes.MetaAgent, f.Sessions, f.RootId, rootProvider));
            f.Drone1Session = new StubSession(DysonAgentModes.MetaAgentDrone, f.Sessions, f.Drone1);
            f.Drone2Session = new StubSession(DysonAgentModes.MetaAgentDrone, f.Sessions, f.Drone2, drone2Provider);
            f.GrandchildSession = new StubSession(DysonAgentModes.Drone, f.Sessions, f.LiveGrandchild);
            f.Root.RegisterForTest(f.Drone1Session);
            f.Root.RegisterForTest(f.Drone2Session);
            f.Drone1Session.RegisterForTest(f.GrandchildSession);
            f.Track(new StubSession(DysonAgentModes.Work, f.Sessions, f.WorkSessionId));
            return f;
        }

        private StubSession Track(StubSession session)
        {
            _sessions[session.PersistenceId] = session;
            return session;
        }

        public async Task<Guid> CreateRowAsync(int runtimeId, Guid? parent, string mode, string title)
        {
            var created = await Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = runtimeId,
                ParentSessionId = parent,
                AgentMode = mode,
                Title = title,
                SystemPromptSnapshot = title,
                WorkDirectoryId = WorkDirectoryId,
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            return created.Value;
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

    /// <summary>Collects pushes; waits poll with a hard timeout instead of fixed sleeps.</summary>
    private sealed class Recorder
    {
        private readonly object _gate = new();
        private readonly List<MetaAgentsDto> _agents = [];
        private readonly List<IReadOnlyList<PlanDto>> _plans = [];
        private readonly List<(Guid WorkDirectoryId, IReadOnlyList<ScratchFileSummaryDto> Files)> _scratch = [];
        private readonly List<MetaHudDto?> _huds = [];

        public int AgentPushes { get { lock (_gate) return _agents.Count; } }
        public int PlanPushes { get { lock (_gate) return _plans.Count; } }
        public int ScratchPushes { get { lock (_gate) return _scratch.Count; } }
        public int HudPushes { get { lock (_gate) return _huds.Count; } }
        public MetaHudDto? LastHud { get { lock (_gate) return _huds[^1]; } }
        public (Guid WorkDirectoryId, IReadOnlyList<ScratchFileSummaryDto> Files) LastScratch { get { lock (_gate) return _scratch[^1]; } }
        public MetaAgentsDto LastAgents { get { lock (_gate) return _agents[^1]; } }
        public IReadOnlyList<PlanDto> LastPlans { get { lock (_gate) return _plans[^1]; } }

        public void OnAgents(Guid _, MetaAgentsDto dto)
        {
            lock (_gate)
                _agents.Add(dto);
        }

        public void OnPlans(Guid _, IReadOnlyList<PlanDto> plans)
        {
            lock (_gate)
                _plans.Add(plans);
        }

        public void OnScratch(Guid workDirectoryId, IReadOnlyList<ScratchFileSummaryDto> files)
        {
            lock (_gate)
                _scratch.Add((workDirectoryId, files));
        }

        public void OnHud(Guid _, MetaHudDto? hud)
        {
            lock (_gate)
                _huds.Add(hud);
        }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Condition not met in time.");
                await Task.Delay(20);
            }
        }
    }

    // ---- Snapshot ----------------------------------------------------------------------------

    [Fact]
    public async Task ListMetaAgents_projects_tree_newest_first_with_live_and_persisted_fields()
    {
        await using var f = await Fixture.StartAsync();
        Assert.True(f.Drone2Session.TryMarkTerminal(DysonSessionStatus.Completed, "all  done\nsecond line"));

        var listed = await f.Facade.ListMetaAgentsAsync(f.RootId);

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal([f.Drone2, f.Drone1], listed.Value.Agents.Select(a => a.Id).ToArray());
        var done = listed.Value.Agents[0];
        Assert.Equal("Completed", done.Status);
        Assert.False(done.IsRunning);
        Assert.Equal("all done second line", done.Activity);
        Assert.Null(done.TodoDone);
        Assert.Null(done.TodoTotal);

        var running = listed.Value.Agents[1];
        Assert.Equal("Active", running.Status);
        Assert.True(running.IsRunning);
        Assert.Equal(DysonAgentModes.MetaAgentDrone, running.AgentMode);

        // Children ascending by subagent id: the live grandchild, then the persisted-only one.
        Assert.Equal([f.LiveGrandchild, f.PersistedGrandchild], running.Children.Select(c => c.Id).ToArray());
        var persisted = running.Children[1];
        Assert.Equal("persisted worker", persisted.Title);
        Assert.Null(persisted.ModelLabel);
        Assert.Null(persisted.Activity);
        Assert.Null(persisted.TodoTotal);
    }

    [Fact]
    public async Task ListMetaAgents_model_label_falls_back_to_the_nearest_ancestor()
    {
        var rootModel = OpenAiProvider("root-model");
        var ownModel = OpenAiProvider("own-model");
        await using var f = await Fixture.StartAsync(rootModel, ownModel);

        var listed = await f.Facade.ListMetaAgentsAsync(f.RootId);

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        var inherited = listed.Value.Agents.Single(a => a.Id == f.Drone1);
        var own = listed.Value.Agents.Single(a => a.Id == f.Drone2);
        Assert.Equal("root-model · test / root-model", inherited.ModelLabel);
        Assert.Equal("root-model · test / root-model", inherited.Children.Single(c => c.Id == f.LiveGrandchild).ModelLabel);
        Assert.Equal("own-model · test / own-model", own.ModelLabel);
        // Persisted-only nodes carry no live fields, so no fallback label either.
        Assert.Null(inherited.Children.Single(c => c.Id == f.PersistedGrandchild).ModelLabel);
    }

    private static OpenAiCompatibleAgentProvider OpenAiProvider(string slug)
    {
        var entity = new DysonModelProviderEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "test",
            ProviderKind = DysonProviderKinds.OpenAICompatible,
            BaseUrl = "https://a.example/v1",
            ApiKey = "sk-test",
            OpenAiApiMode = DysonOpenAiApiModes.Completions,
        };
        return new OpenAiCompatibleAgentProvider(entity, new DysonModelSlugEntity
        {
            Id = Guid.NewGuid(),
            ProviderId = entity.Id,
            Slug = slug,
            DisplayAlias = slug,
            Provider = entity,
        });
    }

    [Fact]
    public async Task ListMetaAgents_rejects_a_non_meta_session()
    {
        await using var f = await Fixture.StartAsync();

        var listed = await f.Facade.ListMetaAgentsAsync(f.WorkSessionId);

        Assert.True(listed.IsError);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaSessionError, listed.Error);
    }

    [Fact]
    public async Task ListPlans_includes_archived_and_unknown_directory_is_empty()
    {
        await using var f = await Fixture.StartAsync();
        var plans = DysonTempDb.Plans(f.Accessor);
        var a = await plans.CreateAsync(f.WorkDirectoryId, DysonPlanKind.MetaPlan, "Plan A", "# a", null);
        var b = await plans.CreateAsync(f.WorkDirectoryId, DysonPlanKind.MetaPlan, "Plan B", "# b", null);
        Assert.True(a.IsSuccess && b.IsSuccess);
        Assert.True((await plans.ArchiveAsync(a.Value, f.WorkDirectoryId)).IsSuccess);

        var listed = await f.Facade.ListPlansAsync(f.WorkDirectoryId);

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal(2, listed.Value.Count);
        Assert.NotNull(listed.Value.Single(p => p.Id == a.Value).ArchivedUtc);
        var live = listed.Value.Single(p => p.Id == b.Value);
        Assert.Null(live.ArchivedUtc);
        Assert.Equal("Draft", live.Status);
        Assert.Equal(DateTimeKind.Utc, live.UpdatedUtc.Kind);

        var unknown = await f.Facade.ListPlansAsync(Guid.NewGuid());
        Assert.True(unknown.IsSuccess, unknown.IsError ? unknown.Error : null);
        Assert.Empty(unknown.Value);
    }

    [Fact]
    public async Task GetPlan_returns_markdown_and_hides_missing_or_foreign_plans()
    {
        await using var f = await Fixture.StartAsync();
        var plans = DysonTempDb.Plans(f.Accessor);
        var created = await plans.CreateAsync(f.WorkDirectoryId, DysonPlanKind.MetaPlan, "Plan A", "# body", null);
        Assert.True(created.IsSuccess);
        var otherWd = await DysonMetaAgentRootsTests.NewWorkDirectoryAsync(f.Accessor);

        var found = await f.Facade.GetPlanAsync(f.WorkDirectoryId, created.Value);
        Assert.True(found.IsSuccess, found.IsError ? found.Error : null);
        Assert.Equal("# body", found.Value.Markdown);
        Assert.Equal("Plan A", found.Value.Title);

        var missing = await f.Facade.GetPlanAsync(f.WorkDirectoryId, created.Value + 1000);
        Assert.Equal(DysonRemoteSessionFacade.UnknownPlanError, missing.Error);
        var foreign = await f.Facade.GetPlanAsync(otherWd, created.Value);
        Assert.Equal(DysonRemoteSessionFacade.UnknownPlanError, foreign.Error);
    }

    // ---- Live feed ---------------------------------------------------------------------------

    [Fact]
    public async Task Feed_pushes_the_tree_when_a_nested_agent_changes()
    {
        await using var f = await Fixture.StartAsync();
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans)).Value;

        // A grandchild finishing: its event is published on its own and its drone's scope.
        Assert.True(f.GrandchildSession.TryMarkTerminal(DysonSessionStatus.Completed, "worker done"));

        await Recorder.WaitUntilAsync(() => rec.AgentPushes >= 1);
        var drone = rec.LastAgents.Agents.Single(a => a.Id == f.Drone1);
        Assert.Equal("Completed", drone.Children.Single(c => c.Id == f.LiveGrandchild).Status);
        Assert.Equal(0, rec.PlanPushes);
    }

    [Fact]
    public async Task Feed_follows_an_agent_spawned_after_subscribing()
    {
        await using var f = await Fixture.StartAsync();
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans)).Value;

        var spawnedId = await f.CreateRowAsync(3, f.RootId, DysonAgentModes.MetaAgentDrone, "drone three");
        var spawned = new StubSession(DysonAgentModes.MetaAgentDrone, f.Sessions, spawnedId);
        f.Root.RegisterForTest(spawned);
        f.Bus.Publish(
            DysonBusScopes.Session(f.RootId),
            new DysonSubagentSpawnedEvent(f.RootId, spawnedId, 3, "drone three", DysonAgentModes.MetaAgentDrone));
        await Recorder.WaitUntilAsync(() => rec.AgentPushes >= 1);
        Assert.Contains(rec.LastAgents.Agents, a => a.Id == spawnedId);

        // The id filter now knows the new node: its own status change is a push too.
        var before = rec.AgentPushes;
        Assert.True(spawned.TryMarkTerminal(DysonSessionStatus.Completed, "done"));
        await Recorder.WaitUntilAsync(() => rec.AgentPushes > before);
        Assert.Equal("Completed", rec.LastAgents.Agents.Single(a => a.Id == spawnedId).Status);
    }

    [Fact]
    public async Task Feed_ignores_unrelated_session_events()
    {
        await using var f = await Fixture.StartAsync();
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans)).Value;

        var stranger = Guid.NewGuid();
        f.Bus.Publish(
            DysonBusScopes.Session(stranger),
            new DysonSubagentStatusChangedEvent(stranger, Guid.NewGuid(), 1, DysonSessionStatus.Completed, false, "x"));
        // The root's own activity is not panel content either.
        f.Bus.Publish(
            DysonBusScopes.Session(f.RootId),
            new DysonSubagentActivityChangedEvent(f.RootId, 0, "meta", "thinking", true));

        await Task.Delay(800);
        Assert.Equal(0, rec.AgentPushes);
    }

    [Fact]
    public async Task Feed_pushes_plans_only_for_the_roots_work_directory()
    {
        await using var f = await Fixture.StartAsync();
        var plans = DysonTempDb.Plans(f.Accessor);
        var created = await plans.CreateAsync(f.WorkDirectoryId, DysonPlanKind.MetaPlan, "Plan A", "# a", null);
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans)).Value;

        var other = Guid.NewGuid();
        f.Bus.Publish(DysonBusScopes.WorkDirectory(other), new DysonPlansChangedEvent(other, 1));
        await Task.Delay(800);
        Assert.Equal(0, rec.PlanPushes);

        f.Bus.Publish(DysonBusScopes.WorkDirectory(f.WorkDirectoryId), new DysonPlansChangedEvent(f.WorkDirectoryId, created.Value));
        await Recorder.WaitUntilAsync(() => rec.PlanPushes >= 1);
        Assert.Equal(created.Value, Assert.Single(rec.LastPlans).Id);
    }

    // ---- Scratch files (C40) -----------------------------------------------------------------

    [Fact]
    public async Task ListScratchFiles_returns_newest_first_without_bodies_and_rejects_unknown_directories()
    {
        await using var f = await Fixture.StartAsync();
        var scratch = DysonTempDb.ScratchFiles(f.Accessor);
        var older = await scratch.CreateAsync(f.WorkDirectoryId, "Older", "abc");
        await Task.Delay(20);
        var newer = await scratch.CreateAsync(f.WorkDirectoryId, "Newer", "hello world");

        var listed = await f.Facade.ListScratchFilesAsync(f.WorkDirectoryId);

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal([newer.Value, older.Value], listed.Value.Select(s => s.Id).ToArray());
        Assert.Equal("Newer", listed.Value[0].Title);
        Assert.Equal(11, listed.Value[0].Chars);
        Assert.All(listed.Value, s => Assert.Equal(DateTimeKind.Utc, s.UpdatedUtc.Kind));

        var unknown = await f.Facade.ListScratchFilesAsync(Guid.NewGuid());
        Assert.True(unknown.IsError);
        Assert.Equal("unknown_work_directory", unknown.Error);
        Assert.True((await f.Facade.ListScratchFilesAsync(Guid.Empty)).IsError);
    }

    [Fact]
    public async Task ListScratchFiles_output_matches_the_contract_fixture_shape()
    {
        await using var f = await Fixture.StartAsync();
        await DysonTempDb.ScratchFiles(f.Accessor).CreateAsync(f.WorkDirectoryId, "Build notes", "x");

        var listed = await f.Facade.ListScratchFilesAsync(f.WorkDirectoryId);

        var fixture = DysonRemoteToolCallsTests.Load<List<ScratchFileSummaryDto>>("hub-scratch-files.json", out var node);
        Assert.Equal(2, fixture.Count);
        Assert.True(fixture[0].UpdatedUtc >= fixture[1].UpdatedUtc);
        DysonRemoteToolCallsTests.AssertSameKeys(node.AsArray()[0]!, JsonSerializer.SerializeToNode(listed.Value[0], DysonRemoteToolCallsTests.HubJson)!);

        var evt = DysonRemoteToolCallsTests.Load<JsonElement>("hub-event-scratch-changed.json", out var eventNode);
        Assert.Equal(JsonValueKind.Array, evt.ValueKind);
        Assert.True(Guid.TryParse(eventNode.AsArray()[0]!.GetValue<string>(), out _));
        DysonRemoteToolCallsTests.AssertSameKeys(node, eventNode.AsArray()[1]!);
    }

    [Fact]
    public async Task Feed_pushes_scratch_only_for_the_roots_work_directory()
    {
        await using var f = await Fixture.StartAsync();
        var id = (await DysonTempDb.ScratchFiles(f.Accessor).CreateAsync(f.WorkDirectoryId, "Notes", "body")).Value;
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans, onScratch: rec.OnScratch)).Value;

        var other = Guid.NewGuid();
        f.Bus.Publish(DysonBusScopes.WorkDirectory(other), new DysonMetaScratchFilesChangedEvent(other, 1));
        await Task.Delay(800);
        Assert.Equal(0, rec.ScratchPushes);

        f.Bus.Publish(DysonBusScopes.WorkDirectory(f.WorkDirectoryId), new DysonMetaScratchFilesChangedEvent(f.WorkDirectoryId, id));
        await Recorder.WaitUntilAsync(() => rec.ScratchPushes >= 1);
        Assert.Equal(f.WorkDirectoryId, rec.LastScratch.WorkDirectoryId);
        Assert.Equal(id, Assert.Single(rec.LastScratch.Files).Id);
    }

    [Fact]
    public async Task Feed_pushes_the_HUD_on_change_and_null_when_it_is_deleted()
    {
        await using var f = await Fixture.StartAsync();
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans, onHud: rec.OnHud)).Value;

        static IReadOnlyList<DysonA2uiMessage> Messages(JsonObject envelope)
        {
            var parsed = DysonA2uiValidator.Parse(new JsonArray(envelope).ToJsonString());
            Assert.False(parsed.IsError, parsed.IsError ? parsed.Error.ToWireJson() : null);
            return parsed.Value;
        }

        // A chat bubble is not a HUD change.
        f.Root.AppendDisplayInfoTurn("just a bubble");
        await Task.Delay(DysonRemoteSessionFacade.MetaPanelPushIntervalMs * 2);
        Assert.Equal(0, rec.HudPushes);

        var create = new JsonObject
        {
            ["version"] = "1.0",
            ["createSurface"] = new JsonObject
            {
                ["surfaceId"] = DysonMetaHud.SurfaceId,
                ["components"] = new JsonArray(new JsonObject { ["id"] = "root", ["component"] = "Text", ["text"] = "hi" }),
            },
        };
        var applied = f.Root.TryApplyA2ui(Messages(create), null, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        await Recorder.WaitUntilAsync(() => rec.HudPushes >= 1);
        Assert.Equal(applied.Value.TurnId, rec.LastHud!.TurnId);

        var delete = new JsonObject { ["version"] = "1.0", ["deleteSurface"] = new JsonObject { ["surfaceId"] = DysonMetaHud.SurfaceId } };
        Assert.False(f.Root.TryApplyA2ui(Messages(delete), null, null).IsError);
        await Recorder.WaitUntilAsync(() => rec.LastHud is null);
    }

    [Fact]
    public async Task Feed_re_pushes_the_HUD_when_a_slotted_question_is_answered()
    {
        await using var f = await Fixture.StartAsync();
        var question = new DysonUserQuestion(Guid.NewGuid(), "Which?", ["A", "B"], false, true, null);
        f.Root.AppendDisplayInfoTurn("Which?", userQuestion: question);
        var create = new JsonObject
        {
            ["version"] = "1.0",
            ["createSurface"] = new JsonObject
            {
                ["surfaceId"] = DysonMetaHud.SurfaceId,
                ["components"] = new JsonArray(
                    new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray("q") },
                    new JsonObject
                    {
                        ["id"] = "q",
                        ["component"] = "QuestionSlot",
                        ["@catalogId"] = "a2ui://dyson/catalogs/v1/catalog.json",
                        ["questionId"] = question.Id.ToString("D"),
                    }),
            },
        };
        var parsed = DysonA2uiValidator.Parse(new JsonArray(create).ToJsonString());
        Assert.False(parsed.IsError, parsed.IsError ? parsed.Error.ToWireJson() : null);
        Assert.False(f.Root.TryApplyA2ui(parsed.Value, null, null).IsError);

        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans, onHud: rec.OnHud)).Value;
        Assert.False(f.Root.TryRecordUserQuestionAnswer(question.Id, ["A"], null).IsError);

        await Recorder.WaitUntilAsync(() => rec.HudPushes >= 1);
        Assert.NotNull(rec.LastHud!.Surface["embeddedQuestions"]![0]!["answer"]);
    }

    [Fact]
    public async Task Feed_coalesces_a_burst_into_at_most_two_pushes()
    {
        await using var f = await Fixture.StartAsync();
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, rec.OnAgents, rec.OnPlans)).Value;

        for (var i = 0; i < 25; i++)
        {
            f.Bus.Publish(
                DysonBusScopes.Session(f.Drone1),
                new DysonSubagentActivityChangedEvent(f.Drone1, 1, "drone", "step " + i, true));
        }

        await Recorder.WaitUntilAsync(() => rec.AgentPushes >= 1);
        await Task.Delay(DysonRemoteSessionFacade.MetaPanelPushIntervalMs * 2);
        Assert.InRange(rec.AgentPushes, 1, 2);
    }

    [Fact]
    public async Task Disposing_the_last_lease_stops_pushes_and_leases_are_ref_counted()
    {
        await using var f = await Fixture.StartAsync();
        var first = new Recorder();
        var second = new Recorder();
        var leaseA = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, first.OnAgents, first.OnPlans)).Value;
        var leaseB = (await f.Facade.SubscribeMetaPanelAsync(f.RootId, second.OnAgents, second.OnPlans)).Value;

        leaseA.Dispose();
        Assert.True(f.Drone2Session.TryMarkTerminal(DysonSessionStatus.Completed, "done"));
        await Recorder.WaitUntilAsync(() => second.AgentPushes >= 1);
        Assert.Equal(0, first.AgentPushes);

        leaseB.Dispose();
        var before = second.AgentPushes;
        f.Bus.Publish(
            DysonBusScopes.Session(f.Drone1),
            new DysonSubagentActivityChangedEvent(f.Drone1, 1, "drone", "later", true));
        await Task.Delay(DysonRemoteSessionFacade.MetaPanelPushIntervalMs + 300);
        Assert.Equal(before, second.AgentPushes);
    }

    [Fact]
    public async Task Subscribing_a_non_meta_session_gives_a_silent_lease()
    {
        await using var f = await Fixture.StartAsync();
        var rec = new Recorder();

        var lease = await f.Facade.SubscribeMetaPanelAsync(f.WorkSessionId, rec.OnAgents, rec.OnPlans);

        Assert.True(lease.IsSuccess, lease.IsError ? lease.Error : null);
        f.Bus.Publish(DysonBusScopes.WorkDirectory(f.WorkDirectoryId), new DysonPlansChangedEvent(f.WorkDirectoryId, 1));
        await Task.Delay(800);
        Assert.Equal(0, rec.PlanPushes);
        Assert.Equal(0, rec.AgentPushes);
        lease.Value.Dispose();
    }

    // ---- Stub session ------------------------------------------------------------------------

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession : DysonAgentSession
    {
        public StubSession(string mode, IDysonSessionRepository store, Guid persistenceId, DysonAgentProvider? provider = null)
            : base(mode, new DysonAgentSessionConfig(), provider ?? new StubProvider())
        {
            SessionStore = store;
            SetPersistenceId(persistenceId);
        }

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
