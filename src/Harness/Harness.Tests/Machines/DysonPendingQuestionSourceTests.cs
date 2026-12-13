using System.Text.Json.Nodes;
using DysonHarness;
using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>The desktop Questions list sources: local rows and a paired PC over its channel (C43/C44, C38 fallback).</summary>
public class DysonPendingQuestionSourceTests
{
    private static DysonPendingUserQuestion Row(
        Guid sessionId, Guid card, DysonPendingUserQuestionKind kind = DysonPendingUserQuestionKind.Question,
        IReadOnlyList<string>? choices = null) =>
        new(0, sessionId, Guid.NewGuid(), card, "body", "title", choices ?? ["A", "B"], false, true, null, null, DateTime.UtcNow, kind);

    private static TurnDto Turn() =>
        new(Guid.NewGuid(), "DisplayInfo", null, null, null, DateTime.UtcNow, null, 0, null, null);

    // ---- local ------------------------------------------------------------------------------

    private sealed class LocalFixture : IDisposable
    {
        private readonly SqliteConnection _connection;

        public DysonPendingUserQuestionRepository Repo { get; }
        public DysonMessageBus Bus { get; } = new();
        public Guid SessionId { get; private set; }
        public List<(Guid Id, string[] Selected, string? Custom)> Answers { get; } = [];
        public List<Guid> Cancelled { get; } = [];
        public DysonLocalPendingQuestionSource Source { get; private set; } = null!;

        public LocalFixture()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            Repo = DysonTempDb.PendingUserQuestions(accessor);
            Sessions = DysonTempDb.Sessions(accessor);
        }

        private DysonSessionRepository Sessions { get; }

        public static async Task<LocalFixture> StartAsync()
        {
            var f = new LocalFixture();
            var created = await f.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = 0,
                AgentMode = DysonAgentModes.MetaAgent,
                Title = "root",
                SystemPromptSnapshot = "root",
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            f.SessionId = created.Value;
            f.Source = new DysonLocalPendingQuestionSource(
                f.SessionId,
                f.Repo,
                f.Bus,
                (id, selected, custom, _) =>
                {
                    f.Answers.Add((id, [.. selected], custom));
                    return Task.FromResult(VoidResult<string>.Success);
                },
                (id, _) =>
                {
                    f.Cancelled.Add(id);
                    return Task.FromResult(VoidResult<string>.Success);
                });
            return f;
        }

        public void Dispose()
        {
            Source.Dispose();
            Bus.Dispose();
            _connection.Dispose();
        }
    }

    [Fact]
    public async Task Local_lists_the_rows_dismisses_a_question_with_a_bus_event_and_cancels_secure_through_the_delegate()
    {
        using var f = await LocalFixture.StartAsync();
        var question = Guid.NewGuid();
        var secure = Guid.NewGuid();
        Assert.True((await f.Repo.CreateAsync(Row(f.SessionId, question))).IsSuccess);
        Assert.True((await f.Repo.CreateAsync(Row(f.SessionId, secure, DysonPendingUserQuestionKind.SecureData, ["{\"key\":\"k\",\"description\":\"d\"}"]))).IsSuccess);
        var changed = 0;
        f.Source.Changed += () => changed++;

        var listed = await f.Source.ListAsync();
        Assert.Equal([question, secure], listed.Value.Select(r => r.QuestionGuid));
        Assert.Null(f.Source.HostName);
        Assert.True(f.Source.CanAnswerSecureData);

        Assert.True((await f.Source.DismissAsync(listed.Value[0])).IsSuccess);
        Assert.Equal(secure, Assert.Single((await f.Repo.ListAsync(f.SessionId)).Value).QuestionGuid);
        Assert.Equal(1, changed);

        Assert.True((await f.Source.DismissAsync(listed.Value[1])).IsSuccess);
        Assert.Equal([secure], f.Cancelled);
        Assert.Single((await f.Repo.ListAsync(f.SessionId)).Value); // the delegate owns the secure-row cleanup
    }

    [Fact]
    public async Task Local_answer_calls_the_delegate_changed_fires_on_the_bus_event_and_stops_after_dispose()
    {
        using var f = await LocalFixture.StartAsync();
        var changed = 0;
        f.Source.Changed += () => changed++;

        Assert.True((await f.Source.AnswerAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), ["A"], "why")).IsSuccess);
        var answer = Assert.Single(f.Answers);
        Assert.Equal(["A"], answer.Selected);
        Assert.Equal("why", answer.Custom);

        f.Bus.Publish(DysonBusScopes.Session(f.SessionId), new DysonPendingUserQuestionsChangedEvent(f.SessionId));
        f.Bus.Publish(DysonBusScopes.Session(Guid.NewGuid()), new DysonPendingUserQuestionsChangedEvent(Guid.Empty));
        Assert.Equal(1, changed);

        f.Source.Dispose();
        f.Bus.Publish(DysonBusScopes.Session(f.SessionId), new DysonPendingUserQuestionsChangedEvent(f.SessionId));
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Local_with_an_empty_session_id_lists_nothing()
    {
        using var f = await LocalFixture.StartAsync();
        using var source = new DysonLocalPendingQuestionSource(
            Guid.Empty, f.Repo, f.Bus,
            (_, _, _, _) => Task.FromResult(VoidResult<string>.Success),
            (_, _) => Task.FromResult(VoidResult<string>.Success));

        Assert.Empty((await source.ListAsync()).Value);
    }

    // ---- remote -----------------------------------------------------------------------------

    [Fact]
    public async Task Remote_maps_dtos_to_rows_and_encodes_secure_fields_like_the_local_rows()
    {
        var channel = new FakeChannel();
        var secureId = Guid.NewGuid();
        var questionId = Guid.NewGuid();
        var posted = DateTime.UtcNow;
        channel.Listed = [
            new PendingUserQuestionDto(Guid.NewGuid(), questionId, "question", "msg", "Which?", ["A", "B"], true, true, posted),
            new PendingUserQuestionDto(Guid.NewGuid(), secureId, "secureData", "Enter secrets", "Enter secrets", [], false, false, posted,
                [new SecureFieldDto("api_key", "The key")]),
        ];
        using var source = new DysonRemotePendingQuestionSource(channel, new DysonMessageBus(), Guid.NewGuid(), "Desk");

        var listed = await source.ListAsync();

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal("Desk", source.HostName);
        Assert.False(source.CanAnswerSecureData);
        var q = listed.Value[0];
        Assert.Equal(0UL, q.Id);
        Assert.Equal(channel.SessionId, q.SessionId);
        Assert.Equal(questionId, q.QuestionGuid);
        Assert.Equal(DysonPendingUserQuestionKind.Question, q.Kind);
        Assert.Equal(["A", "B"], q.Choices);
        Assert.True(q.MultiSelect);
        Assert.Equal(posted, q.CreatedUtc);
        var s = listed.Value[1];
        Assert.Equal(DysonPendingUserQuestionKind.SecureData, s.Kind);
        var decoded = DysonSecureDataRequest.DecodePendingChoice(Assert.Single(s.Choices))!;
        Assert.Equal("api_key", decoded.Key);
        Assert.Equal("The key", decoded.Description);
    }

    [Fact]
    public async Task Remote_falls_back_to_the_c38_list_on_an_older_host_but_not_on_other_errors()
    {
        var channel = new FakeChannel { ListError = DysonRemoteDispatcher.UnknownMethodError };
        var card = Guid.NewGuid();
        channel.Legacy = [new PendingQuestionDto(Guid.NewGuid(), "msg", DateTime.UtcNow, new QuestionDto(card, "Which?", ["A"], false, true, null))];
        using var source = new DysonRemotePendingQuestionSource(channel, new DysonMessageBus(), Guid.NewGuid(), "Old");

        var listed = await source.ListAsync();

        var row = Assert.Single(listed.Value);
        Assert.Equal(card, row.QuestionGuid);
        Assert.Equal("Which?", row.Question);
        Assert.Equal(DysonPendingUserQuestionKind.Question, row.Kind);

        channel.ListError = "not_meta_session";
        Assert.Equal("not_meta_session", (await source.ListAsync()).Error);
    }

    [Fact]
    public async Task Remote_dismiss_refuses_secure_without_a_call_and_answers_and_question_dismiss_go_to_the_channel()
    {
        var channel = new FakeChannel();
        using var source = new DysonRemotePendingQuestionSource(channel, new DysonMessageBus(), Guid.NewGuid(), "Desk");
        var changed = 0;
        source.Changed += () => changed++;
        var card = Guid.NewGuid();

        var refused = await source.DismissAsync(Row(channel.SessionId, card, DysonPendingUserQuestionKind.SecureData));
        Assert.Equal(DysonRemoteSessionFacade.SecureDataHostOnlyError, refused.Error);
        Assert.Empty(channel.Calls);
        Assert.Equal(0, changed);

        Assert.True((await source.DismissAsync(Row(channel.SessionId, card))).IsSuccess);
        Assert.True((await source.AnswerAsync(card, ["A"], null)).IsSuccess);
        Assert.Equal([$"dismiss:{card}", $"answer:{card}"], channel.Calls);
        // The host pushes no turn for a dismiss: our own changes refresh the list and badge.
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task Remote_changed_coalesces_the_roots_turn_pushes_only_and_stops_after_dispose()
    {
        var bus = new DysonMessageBus();
        var peer = Guid.NewGuid();
        var channel = new FakeChannel();
        var source = new DysonRemotePendingQuestionSource(channel, bus, peer, "Desk", TimeSpan.FromMilliseconds(50));
        var changed = 0;
        source.Changed += () => Interlocked.Increment(ref changed);

        bus.Publish(DysonBusScopes.RemotePeer(peer), new DysonRemoteTurnUpsertedEvent(peer, channel.SessionId, Turn()));
        bus.Publish(DysonBusScopes.RemotePeer(peer), new DysonRemoteTurnUpsertedEvent(peer, channel.SessionId, Turn()));
        bus.Publish(DysonBusScopes.RemotePeer(peer), new DysonRemoteTurnUpsertedEvent(peer, Guid.NewGuid(), Turn()));
        bus.Publish(DysonBusScopes.RemotePeer(Guid.NewGuid()), new DysonRemoteTurnUpsertedEvent(peer, channel.SessionId, Turn()));
        Assert.Equal(0, Volatile.Read(ref changed)); // trailing: after the window, not on the push
        await WaitUntil(() => Volatile.Read(ref changed) >= 1);
        await Task.Delay(150);
        Assert.Equal(1, Volatile.Read(ref changed));

        bus.Publish(DysonBusScopes.RemotePeer(peer), new DysonRemoteTurnUpsertedEvent(peer, channel.SessionId, Turn()));
        await WaitUntil(() => Volatile.Read(ref changed) >= 2);

        source.Dispose();
        bus.Publish(DysonBusScopes.RemotePeer(peer), new DysonRemoteTurnUpsertedEvent(peer, channel.SessionId, Turn()));
        await Task.Delay(150);
        Assert.Equal(2, Volatile.Read(ref changed));
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
            await Task.Delay(25);
        Assert.True(done());
    }

    private sealed class FakeChannel : IDysonMetaAgentChannel
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public Guid WorkDirectoryId { get; } = Guid.NewGuid();
        public IReadOnlyList<PendingUserQuestionDto> Listed { get; set; } = [];
        public IReadOnlyList<PendingQuestionDto> Legacy { get; set; } = [];
        public string? ListError { get; set; }
        public List<string> Calls { get; } = [];

        public Task<Result<IReadOnlyList<PendingUserQuestionDto>, string>> ListPendingUserQuestionsAsync(CancellationToken ct) =>
            Task.FromResult(ListError is null
                ? Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsValue(Listed)
                : Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsError(ListError));

        public Task<Result<IReadOnlyList<PendingQuestionDto>, string>> ListPendingQuestionsAsync(CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<PendingQuestionDto>, string>.AsValue(Legacy));

        public Task<VoidResult<string>> DismissPendingQuestionAsync(Guid questionId, CancellationToken ct)
        {
            Calls.Add($"dismiss:{questionId}");
            return Task.FromResult(VoidResult<string>.Success);
        }

        public Task<VoidResult<string>> AnswerQuestionAsync(Guid questionId, IReadOnlyList<string> selected, string? custom, CancellationToken ct)
        {
            Calls.Add($"answer:{questionId}");
            return Task.FromResult(VoidResult<string>.Success);
        }

        public Task<Result<ConversationDto, string>> GetConversationAsync(Guid sessionId, Guid? before, Guid? since, int limit, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<IAsyncDisposable, string>> SubscribeAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<SendPromptResultDto, string>> SendPromptAsync(DysonMetaPromptRequest req, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<VoidResult<string>> CancelAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<SubmitA2uiActionResultDto, string>> SubmitA2uiActionAsync(
            Guid turnId, string surfaceId, string componentId, JsonObject localModel, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<PipelineCardDto, string>> GetPipelineCardAsync(Guid turnId, string componentId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<ToolCallDetailDto, string>> GetToolCallAsync(Guid sessionId, Guid turnId, string callId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<MetaAgentsDto, string>> ListAgentsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<DysonRemoteMetaHud?, string>> GetMetaHudAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<PlanDto>, string>> ListPlansAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<PlanDetailDto, string>> GetPlanAsync(long planId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<ScratchFileSummaryDto>, string>> ListScratchAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<ScratchFileDto, string>> GetScratchAsync(long id, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<RemoteUploadDto, string>> UploadAsync(Stream content, string fileName, string? contentType, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<TodoDto>, string>> GetTodosAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<VoidResult<string>> StopAgentAsync(Guid agentSessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<SessionModelDto, string>> GetModelAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<Result<SessionModelDto, string>> SetModelAsync(string slug, string? effort, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
