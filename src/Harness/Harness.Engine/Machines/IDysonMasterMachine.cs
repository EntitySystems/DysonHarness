using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// One PC whose work directories and Meta Agent this app can work with: the local one, or a paired peer.
/// Every fallible member returns a Result; local and remote return the same DTO shapes.
/// </summary>
public interface IDysonMasterMachine
{
    DysonMachineId Id { get; }

    /// <summary>Host name for the badge.</summary>
    string DisplayName { get; }

    bool IsRemote { get; }

    DysonMachineCapabilities Capabilities { get; }

    /// <summary>The local machine is always <see cref="DysonMachineConnectionState.Connected"/>.</summary>
    DysonMachineConnectionState State { get; }

    event Action<DysonMachineConnectionState>? StateChanged;

    Task<Result<IReadOnlyList<WorkDirectoryDto>, string>> ListWorkDirectoriesAsync(CancellationToken ct = default);

    /// <summary>C25: find-or-create the Meta root of the work directory and return a channel bound to it. Dispose the channel to drop its subscriptions.</summary>
    Task<Result<IDysonMetaAgentChannel, string>> OpenMetaAsync(Guid workDirectoryId, CancellationToken ct = default);

    IDysonWorkDirectoryBrowser Files { get; }
}

/// <summary>The Meta root of one work directory on one machine, plus any agent of its tree. Dispose = unsubscribe everything.</summary>
public interface IDysonMetaAgentChannel : IAsyncDisposable
{
    Guid SessionId { get; }

    Guid WorkDirectoryId { get; }

    /// <summary>Meta root or any agent of its tree (C26/C27).</summary>
    Task<Result<ConversationDto, string>> GetConversationAsync(
        Guid sessionId, Guid? before, Guid? since, int limit, CancellationToken ct);

    /// <summary>Live turn / status pushes of one session of the tree (agent logs). Dispose the lease to detach.</summary>
    Task<Result<IAsyncDisposable, string>> SubscribeAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Text, or text with images (C23), or text with uploads (C33).</summary>
    Task<Result<SendPromptResultDto, string>> SendPromptAsync(DysonMetaPromptRequest req, CancellationToken ct);

    Task<VoidResult<string>> CancelAsync(CancellationToken ct);

    Task<VoidResult<string>> AnswerQuestionAsync(
        Guid questionId, IReadOnlyList<string> selected, string? custom, CancellationToken ct);

    /// <summary>C35.</summary>
    Task<Result<SubmitA2uiActionResultDto, string>> SubmitA2uiActionAsync(
        Guid turnId, string surfaceId, string componentId, JsonObject localModel, CancellationToken ct);

    /// <summary>C36.</summary>
    Task<Result<PipelineCardDto, string>> GetPipelineCardAsync(Guid turnId, string componentId, CancellationToken ct);

    /// <summary>C27.</summary>
    Task<Result<ToolCallDetailDto, string>> GetToolCallAsync(Guid sessionId, Guid turnId, string callId, CancellationToken ct);

    /// <summary>C21.</summary>
    Task<Result<MetaAgentsDto, string>> ListAgentsAsync(CancellationToken ct);

    /// <summary>C38.</summary>
    Task<Result<IReadOnlyList<PendingQuestionDto>, string>> ListPendingQuestionsAsync(CancellationToken ct);

    /// <summary>C43: the pending-question index rows (secure data included, read-only). A host without it answers <see cref="DysonRemoteDispatcher.UnknownMethodError"/>.</summary>
    Task<Result<IReadOnlyList<PendingUserQuestionDto>, string>> ListPendingUserQuestionsAsync(CancellationToken ct);

    /// <summary>C44: drops one pending row (the card stays). A secure-data row is refused with <c>secure_data_host_only</c>.</summary>
    Task<VoidResult<string>> DismissPendingQuestionAsync(Guid questionId, CancellationToken ct);

    /// <summary>C22.</summary>
    Task<Result<IReadOnlyList<PlanDto>, string>> ListPlansAsync(CancellationToken ct);

    Task<Result<PlanDetailDto, string>> GetPlanAsync(long planId, CancellationToken ct);

    /// <summary>C40: newest first.</summary>
    Task<Result<IReadOnlyList<ScratchFileSummaryDto>, string>> ListScratchAsync(CancellationToken ct);

    /// <summary>C29.</summary>
    Task<Result<ScratchFileDto, string>> GetScratchAsync(long id, CancellationToken ct);

    /// <summary>
    /// Stages one file on the machine (<c>POST /api/remote/uploads?fileName=</c>, raw bytes) and returns the id to put in
    /// <see cref="DysonMetaPromptRequest.UploadIds"/>. Remote channels only; the local channel returns <c>not_supported_yet</c>.
    /// Errors: <c>unauthorized</c>, <c>bad_name</c>, <c>empty_file</c>, <c>too_large</c>, <c>busy</c> (rate limit or too many), <c>not_supported_yet</c> (old desktop), <c>unreachable</c>.
    /// </summary>
    Task<Result<RemoteUploadDto, string>> UploadAsync(Stream content, string fileName, string? contentType, CancellationToken ct);

    /// <summary>C41: the Meta root or any descendant (<c>not_meta_descendant</c> otherwise).</summary>
    Task<Result<IReadOnlyList<TodoDto>, string>> GetTodosAsync(Guid sessionId, CancellationToken ct);

    /// <summary>C42: stops a descendant of the Meta root, recursively.</summary>
    Task<VoidResult<string>> StopAgentAsync(Guid agentSessionId, CancellationToken ct);

    /// <summary>C45: the Meta root's HUD, or null when it has none (an old host without the method also answers null).</summary>
    Task<Result<DysonRemoteMetaHud?, string>> GetMetaHudAsync(CancellationToken ct);

    /// <summary>C24.</summary>
    Task<Result<SessionModelDto, string>> GetModelAsync(CancellationToken ct);

    Task<Result<SessionModelDto, string>> SetModelAsync(string slug, string? effort, CancellationToken ct);
}

/// <summary>Reads of one machine's work directories (Files tab, file viewer, media). Paths are work-relative.</summary>
public interface IDysonWorkDirectoryBrowser
{
    /// <summary>C31: one folder, lazily. <paramref name="relativePath"/> "" is the work root.</summary>
    Task<Result<WorkDirectoryListingDto, string>> ListAsync(Guid workDirectoryId, string relativePath, CancellationToken ct);

    /// <summary>C30.</summary>
    Task<Result<WorkFileDto, string>> ReadAsync(Guid workDirectoryId, string relativePath, CancellationToken ct);

    /// <summary>C32. <paramref name="range"/> is a <c>Range</c> header value, <paramref name="ifNoneMatch"/> an <c>If-None-Match</c> value.</summary>
    Task<Result<DysonMachineMediaResponse, string>> OpenMediaAsync(
        string mediaToken, string? range, string? ifNoneMatch, CancellationToken ct);
}

/// <summary>Finds peers (mDNS today; others plug in later). Browsing ends when <c>ct</c> is cancelled.</summary>
public interface IDysonPeerDiscovery
{
    /// <summary>E.g. <c>lan-mdns</c>.</summary>
    string Name { get; }

    IAsyncEnumerable<DysonPeerAnnouncement> BrowseAsync(CancellationToken ct);
}

/// <summary>Reaches a peer: probe, plain HTTP (pairing, uploads, media) and the hub channel. Every call is pinned before any byte is sent.</summary>
public interface IDysonPeerTransport
{
    /// <summary>E.g. <c>lan-https-signalr</c>; matches <see cref="DysonPeerEndpoint.Transport"/>.</summary>
    string Name { get; }

    bool CanReach(DysonPeerEndpoint endpoint);

    /// <summary><c>GET /api/remote/info</c>. With <paramref name="expectedPin"/> a different certificate fails; without it the presented one is only reported.</summary>
    Task<Result<DysonPeerInfo, string>> ProbeAsync(DysonPeerEndpoint endpoint, string? expectedPin, CancellationToken ct);

    HttpMessageInvoker CreateHttp(DysonPeerEndpoint endpoint, string pin);

    Task<Result<IDysonPeerChannel, string>> ConnectAsync(
        DysonPeerEndpoint endpoint, string pin, string token, CancellationToken ct);
}

/// <summary>An open, authenticated hub connection to a peer.</summary>
public interface IDysonPeerChannel : IAsyncDisposable
{
    DysonPeerChannelState State { get; }

    event Action<DysonPeerChannelState>? StateChanged;

    /// <summary>True once the peer rejected the token (HTTP 401 or a <c>Revoked()</c> push): the channel stops retrying and the token is dead.</summary>
    bool AuthRejected { get; }

    /// <summary>True once a (re)connect saw a certificate that is not the pinned one: the channel stops retrying and never sends.</summary>
    bool IdentityChanged { get; }

    Task<Result<T, string>> InvokeAsync<T>(string method, object?[] args, CancellationToken ct);

    /// <summary>Registers a server push handler. Dispose to unregister.</summary>
    IDisposable On(string eventName, Type[] argTypes, Func<object?[], Task> handler);
}
