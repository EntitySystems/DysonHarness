using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Harness.UI.Remote;

/// <summary>
/// <c>/hubs/remote</c> (contract v1). Hubs are transient: all per-connection state lives in the singleton
/// <see cref="DysonRemoteHubConnections"/>. A failed <c>Result</c> becomes a <see cref="HubException"/>, whose
/// message reaches the client. Server to client: <c>TurnUpserted(sessionId, TurnDto)</c>,
/// <c>SessionStatus(sessionId, SessionStatusDto)</c>, <c>Revoked()</c>; for a Meta root also
/// <c>MetaAgentsChanged(sessionId, MetaAgentsDto)</c>, <c>PlansChanged(workDirectoryId, PlanDto[])</c> and
/// <c>ScratchChanged(workDirectoryId, ScratchFileSummaryDto[])</c>.
/// </summary>
[Authorize(AuthenticationSchemes = DysonDeviceAuthHandler.SchemeName)]
public sealed class DysonRemoteHub(
    DysonRemoteSessionFacade facade,
    DysonRemoteHubConnections connections,
    DysonRemoteServerInfo info) : Hub
{
    public override Task OnConnectedAsync()
    {
        // Over the per-device cap (or no usable device claim): drop the connection right after the handshake.
        if (!Guid.TryParse(Context.User?.FindFirst("deviceId")?.Value, out var deviceId)
            || !connections.TryAdd(deviceId, Context))
        {
            Context.Abort();
        }

        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        return Task.CompletedTask;
    }

    public ServerInfo GetServerInfo() => new(info.Id, info.Name, info.Ver, info.Api);

    public async Task<IReadOnlyList<WorkDirectoryDto>> ListWorkDirectories() =>
        Unwrap(await facade.ListWorkDirectoriesAsync(Context.ConnectionAborted));

    public async Task<IReadOnlyList<SessionDto>> ListSessions(Guid workDirectoryId) =>
        Unwrap(await facade.ListSessionsAsync(workDirectoryId, Context.ConnectionAborted));

    public async Task<ConversationDto> GetConversation(
        Guid sessionId,
        Guid? beforeTurnId,
        Guid? sinceTurnId,
        int limit = DysonRemoteSessionFacade.DefaultConversationLimit) =>
        Unwrap(await facade.GetConversationAsync(
            sessionId, beforeTurnId, sinceTurnId, limit, Context.ConnectionAborted, CallerDeviceId()));

    public async Task<ToolCallDetailDto> GetToolCall(Guid sessionId, Guid turnId, string callId) =>
        Unwrap(await facade.GetToolCallAsync(sessionId, turnId, callId, Context.ConnectionAborted));

    public async Task<MetaAgentsDto> ListMetaAgents(Guid sessionId) =>
        Unwrap(await facade.ListMetaAgentsAsync(sessionId, Context.ConnectionAborted));

    /// <summary>C38. Open question cards of a Meta root, oldest first. Errors: <c>not_meta_session</c>, <c>unknown_session</c>.</summary>
    public async Task<IReadOnlyList<PendingQuestionDto>> ListPendingQuestions(Guid sessionId) =>
        Unwrap(await facade.ListPendingQuestionsAsync(sessionId, Context.ConnectionAborted));

    public async Task<IReadOnlyList<PlanDto>> ListPlans(Guid workDirectoryId) =>
        Unwrap(await facade.ListPlansAsync(workDirectoryId, Context.ConnectionAborted));

    /// <summary>C40. Meta scratch files without bodies, newest first. Errors: <c>unknown_work_directory</c>.</summary>
    public async Task<IReadOnlyList<ScratchFileSummaryDto>> ListScratchFiles(Guid workDirectoryId) =>
        Unwrap(await facade.ListScratchFilesAsync(workDirectoryId, Context.ConnectionAborted));

    public async Task<PlanDetailDto> GetPlan(Guid workDirectoryId, long planId) =>
        Unwrap(await facade.GetPlanAsync(workDirectoryId, planId, Context.ConnectionAborted));

    /// <summary>C29. Errors: <c>unknown_work_directory</c>, <c>unknown_scratch</c>.</summary>
    public async Task<ScratchFileDto> GetScratchFile(Guid workDirectoryId, long scratchId) =>
        Unwrap(await facade.GetScratchFileAsync(workDirectoryId, scratchId, Context.ConnectionAborted));

    /// <summary>C30. Media tokens are bound to the calling device. Errors: <c>unknown_work_directory</c>, <c>invalid_path</c>, <c>file_not_found</c>.</summary>
    public async Task<WorkFileDto> GetWorkFile(Guid workDirectoryId, string relativePath) =>
        Unwrap(await facade.GetWorkFileAsync(CallerDeviceId(), workDirectoryId, relativePath, Context.ConnectionAborted));

    /// <summary>C31. Errors: <c>unknown_work_directory</c>, <c>invalid_path</c>, <c>file_not_found</c>.</summary>
    public async Task<WorkDirectoryListingDto> ListWorkDirectoryEntries(Guid workDirectoryId, string relativePath) =>
        Unwrap(await facade.ListWorkDirectoryEntriesAsync(workDirectoryId, relativePath, Context.ConnectionAborted));

    public async Task Subscribe(Guid sessionId) =>
        Unwrap(await connections.SubscribeAsync(Context.ConnectionId, sessionId, facade, Context.ConnectionAborted));

    public Task Unsubscribe(Guid sessionId)
    {
        connections.Unsubscribe(Context.ConnectionId, sessionId);
        return Task.CompletedTask;
    }

    public async Task<SendPromptResultDto> SendPrompt(Guid sessionId, string text, string? clientMessageId) =>
        Unwrap(await facade.SendPromptAsync(sessionId, text, clientMessageId, Context.ConnectionAborted));

    public async Task<SendPromptResultDto> SendPromptWithImages(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        PromptImageDto[] images) =>
        Unwrap(await facade.SendPromptWithImagesAsync(sessionId, text, clientMessageId, images, Context.ConnectionAborted));

    public async Task<SessionModelDto> GetSessionModel(Guid sessionId) =>
        Unwrap(await facade.GetSessionModelAsync(sessionId, Context.ConnectionAborted));

    public async Task<SessionModelDto> SetSessionModel(Guid sessionId, string slug, string? effort) =>
        Unwrap(await facade.SetSessionModelAsync(sessionId, slug, effort, Context.ConnectionAborted));

    public async Task<SessionDto> OpenMetaSession(Guid workDirectoryId) =>
        Unwrap(await facade.OpenMetaSessionAsync(workDirectoryId, Context.ConnectionAborted));

    public async Task CancelPrompt(Guid sessionId) =>
        Unwrap(await facade.CancelPromptAsync(sessionId, Context.ConnectionAborted));

    public async Task AnswerQuestion(Guid sessionId, Guid questionId, string[] selected, string? customText) =>
        Unwrap(await facade.AnswerQuestionAsync(sessionId, questionId, selected, customText, Context.ConnectionAborted));

    /// <summary>
    /// C35. Button or Pressable action of a question-bound agent surface; <c>localModel</c> is the surface's local data model (max 32 KB, depth 32).
    /// Errors: <c>not_meta_session</c>, <c>unknown_surface</c>, <c>not_question_bound</c>, <c>unknown_component</c>, <c>already answered</c>,
    /// <c>checks_failed: &lt;message&gt;</c>, <c>local_model_too_large</c>, <c>local_model_too_deep</c>.
    /// </summary>
    public async Task<SubmitA2uiActionResultDto> SubmitA2uiAction(
        Guid sessionId,
        Guid turnId,
        string surfaceId,
        string sourceComponentId,
        System.Text.Json.Nodes.JsonObject localModel) =>
        Unwrap(await facade.SubmitA2uiActionAsync(
            sessionId, turnId, surfaceId, sourceComponentId, localModel, Context.ConnectionAborted));

    /// <summary>C41. Todo rows of a Meta root or one of its descendants. Errors: <c>unknown_session</c>, <c>not_meta_descendant</c>.</summary>
    public async Task<IReadOnlyList<TodoDto>> GetSessionTodos(Guid sessionId) =>
        Unwrap(await facade.GetSessionTodosAsync(sessionId, Context.ConnectionAborted));

    /// <summary>C42. Stops a descendant of a Meta root, recursively. Errors: <c>unknown_session</c>, <c>not_meta_descendant</c>.</summary>
    public async Task StopAgent(Guid sessionId) =>
        Unwrap(await facade.StopAgentAsync(sessionId, Context.ConnectionAborted));

    /// <summary>C36. Snapshot of a PipelineRun component of a surface (ids come from the stored surface). Errors: <c>not_meta_session</c>, <c>unknown_turn</c>, <c>unknown_surface</c>, <c>unknown_component</c>.</summary>
    public async Task<PipelineCardDto> GetPipelineCard(Guid sessionId, Guid turnId, string componentId) =>
        Unwrap(await facade.GetPipelineCardAsync(sessionId, turnId, componentId, Context.ConnectionAborted));

    /// <summary>Share to Dyson: prompt carrying files staged through <c>POST /api/remote/uploads</c> (1 to 8 ids, or text alone).</summary>
    public async Task<SendPromptResultDto> SendPromptWithUploads(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        Guid[] uploadIds)
    {
        if (!Guid.TryParse(Context.User?.FindFirst("deviceId")?.Value, out var deviceId))
            throw new HubException("A valid device token is required.");
        return Unwrap(await facade.SendPromptWithUploadsAsync(
            deviceId, sessionId, text, clientMessageId, uploadIds, Context.ConnectionAborted));
    }

    // OnConnectedAsync already aborted a connection without a usable claim, so this never sees an empty id in practice.
    private Guid CallerDeviceId() =>
        Guid.TryParse(Context.User?.FindFirst("deviceId")?.Value, out var id) ? id : throw new HubException("unauthorized");

    // The hub is the transport boundary: this is where Result errors turn into the exception SignalR reports.
    private static T Unwrap<T>(Result<T, string> result) =>
        result.IsError ? throw new HubException(result.Error) : result.Value;

    private static void Unwrap(VoidResult<string> result)
    {
        if (result.IsError)
            throw new HubException(result.Error);
    }
}

/// <summary>
/// Singleton (per remote app) connection registry: connections per device (max 3), subscription leases per
/// connection (max 10), ordered pushes, and revocation (<c>Revoked()</c> then abort). Subscribes once to
/// <see cref="DysonRemoteAccessChangedEvent"/> and drops that subscription on dispose.
/// ponytail: ceiling = in-memory, single process; upgrade path = a shared store if the hub is ever scaled out.
/// </summary>
public sealed class DysonRemoteHubConnections : IDisposable
{
    public const int MaxConnectionsPerDevice = 3;
    public const int MaxSubscriptionsPerConnection = 10;

    // The transport flushes asynchronously; aborting right after the write could drop Revoked().
    private const int RevokeFlushDelayMs = 100;
    private const int RevokeSendTimeoutMs = 1000;

    private readonly IHubContext<DysonRemoteHub> _hub;
    private readonly IDisposable? _busSubscription;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    // Revocation is permanent: remembering ids closes the race where a token validated just before the revoke
    // event registers its connection just after it. ponytail: grows by one Guid per revoked device per process.
    private readonly HashSet<Guid> _revoked = [];
    private bool _disposed;

    public DysonRemoteHubConnections(IHubContext<DysonRemoteHub> hub, DysonMessageBus? bus = null)
    {
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        if (bus is null)
            return;

        var subscribed = bus.Subscribe<DysonRemoteAccessChangedEvent>(
            DysonBusScopes.Subject(DysonSubjects.Local),
            e => OnAccessChanged(e));
        // Without this subscription a revoked device would keep its open connection: fail loudly.
        if (subscribed.IsError)
            throw new InvalidOperationException("Remote hub could not subscribe to revocations: " + subscribed.Error);
        _busSubscription = subscribed.Value;
    }

    /// <summary>Registers a connection. False when the device already has <see cref="MaxConnectionsPerDevice"/>.</summary>
    public bool TryAdd(Guid deviceId, HubCallerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        lock (_gate)
        {
            if (_disposed || _revoked.Contains(deviceId)
                || _entries.Values.Count(e => e.DeviceId == deviceId) >= MaxConnectionsPerDevice)
                return false;
            _entries[context.ConnectionId] = new Entry(context.ConnectionId, deviceId, context);
            return true;
        }
    }

    /// <summary>Forgets the connection and disposes its subscription leases.</summary>
    public void Remove(string connectionId)
    {
        IDisposable[] leases;
        lock (_gate)
        {
            if (!_entries.Remove(connectionId, out var entry))
                return;
            leases = [.. entry.Subscriptions.Values];
            entry.Subscriptions.Clear();
        }

        DisposeAll(leases);
    }

    /// <summary>Idempotent per session; at most <see cref="MaxSubscriptionsPerConnection"/> per connection.</summary>
    public async Task<VoidResult<string>> SubscribeAsync(
        string connectionId,
        Guid sessionId,
        DysonRemoteSessionFacade facade,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(facade);
        Guid deviceId;

        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(connectionId, out entry))
                return VoidResult<string>.AsError(ClosedError);
            deviceId = entry.DeviceId;
            if (entry.Subscriptions.ContainsKey(sessionId))
                return VoidResult<string>.Success;
            if (entry.Subscriptions.Count >= MaxSubscriptionsPerConnection)
                return VoidResult<string>.AsError($"At most {MaxSubscriptionsPerConnection} subscriptions per connection.");
        }

        // Callbacks run on engine threads: queue the send, never wait for it.
        var leased = await facade.SubscribeSessionAsync(
            sessionId,
            (id, turn) => _ = Send(entry, "TurnUpserted", id, turn),
            (id, status) => _ = Send(entry, "SessionStatus", id, status),
            cancellationToken,
            deviceId).ConfigureAwait(false);
        if (leased.IsError)
            return VoidResult<string>.AsError(leased.Error);

        // Meta roots also get the agents/plans panel feed (no-op lease otherwise); one combined lease per session.
        var panel = await facade.SubscribeMetaPanelAsync(
            sessionId,
            (id, agents) => _ = Send(entry, "MetaAgentsChanged", id, agents),
            (workDirectoryId, plans) => _ = Send(entry, "PlansChanged", workDirectoryId, plans),
            cancellationToken,
            (workDirectoryId, files) => _ = Send(entry, "ScratchChanged", workDirectoryId, files)).ConfigureAwait(false);
        // A panel failure only means no panel feed: the conversation subscription still stands.
        var combined = new CombinedLease(leased.Value, panel.IsError ? NoPanelLease.Instance : panel.Value);
        bool closed;
        lock (_gate)
        {
            closed = !_entries.ContainsKey(connectionId);
            if (!closed && entry.Subscriptions.TryAdd(sessionId, combined))
                return VoidResult<string>.Success;
        }

        // Connection went away while subscribing, or a duplicate won the race: release the extra lease.
        combined.Dispose();
        return closed ? VoidResult<string>.AsError(ClosedError) : VoidResult<string>.Success;
    }

    public void Unsubscribe(string connectionId, Guid sessionId)
    {
        IDisposable? lease = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(connectionId, out var entry))
                entry.Subscriptions.Remove(sessionId, out lease);
        }

        lease?.Dispose();
    }

    public void Dispose()
    {
        _busSubscription?.Dispose();
        IDisposable[] leases;
        lock (_gate)
        {
            _disposed = true;
            leases = [.. _entries.Values.SelectMany(e => e.Subscriptions.Values)];
            _entries.Clear();
        }

        DisposeAll(leases);
    }

    private const string ClosedError = "Connection is closed.";

    private void OnAccessChanged(DysonRemoteAccessChangedEvent change)
    {
        if (change.RevokedDeviceIds is not { Count: > 0 } revoked)
            return;

        Entry[] targets;
        lock (_gate)
        {
            _revoked.UnionWith(revoked);
            targets = [.. _entries.Values.Where(e => revoked.Contains(e.DeviceId))];
        }

        // Runs on the publisher thread: never block it.
        foreach (var target in targets)
            _ = RevokeAsync(target);
    }

    private async Task RevokeAsync(Entry entry)
    {
        try
        {
            // A stalled earlier send must not keep a revoked connection open: bound the wait, then always abort.
            await Task.WhenAny(Send(entry, "Revoked"), Task.Delay(RevokeSendTimeoutMs)).ConfigureAwait(false);
            await Task.Delay(RevokeFlushDelayMs).ConfigureAwait(false);
        }
        finally
        {
            entry.Context.Abort();
        }
    }

    /// <summary>Per-connection FIFO so snapshots of one turn cannot overtake each other.</summary>
    private Task Send(Entry entry, string method, params object?[] args)
    {
        lock (entry)
            return entry.Tail = SendAfter(entry.Tail, entry.ConnectionId, method, args);
    }

    private async Task SendAfter(Task previous, string connectionId, string method, object?[] args)
    {
        await previous.ConfigureAwait(false);
        try
        {
            await _hub.Clients.Client(connectionId).SendCoreAsync(method, args).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Connection gone: the client re-syncs with Subscribe + GetConversation(sinceTurnId) on reconnect.
        }
    }

    private static void DisposeAll(IDisposable[] leases)
    {
        foreach (var lease in leases)
            lease.Dispose();
    }

    private sealed class CombinedLease(IDisposable session, IDisposable panel) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                session.Dispose();
            }
            finally
            {
                panel.Dispose();
            }
        }
    }

    private sealed class NoPanelLease : IDisposable
    {
        public static readonly NoPanelLease Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class Entry(string connectionId, Guid deviceId, HubCallerContext context)
    {
        public string ConnectionId { get; } = connectionId;
        public Guid DeviceId { get; } = deviceId;
        public HubCallerContext Context { get; } = context;

        /// <summary>Guarded by <see cref="DysonRemoteHubConnections._gate"/>.</summary>
        public Dictionary<Guid, IDisposable> Subscriptions { get; } = [];

        /// <summary>Guarded by <c>lock (entry)</c>.</summary>
        public Task Tail { get; set; } = Task.CompletedTask;
    }
}
