using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace DysonHarness;

/// <summary>
/// A paired peer as a master machine, over an open <see cref="IDysonPeerChannel"/>: work directories, Meta transcript, agents,
/// plans, scratch, the Files browser and media, plus the writes (prompt with images or uploads, cancel, answer, A2UI action,
/// model, todos, stop agent, file upload). Hub errors come back as the hub's error code. Hub pushes are republished on
/// <see cref="DysonBusScopes.RemotePeer"/>; after a reconnect the machine re-subscribes and replays what was missed
/// (<c>GetConversation(sinceTurnId)</c>, then the agents / plans / scratch lists, wholesale). The bearer token is held in memory
/// only, for the HTTP calls (media); it is never exposed.
/// </summary>
public sealed class DysonRemoteMasterMachine : IDysonMasterMachine, IAsyncDisposable
{
    private static readonly JsonSerializerOptions UploadJson = new(JsonSerializerDefaults.Web);

    private const int CatchUpPageLimit = 200;
    private const int MaxCursorTurns = 500;

    // A re-Subscribe after a reconnect can lose a race with the connection dropping again; retry a few times before giving up.
    private static readonly TimeSpan[] ResubscribeBackoff = [TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    // Uploads outlive the 30 s default HTTP timeout; they get a per-request cap instead.
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(15);

    private readonly Guid _peerId;
    private readonly DysonPeerEndpoint _endpoint;
    private readonly string _pin;
    private readonly string _token;
    private readonly IDysonPeerTransport _transport;
    private readonly IDysonPeerChannel _channel;
    private readonly DysonMessageBus? _bus;
    private readonly List<IDisposable> _handlers = [];
    private readonly object _gate = new();
    private readonly Dictionary<Guid, int> _subscriptions = [];
    private readonly Dictionary<Guid, Task<VoidResult<string>>> _subscribing = [];
    private readonly Dictionary<Guid, Cursor> _cursors = [];
    private readonly List<RemoteChannel> _channels = [];
    private readonly SemaphoreSlim _catchUpLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger? _logger;
    private readonly Lazy<HttpMessageInvoker> _http;
    private readonly Lazy<HttpMessageInvoker> _uploadHttp;
    private int _state = (int)DysonMachineConnectionState.Connected;
    private int _disposed;
    private bool _wasLost;

    public DysonRemoteMasterMachine(
        Guid peerId,
        string displayName,
        DysonPeerEndpoint endpoint,
        string pin,
        string token,
        IDysonPeerTransport transport,
        IDysonPeerChannel channel,
        DysonMessageBus? bus = null,
        ILogger? logger = null)
    {
        if (peerId == Guid.Empty)
            throw new ArgumentException("A remote machine needs a peer id.", nameof(peerId));
        _peerId = peerId;
        DisplayName = displayName;
        _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
        _pin = pin;
        _token = token;
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        _bus = bus;
        _logger = logger;
        _http = new Lazy<HttpMessageInvoker>(() => _transport.CreateHttp(_endpoint, _pin));
        _uploadHttp = new Lazy<HttpMessageInvoker>(() =>
        {
            var http = _transport.CreateHttp(_endpoint, _pin);
            if (http is HttpClient client)
                client.Timeout = Timeout.InfiniteTimeSpan;
            return http;
        });
        Files = new RemoteBrowser(this);

        _handlers.Add(_channel.On("TurnUpserted", [typeof(Guid), typeof(TurnDto)], args =>
        {
            var sessionId = (Guid)args[0]!;
            var turn = (TurnDto)args[1]!;
            Track(sessionId, turn);
            Publish(new DysonRemoteTurnUpsertedEvent(_peerId, sessionId, turn));
            return Task.CompletedTask;
        }));
        _handlers.Add(_channel.On("SessionStatus", [typeof(Guid), typeof(SessionStatusDto)], args =>
        {
            Publish(new DysonRemoteSessionStatusEvent(_peerId, (Guid)args[0]!, (SessionStatusDto)args[1]!));
            return Task.CompletedTask;
        }));
        _handlers.Add(_channel.On("MetaAgentsChanged", [typeof(Guid), typeof(MetaAgentsDto)], args =>
        {
            Publish(new DysonRemoteMetaAgentsEvent(_peerId, (Guid)args[0]!, (MetaAgentsDto)args[1]!));
            return Task.CompletedTask;
        }));
        _handlers.Add(_channel.On("PlansChanged", [typeof(Guid), typeof(PlanDto[])], args =>
        {
            Publish(new DysonRemotePlansEvent(_peerId, (Guid)args[0]!, (PlanDto[])args[1]!));
            return Task.CompletedTask;
        }));
        _handlers.Add(_channel.On("ScratchChanged", [typeof(Guid), typeof(ScratchFileSummaryDto[])], args =>
        {
            Publish(new DysonRemoteScratchEvent(_peerId, (Guid)args[0]!, (ScratchFileSummaryDto[])args[1]!));
            return Task.CompletedTask;
        }));
        // C45: a null payload (HUD cleared) deserializes to a null second argument.
        _handlers.Add(_channel.On("MetaHudChanged", [typeof(Guid), typeof(MetaHudDto)], args =>
        {
            Publish(new DysonRemoteMetaHudEvent(_peerId, (Guid)args[0]!, DysonRemoteTurnMapper.MapHud((MetaHudDto?)args[1])));
            return Task.CompletedTask;
        }));
        _handlers.Add(_channel.On("Revoked", [], _ =>
        {
            SetState(DysonMachineConnectionState.RePairNeeded);
            return Task.CompletedTask;
        }));
        _channel.StateChanged += OnChannelState;
    }

    public DysonMachineId Id => DysonMachineId.Remote(_peerId);

    public string DisplayName { get; }

    public bool IsRemote => true;

    public DysonMachineCapabilities Capabilities => DysonMachineCapabilities.None;

    public DysonMachineConnectionState State => (DysonMachineConnectionState)Volatile.Read(ref _state);

    public event Action<DysonMachineConnectionState>? StateChanged;

    public IDysonWorkDirectoryBrowser Files { get; }

    /// <summary>True once the peer rejected the token (the connector wipes it and asks for a re-pair).</summary>
    public bool AuthRejected => _channel.AuthRejected;

    public async Task<Result<IReadOnlyList<WorkDirectoryDto>, string>> ListWorkDirectoriesAsync(CancellationToken ct = default) =>
        Map(await _channel.InvokeAsync<WorkDirectoryDto[]>("ListWorkDirectories", [], ct).ConfigureAwait(false));

    public async Task<Result<IDysonMetaAgentChannel, string>> OpenMetaAsync(Guid workDirectoryId, CancellationToken ct = default)
    {
        var opened = await _channel.InvokeAsync<SessionDto>("OpenMetaSession", [workDirectoryId], ct).ConfigureAwait(false);
        if (opened.IsError)
            return Result<IDysonMetaAgentChannel, string>.AsError(opened.Error);

        var channel = new RemoteChannel(this, opened.Value.Id, workDirectoryId);
        var leased = await channel.AttachAsync(opened.Value.Id, ct).ConfigureAwait(false);
        if (leased.IsError)
            return Result<IDysonMetaAgentChannel, string>.AsError(leased.Error);

        lock (_gate)
            _channels.Add(channel);
        return Result<IDysonMetaAgentChannel, string>.AsValue(channel);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _channel.StateChanged -= OnChannelState;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (var handler in _handlers)
            handler.Dispose();
        await _channel.DisposeAsync().ConfigureAwait(false);
        if (_http.IsValueCreated)
            _http.Value.Dispose();
        if (_uploadHttp.IsValueCreated)
            _uploadHttp.Value.Dispose();
        SetState(State is DysonMachineConnectionState.RePairNeeded or DysonMachineConnectionState.IdentityChanged
            ? State
            : DysonMachineConnectionState.Offline);
    }

    private void OnChannelState(DysonPeerChannelState channelState)
    {
        switch (channelState)
        {
            case DysonPeerChannelState.Reconnecting:
                _wasLost = true;
                SetState(DysonMachineConnectionState.Reconnecting);
                break;
            case DysonPeerChannelState.Connected:
                var replay = _wasLost;
                _wasLost = false;
                SetState(DysonMachineConnectionState.Connected);
                if (replay)
                    _ = Task.Run(() => CatchUpAsync(_lifetime.Token));
                break;
            case DysonPeerChannelState.Closed:
                SetState(_channel.AuthRejected ? DysonMachineConnectionState.RePairNeeded
                    : _channel.IdentityChanged ? DysonMachineConnectionState.IdentityChanged
                    : DysonMachineConnectionState.Offline);
                break;
        }
    }

    private void SetState(DysonMachineConnectionState state)
    {
        if (Interlocked.Exchange(ref _state, (int)state) == (int)state)
            return;
        StateChanged?.Invoke(state);
        Publish(new DysonRemoteMachineStateEvent(_peerId, state));
    }

    private void Publish<TEvent>(TEvent message)
        where TEvent : IDysonMessageBusEvent =>
        _bus?.Publish(DysonBusScopes.RemotePeer(_peerId), message);

    // ---- subscriptions and catch-up ----------------------------------------------------------

    internal async Task<VoidResult<string>> AcquireAsync(Guid sessionId, CancellationToken ct)
    {
        // The first holder subscribes; later holders share its in-flight task, so none reports success before the Subscribe landed.
        TaskCompletionSource<VoidResult<string>>? mine = null;
        Task<VoidResult<string>>? shared;
        lock (_gate)
        {
            var count = _subscriptions.GetValueOrDefault(sessionId) + 1;
            _subscriptions[sessionId] = count;
            if (!_subscribing.TryGetValue(sessionId, out shared) && count == 1)
            {
                mine = new TaskCompletionSource<VoidResult<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
                _subscribing[sessionId] = mine.Task;
            }
        }

        if (mine is null)
        {
            if (shared is null)
                return VoidResult<string>.Success;
            VoidResult<string> theirs;
            try
            {
                theirs = await shared.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                theirs = VoidResult<string>.AsError("cancelled");
            }

            if (theirs.IsError)
                Release(sessionId, unsubscribe: false);
            return theirs;
        }

        VoidResult<string> result;
        try
        {
            var subscribed = await _channel.InvokeAsync<object>("Subscribe", [sessionId], ct).ConfigureAwait(false);
            result = subscribed.IsError ? VoidResult<string>.AsError(subscribed.Error) : VoidResult<string>.Success;
        }
        catch (OperationCanceledException)
        {
            result = VoidResult<string>.AsError("cancelled");
        }

        if (result.IsError)
            Release(sessionId, unsubscribe: false);
        // Complete before removing: a holder arriving in between still sees the (failed) task, never a false success.
        mine.SetResult(result);
        lock (_gate)
            _subscribing.Remove(sessionId);
        return result;
    }

    internal void Release(Guid sessionId, bool unsubscribe = true)
    {
        bool last;
        lock (_gate)
        {
            var count = _subscriptions.GetValueOrDefault(sessionId) - 1;
            last = count <= 0;
            if (last)
            {
                _subscriptions.Remove(sessionId);
                _cursors.Remove(sessionId);
            }
            else
            {
                _subscriptions[sessionId] = count;
            }
        }

        if (last && unsubscribe && Volatile.Read(ref _disposed) == 0 && State == DysonMachineConnectionState.Connected)
            _ = _channel.InvokeAsync<object>("Unsubscribe", [sessionId], CancellationToken.None);
    }

    internal void Detach(RemoteChannel channel)
    {
        lock (_gate)
            _channels.Remove(channel);
    }

    private void Track(Guid sessionId, TurnDto turn)
    {
        lock (_gate)
        {
            if (!_subscriptions.ContainsKey(sessionId))
                return;
            if (!_cursors.TryGetValue(sessionId, out var cursor))
                _cursors[sessionId] = cursor = new Cursor();
            cursor.Note(turn);
        }
    }

    // After a reconnect the server forgot every subscription: Subscribe first, then replay turns from the cursor
    // (oldest in-flight turn, else newest), then replace the Meta panel lists wholesale.
    private async Task CatchUpAsync(CancellationToken ct)
    {
        await _catchUpLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Guid[] sessions;
            RemoteChannel[] channels;
            lock (_gate)
            {
                sessions = [.. _subscriptions.Keys];
                channels = [.. _channels];
            }

            foreach (var sessionId in sessions)
            {
                if (!await ResubscribeAsync(sessionId, ct).ConfigureAwait(false))
                    continue;

                Guid? since;
                lock (_gate)
                    since = _cursors.GetValueOrDefault(sessionId)?.SinceId();

                // No cursor yet (nothing was pushed before the drop): the newest page is the replay.
                if (since is null)
                {
                    var tail = await _channel.InvokeAsync<ConversationDto>(
                        "GetConversation", [sessionId, null, null, CatchUpPageLimit], ct).ConfigureAwait(false);
                    if (tail.IsSuccess)
                        PublishTurns(sessionId, tail.Value.Turns);
                    continue;
                }

                var seen = new HashSet<Guid>();
                while (since is { } from && !ct.IsCancellationRequested)
                {
                    var page = await _channel.InvokeAsync<ConversationDto>(
                        "GetConversation", [sessionId, null, from, CatchUpPageLimit], ct).ConfigureAwait(false);
                    if (page.IsError || page.Value.Turns.Count == 0)
                        break;
                    PublishTurns(sessionId, page.Value.Turns);

                    // A page that repeats what was already replayed, or ends where it started, would loop forever.
                    var last = page.Value.Turns[^1].Id;
                    var added = page.Value.Turns.Count(t => seen.Add(t.Id));
                    if (added == 0 || last == from)
                        break;
                    since = page.Value.HasMore ? last : null;
                }
            }

            foreach (var channel in channels)
                await channel.RefreshPanelAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _catchUpLock.Release();
        }
    }

    private async Task<bool> ResubscribeAsync(Guid sessionId, CancellationToken ct)
    {
        string error = "";
        for (var attempt = 0; attempt <= ResubscribeBackoff.Length; attempt++)
        {
            var subscribed = await _channel.InvokeAsync<object>("Subscribe", [sessionId], ct).ConfigureAwait(false);
            if (subscribed.IsSuccess)
                return true;
            error = subscribed.Error;
            if (attempt < ResubscribeBackoff.Length)
                await Task.Delay(ResubscribeBackoff[attempt], ct).ConfigureAwait(false);
        }

        _logger?.LogWarning("Peer {PeerId}: could not re-subscribe session {SessionId} after reconnect: {Error}", _peerId, sessionId, error);
        return false;
    }

    private void PublishTurns(Guid sessionId, IReadOnlyList<TurnDto> turns)
    {
        foreach (var turn in turns)
        {
            Track(sessionId, turn);
            Publish(new DysonRemoteTurnUpsertedEvent(_peerId, sessionId, turn));
        }
    }

    private sealed class Cursor
    {
        private readonly List<Guid> _order = [];
        private readonly Dictionary<Guid, bool> _done = [];

        public void Note(TurnDto turn)
        {
            if (!_done.ContainsKey(turn.Id))
                _order.Add(turn.Id);
            _done[turn.Id] = turn.CompletedUtc is not null;
            // ponytail: the cursor only needs the in-flight turn and the newest; a long session keeps the last MaxCursorTurns.
            if (_order.Count > MaxCursorTurns)
            {
                _done.Remove(_order[0]);
                _order.RemoveAt(0);
            }
        }

        public Guid? SinceId()
        {
            foreach (var id in _order)
            {
                if (!_done[id])
                    return id;
            }

            return _order.Count > 0 ? _order[^1] : null;
        }
    }

    // ---- helpers ----------------------------------------------------------------------------

    internal static Result<IReadOnlyList<T>, string> Map<T>(Result<T[], string> r) =>
        r.IsError ? Result<IReadOnlyList<T>, string>.AsError(r.Error) : Result<IReadOnlyList<T>, string>.AsValue(r.Value ?? []);

    internal static VoidResult<string> Void(Result<object, string> r) =>
        r.IsError ? VoidResult<string>.AsError(r.Error) : VoidResult<string>.Success;

    // ---- Meta channel -----------------------------------------------------------------------

    internal sealed class RemoteChannel(DysonRemoteMasterMachine owner, Guid sessionId, Guid workDirectoryId) : IDysonMetaAgentChannel
    {
        private readonly List<Guid> _leases = [];
        private readonly object _gate = new();
        private int _disposed;

        public Guid SessionId { get; } = sessionId;

        public Guid WorkDirectoryId { get; } = workDirectoryId;

        private IDysonPeerChannel Hub => owner._channel;

        public async Task<VoidResult<string>> AttachAsync(Guid session, CancellationToken ct)
        {
            var acquired = await owner.AcquireAsync(session, ct).ConfigureAwait(false);
            if (acquired.IsSuccess)
            {
                lock (_gate)
                    _leases.Add(session);
            }

            return acquired;
        }

        public async Task<Result<ConversationDto, string>> GetConversationAsync(
            Guid sessionId, Guid? before, Guid? since, int limit, CancellationToken ct)
        {
            var page = await Hub.InvokeAsync<ConversationDto>("GetConversation", [sessionId, before, since, limit], ct).ConfigureAwait(false);
            // Only a read from the tail moves the catch-up cursor; an older page would put turns out of order.
            if (page.IsSuccess && before is null)
            {
                foreach (var turn in page.Value.Turns)
                    owner.Track(sessionId, turn);
            }

            return page;
        }

        public async Task<Result<IAsyncDisposable, string>> SubscribeAsync(Guid sessionId, CancellationToken ct)
        {
            var acquired = await AttachAsync(sessionId, ct).ConfigureAwait(false);
            if (acquired.IsError)
                return Result<IAsyncDisposable, string>.AsError(acquired.Error);
            return Result<IAsyncDisposable, string>.AsValue(new Lease(this, sessionId));
        }

        // Uploads win over images (the request carries one or the other); plain text is the default.
        public Task<Result<SendPromptResultDto, string>> SendPromptAsync(DysonMetaPromptRequest req, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(req);
            if (req.UploadIds is { Count: > 0 } uploads)
                return Hub.InvokeAsync<SendPromptResultDto>("SendPromptWithUploads", [SessionId, req.Text, req.ClientMessageId, uploads.ToArray()], ct);
            if (req.Images is { Count: > 0 } images)
                return Hub.InvokeAsync<SendPromptResultDto>("SendPromptWithImages", [SessionId, req.Text, req.ClientMessageId, images.ToArray()], ct);
            return Hub.InvokeAsync<SendPromptResultDto>("SendPrompt", [SessionId, req.Text, req.ClientMessageId], ct);
        }

        public async Task<VoidResult<string>> CancelAsync(CancellationToken ct) =>
            Void(await Hub.InvokeAsync<object>("CancelPrompt", [SessionId], ct).ConfigureAwait(false));

        public async Task<VoidResult<string>> AnswerQuestionAsync(
            Guid questionId, IReadOnlyList<string> selected, string? custom, CancellationToken ct) =>
            Void(await Hub.InvokeAsync<object>("AnswerQuestion", [SessionId, questionId, selected.ToArray(), custom], ct).ConfigureAwait(false));

        public Task<Result<SubmitA2uiActionResultDto, string>> SubmitA2uiActionAsync(
            Guid turnId, string surfaceId, string componentId, JsonObject localModel, CancellationToken ct) =>
            Hub.InvokeAsync<SubmitA2uiActionResultDto>("SubmitA2uiAction", [SessionId, turnId, surfaceId, componentId, localModel], ct);

        public Task<Result<PipelineCardDto, string>> GetPipelineCardAsync(Guid turnId, string componentId, CancellationToken ct) =>
            Hub.InvokeAsync<PipelineCardDto>("GetPipelineCard", [SessionId, turnId, componentId], ct);

        public async Task<Result<RemoteUploadDto, string>> UploadAsync(
            Stream content, string fileName, string? contentType, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(content);
            if (string.IsNullOrWhiteSpace(fileName))
                return Result<RemoteUploadDto, string>.AsError("bad_name");

            using var request = new HttpRequestMessage(
                HttpMethod.Post, "/api/remote/uploads?fileName=" + Uri.EscapeDataString(Path.GetFileName(fileName)))
            {
                Content = new StreamContent(content),
            };
            // The host stages raw bytes; the type is not used, so a missing one is the neutral octet-stream.
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner._token);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(UploadTimeout);
            try
            {
                using var response = await owner._uploadHttp.Value.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Created)
                {
                    var staged = await response.Content.ReadFromJsonAsync<RemoteUploadDto>(UploadJson, ct).ConfigureAwait(false);
                    return staged is null
                        ? Result<RemoteUploadDto, string>.AsError("unreachable")
                        : Result<RemoteUploadDto, string>.AsValue(staged);
                }

                return Result<RemoteUploadDto, string>.AsError(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => DysonLanHubTransport.UnauthorizedError,
                    HttpStatusCode.BadRequest => await ProblemTitleAsync(response, "bad_name", ct).ConfigureAwait(false),
                    HttpStatusCode.RequestEntityTooLarge => "too_large",
                    HttpStatusCode.TooManyRequests => "busy",
                    // An older desktop has no uploads endpoint.
                    HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => DysonLocalMasterMachine.NotSupportedYetError,
                    _ => "unreachable",
                });
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException or JsonException or OperationCanceledException) && !ct.IsCancellationRequested)
            {
                return Result<RemoteUploadDto, string>.AsError("unreachable");
            }
        }

        private static async Task<string> ProblemTitleAsync(HttpResponseMessage response, string fallback, CancellationToken ct)
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("title", out var title)
                    && title.GetString() is { Length: > 0 } text)
                    return text;
            }
            catch (JsonException)
            {
            }

            return fallback;
        }

        public Task<Result<ToolCallDetailDto, string>> GetToolCallAsync(
            Guid sessionId, Guid turnId, string callId, CancellationToken ct) =>
            Hub.InvokeAsync<ToolCallDetailDto>("GetToolCall", [sessionId, turnId, callId], ct);

        public Task<Result<MetaAgentsDto, string>> ListAgentsAsync(CancellationToken ct) =>
            Hub.InvokeAsync<MetaAgentsDto>("ListMetaAgents", [SessionId], ct);

        public async Task<Result<IReadOnlyList<PendingQuestionDto>, string>> ListPendingQuestionsAsync(CancellationToken ct) =>
            Map(await Hub.InvokeAsync<PendingQuestionDto[]>("ListPendingQuestions", [SessionId], ct).ConfigureAwait(false));

        public async Task<Result<IReadOnlyList<PendingUserQuestionDto>, string>> ListPendingUserQuestionsAsync(CancellationToken ct) =>
            Map(await Hub.InvokeAsync<PendingUserQuestionDto[]>("ListPendingUserQuestions", [SessionId], ct).ConfigureAwait(false));

        public async Task<VoidResult<string>> DismissPendingQuestionAsync(Guid questionId, CancellationToken ct) =>
            Void(await Hub.InvokeAsync<object>("DismissPendingQuestion", [SessionId, questionId], ct).ConfigureAwait(false));

        public async Task<Result<DysonRemoteMetaHud?, string>> GetMetaHudAsync(CancellationToken ct)
        {
            var hud = await Hub.InvokeAsync<MetaHudDto?>("GetMetaHud", [SessionId], ct).ConfigureAwait(false);
            // An old desktop has no C45: no HUD, not an error.
            if (hud.IsError)
            {
                return hud.Error.Contains(DysonRemoteDispatcher.UnknownMethodError, StringComparison.Ordinal)
                    ? Result<DysonRemoteMetaHud?, string>.AsValue(null)
                    : Result<DysonRemoteMetaHud?, string>.AsError(hud.Error);
            }

            return Result<DysonRemoteMetaHud?, string>.AsValue(DysonRemoteTurnMapper.MapHud(hud.Value));
        }

        public async Task<Result<IReadOnlyList<PlanDto>, string>> ListPlansAsync(CancellationToken ct) =>
            Map(await Hub.InvokeAsync<PlanDto[]>("ListPlans", [WorkDirectoryId], ct).ConfigureAwait(false));

        public Task<Result<PlanDetailDto, string>> GetPlanAsync(long planId, CancellationToken ct) =>
            Hub.InvokeAsync<PlanDetailDto>("GetPlan", [WorkDirectoryId, planId], ct);

        public async Task<Result<IReadOnlyList<ScratchFileSummaryDto>, string>> ListScratchAsync(CancellationToken ct) =>
            Map(await Hub.InvokeAsync<ScratchFileSummaryDto[]>("ListScratchFiles", [WorkDirectoryId], ct).ConfigureAwait(false));

        public Task<Result<ScratchFileDto, string>> GetScratchAsync(long id, CancellationToken ct) =>
            Hub.InvokeAsync<ScratchFileDto>("GetScratchFile", [WorkDirectoryId, id], ct);

        public async Task<Result<IReadOnlyList<TodoDto>, string>> GetTodosAsync(Guid sessionId, CancellationToken ct) =>
            Map(await Hub.InvokeAsync<TodoDto[]>("GetSessionTodos", [sessionId], ct).ConfigureAwait(false));

        public async Task<VoidResult<string>> StopAgentAsync(Guid agentSessionId, CancellationToken ct) =>
            Void(await Hub.InvokeAsync<object>("StopAgent", [agentSessionId], ct).ConfigureAwait(false));

        public Task<Result<SessionModelDto, string>> GetModelAsync(CancellationToken ct) =>
            Hub.InvokeAsync<SessionModelDto>("GetSessionModel", [SessionId], ct);

        public Task<Result<SessionModelDto, string>> SetModelAsync(string slug, string? effort, CancellationToken ct) =>
            Hub.InvokeAsync<SessionModelDto>("SetSessionModel", [SessionId, slug, effort], ct);

        // Replaces the three panel lists wholesale (reconnect catch-up).
        public async Task RefreshPanelAsync(CancellationToken ct)
        {
            var agents = await ListAgentsAsync(ct).ConfigureAwait(false);
            if (agents.IsSuccess)
                owner.Publish(new DysonRemoteMetaAgentsEvent(owner._peerId, SessionId, agents.Value));
            var plans = await ListPlansAsync(ct).ConfigureAwait(false);
            if (plans.IsSuccess)
                owner.Publish(new DysonRemotePlansEvent(owner._peerId, SessionId, plans.Value));
            var scratch = await ListScratchAsync(ct).ConfigureAwait(false);
            if (scratch.IsSuccess)
                owner.Publish(new DysonRemoteScratchEvent(owner._peerId, WorkDirectoryId, scratch.Value));
            var hud = await GetMetaHudAsync(ct).ConfigureAwait(false);
            if (hud.IsSuccess)
                owner.Publish(new DysonRemoteMetaHudEvent(owner._peerId, SessionId, hud.Value));
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;

            Guid[] leases;
            lock (_gate)
            {
                leases = [.. _leases];
                _leases.Clear();
            }

            foreach (var session in leases)
                owner.Release(session);
            owner.Detach(this);
            return ValueTask.CompletedTask;
        }

        private ValueTask ReleaseLease(Guid session)
        {
            bool held;
            lock (_gate)
                held = _leases.Remove(session);
            if (held)
                owner.Release(session);
            return ValueTask.CompletedTask;
        }

        private sealed class Lease(RemoteChannel channel, Guid session) : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => channel.ReleaseLease(session);
        }
    }

    // ---- Files ------------------------------------------------------------------------------

    private sealed class RemoteBrowser(DysonRemoteMasterMachine owner) : IDysonWorkDirectoryBrowser
    {
        public Task<Result<WorkDirectoryListingDto, string>> ListAsync(Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            owner._channel.InvokeAsync<WorkDirectoryListingDto>("ListWorkDirectoryEntries", [workDirectoryId, relativePath ?? ""], ct);

        public Task<Result<WorkFileDto, string>> ReadAsync(Guid workDirectoryId, string relativePath, CancellationToken ct) =>
            owner._channel.InvokeAsync<WorkFileDto>("GetWorkFile", [workDirectoryId, relativePath ?? ""], ct);

        public async Task<Result<DysonMachineMediaResponse, string>> OpenMediaAsync(
            string mediaToken, string? range, string? ifNoneMatch, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(mediaToken))
                return Result<DysonMachineMediaResponse, string>.AsError("not_found");

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/remote/media/" + Uri.EscapeDataString(mediaToken));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner._token);
            if (!string.IsNullOrWhiteSpace(range))
                request.Headers.TryAddWithoutValidation("Range", range);
            if (!string.IsNullOrWhiteSpace(ifNoneMatch))
                request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);

            HttpResponseMessage response;
            try
            {
                var http = owner._http.Value;
                response = http is HttpClient client
                    ? await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false)
                    : await http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is HttpRequestException or IOException or OperationCanceledException) && !ct.IsCancellationRequested)
            {
                return Result<DysonMachineMediaResponse, string>.AsError("unreachable");
            }

            var status = (int)response.StatusCode;
            if (status is not (200 or 206 or 304 or 416))
            {
                response.Dispose();
                return Result<DysonMachineMediaResponse, string>.AsError(response.StatusCode switch
                {
                    HttpStatusCode.RequestEntityTooLarge => "too_large",
                    HttpStatusCode.UnprocessableEntity => "unprocessable",
                    HttpStatusCode.ServiceUnavailable => "busy",
                    HttpStatusCode.Unauthorized => DysonLanHubTransport.UnauthorizedError,
                    HttpStatusCode.NotFound => "not_found",
                    _ => "unreachable",
                });
            }

            var content = response.Content.Headers;
            var contentType = content.ContentType?.ToString();
            var contentLength = content.ContentLength;
            var etag = response.Headers.ETag?.ToString();
            var contentRange = content.ContentRange?.ToString();
            Stream body = Stream.Null;
            if (status is 304 or 416)
                response.Dispose();
            else
                body = new OwnedStream(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), response);
            return Result<DysonMachineMediaResponse, string>.AsValue(new DysonMachineMediaResponse(
                status, contentType, contentLength, etag, contentRange, body));
        }
    }

    /// <summary>A response body that releases its response when disposed.</summary>
    private sealed class OwnedStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
