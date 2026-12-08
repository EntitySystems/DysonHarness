using DysonHarness;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>
/// Remote facade over a live stub root: the C26 feed filter, TurnUpdated pushes (item 2), model-switch gating (C24)
/// and the find path of OpenMetaSession (C25).
/// </summary>
public class DysonRemoteFeedTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly Dictionary<Guid, DysonAgentSession> _sessions = [];

        public DysonRemoteSessionFacade Facade { get; }
        public DysonSessionRuntimeRegistry Registry { get; }
        public IDysonSessionRepository Sessions { get; }
        public Guid WorkDirectoryId { get; private set; }
        public Guid RootId { get; private set; }
        public StubSession Root { get; private set; } = null!;

        private Fixture()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            var services = new ServiceCollection();
            services.AddScoped<IDysonSessionRepository>(_ => DysonTempDb.Sessions(accessor));
            _services = services.BuildServiceProvider();
            Sessions = DysonTempDb.Sessions(accessor);
            Registry = new DysonSessionRuntimeRegistry(new ScopeFactory(this));
            Facade = new DysonRemoteSessionFacade(_services.GetRequiredService<IServiceScopeFactory>(), Registry);
            Accessor = accessor;
        }

        private DysonDbAccessor Accessor { get; }

        public static async Task<Fixture> StartAsync(string mode)
        {
            var f = new Fixture();
            f.WorkDirectoryId = await DysonMetaAgentRootsTests.NewWorkDirectoryAsync(f.Accessor);
            var created = await f.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = 0,
                AgentMode = mode,
                Title = "root",
                SystemPromptSnapshot = "root",
                WorkDirectoryId = f.WorkDirectoryId,
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            f.RootId = created.Value;
            f.Root = new StubSession(mode, f.Sessions, f.RootId);
            f._sessions[f.RootId] = f.Root;
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await _services.DisposeAsync();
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
                    new DysonSessionEventPublisher(new DysonMessageBus()));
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

    private sealed class Recorder
    {
        private readonly object _gate = new();
        private readonly List<TurnDto> _turns = [];

        public List<TurnDto> Turns { get { lock (_gate) return [.. _turns]; } }

        public void OnTurn(Guid _, TurnDto dto)
        {
            lock (_gate)
                _turns.Add(dto);
        }

        public void OnStatus(Guid _, SessionStatusDto __)
        {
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

    private static DysonAgentTurn Display(string text) => new()
    {
        Kind = DysonAgentTurnKind.DisplayInfo,
        AssistantText = text,
        StartedUtc = DateTime.UtcNow,
        CompletedUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task Meta_root_feed_never_pushes_hidden_turns_but_pushes_visible_ones()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeSessionAsync(f.RootId, rec.OnTurn, rec.OnStatus)).Value;

        var hiddenKind = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.SubagentReportProcessing,
            Instruction = "# Subagent report",
            StartedUtc = DateTime.UtcNow,
        };
        var spoken = Display("[spoken] hello");
        var voice = Display(DysonVoiceMode.InputPrefix + "open the plan");
        var post = Display("Dispatched a drone.");
        foreach (var turn in new[] { hiddenKind, spoken, voice, post })
            f.Root.AppendForTest(turn);

        await Recorder.WaitUntilAsync(() => rec.Turns.Count >= 2);
        await Task.Delay(400); // a hidden turn would have been pushed within one throttle interval
        var pushed = rec.Turns.Select(t => t.Id).ToHashSet();
        Assert.Contains(voice.Id, pushed);
        Assert.Contains(post.Id, pushed);
        Assert.DoesNotContain(hiddenKind.Id, pushed);
        Assert.DoesNotContain(spoken.Id, pushed);
        Assert.Equal("open the plan", rec.Turns.First(t => t.Id == voice.Id).Instruction);
    }

    [Fact]
    public async Task Feed_pushes_a_turn_when_its_question_is_answered_elsewhere()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var question = new DysonUserQuestion(Guid.NewGuid(), "Which?", ["A", "B"], false, false, null);
        var card = Display("Which?");
        card.UserQuestion = question;
        f.Root.AppendForTest(card);

        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeSessionAsync(f.RootId, rec.OnTurn, rec.OnStatus)).Value;

        // A desktop answer: TurnUpdated, no TurnAdded.
        Assert.True(f.Root.TryRecordUserQuestionAnswer(question.Id, ["A"], null).IsSuccess);

        await Recorder.WaitUntilAsync(() => rec.Turns.Any(t => t.Question?.Answer is not null));
        var answered = rec.Turns.Last(t => t.Id == card.Id);
        Assert.Equal(["A"], answered.Question!.Answer!.Selected);
    }

    [Fact]
    public async Task GetConversation_projects_only_visible_turns_for_a_meta_root()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var first = DysonAgentSession.CreateNormalTurn("one");
        var hidden = new DysonAgentTurn { Kind = DysonAgentTurnKind.SubagentReportProcessing, Instruction = "# Subagent report", StartedUtc = DateTime.UtcNow };
        var second = DysonAgentSession.CreateNormalTurn("two");
        foreach (var turn in new[] { first, hidden, second })
            f.Root.AppendForTest(turn);

        var all = await f.Facade.GetConversationAsync(f.RootId);
        Assert.True(all.IsSuccess, all.IsError ? all.Error : null);
        Assert.Equal([first.Id, second.Id], all.Value.Turns.Select(t => t.Id));

        // Hidden id as a cursor still resolves.
        var before = await f.Facade.GetConversationAsync(f.RootId, beforeTurnId: hidden.Id, limit: 1);
        Assert.Equal([first.Id], before.Value.Turns.Select(t => t.Id));
        Assert.False(before.Value.HasMore);
    }

    [Fact]
    public async Task Non_meta_session_keeps_every_turn()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work);
        var hidden = new DysonAgentTurn { Kind = DysonAgentTurnKind.SubagentReportProcessing, Instruction = "# Subagent report", StartedUtc = DateTime.UtcNow };
        f.Root.AppendForTest(hidden);

        var all = await f.Facade.GetConversationAsync(f.RootId);

        Assert.Equal([hidden.Id], all.Value.Turns.Select(t => t.Id));
    }

    [Fact]
    public async Task Session_model_is_unsupported_for_a_non_openai_provider()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work);

        var got = await f.Facade.GetSessionModelAsync(f.RootId);
        var set = await f.Facade.SetSessionModelAsync(f.RootId, "gpt", null);

        Assert.Equal(DysonRemoteSessionFacade.ModelSwitchUnsupportedError, got.Error);
        Assert.Equal(DysonRemoteSessionFacade.ModelSwitchUnsupportedError, set.Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownModelError, (await f.Facade.SetSessionModelAsync(f.RootId, " ", null)).Error);
    }

    [Fact]
    public async Task OpenMetaSession_returns_the_existing_root_without_creating()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);

        var opened = await f.Facade.OpenMetaSessionAsync(f.WorkDirectoryId);

        Assert.True(opened.IsSuccess, opened.IsError ? opened.Error : null);
        Assert.Equal(f.RootId, opened.Value.Id);
        Assert.True(opened.Value.IsMetaAgent);
        Assert.True((await f.Facade.OpenMetaSessionAsync(Guid.Empty)).IsError);
    }

    [Fact]
    public async Task Live_feed_pushes_a_classic_call_through_queued_working_completed()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work);
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeSessionAsync(f.RootId, rec.OnTurn, rec.OnStatus)).Value;
        var turn = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, Instruction = "go", StartedUtc = DateTime.UtcNow };
        f.Root.AppendForTest(turn);
        var call = new DysonToolCall { CallId = "live1", ToolName = "ReadFile", Stage = 1, ArgumentsJson = """{"path":"a.txt"}""" };
        turn.ToolCalls.Add(call);
        turn.PrepareAdditionalTrackedCalls();

        string? StatusOf() => rec.Turns.LastOrDefault(t => t.Id == turn.Id)?.ToolCalls?.FirstOrDefault()?.Status;
        await Recorder.WaitUntilAsync(() => StatusOf() == "Queued");
        turn.TrackedToolCalls[0].SetWorking();
        await Recorder.WaitUntilAsync(() => StatusOf() == "Working");
        Assert.NotNull(rec.Turns.Last(t => t.Id == turn.Id).ToolCalls![0].StartedUtc);
        turn.TrackedToolCalls[0].SetCompleted(new DysonToolCallResult { CallId = "live1", ToolName = "ReadFile", Stage = 1, Content = "hello" });
        await Recorder.WaitUntilAsync(() => StatusOf() == "Completed");

        Assert.Equal("hello", rec.Turns.Last(t => t.Id == turn.Id).ToolCalls![0].ResultPreview);
    }

    [Fact]
    public async Task GetToolCall_answers_and_reports_unknown_session_turn_and_call()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work);
        var turn = DysonAgentSession.CreateNormalTurn("go");
        var call = new DysonToolCall { CallId = "k1", ToolName = "ShellExecute", Stage = 1, ArgumentsJson = """{"command":"ls"}""" };
        turn.ToolCalls.Add(call);
        f.Root.AppendForTest(turn);

        var ok = await f.Facade.GetToolCallAsync(f.RootId, turn.Id, "k1");
        Assert.True(ok.IsSuccess, ok.IsError ? ok.Error : null);
        Assert.Equal("""{"command":"ls"}""", ok.Value.ArgumentsJson);
        Assert.Equal(DysonRemoteSessionFacade.UnknownToolCallError, (await f.Facade.GetToolCallAsync(f.RootId, turn.Id, "zzz")).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownTurnError, (await f.Facade.GetToolCallAsync(f.RootId, Guid.NewGuid(), "k1")).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, (await f.Facade.GetToolCallAsync(Guid.NewGuid(), turn.Id, "k1")).Error);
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

        public void AppendForTest(DysonAgentTurn turn) => AddTurn(turn);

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
