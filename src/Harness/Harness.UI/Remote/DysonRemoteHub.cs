using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Harness.UI.Remote;

/// <summary>
/// <c>/hubs/remote</c> (contract v1). Hubs are transient: all per-connection state lives in the singleton
/// <see cref="DysonRemoteConnections"/>. A failed <c>Result</c> becomes a <see cref="HubException"/>, whose
/// message reaches the client. Server to client: <c>TurnUpserted(sessionId, TurnDto)</c>,
/// <c>SessionStatus(sessionId, SessionStatusDto)</c>, <c>Revoked()</c>; for a Meta root also
/// <c>MetaAgentsChanged(sessionId, MetaAgentsDto)</c>, <c>PlansChanged(workDirectoryId, PlanDto[])</c> and
/// <c>ScratchChanged(workDirectoryId, ScratchFileSummaryDto[])</c>.
/// </summary>
[Authorize(AuthenticationSchemes = DysonDeviceAuthHandler.SchemeName)]
public sealed class DysonRemoteHub(
    DysonRemoteSessionFacade facade,
    DysonRemoteConnections connections,
    DysonRemoteServerInfo info,
    IHubContext<DysonRemoteHub> hubContext) : Hub
{
    private const string CallerKey = "dyson.remote.caller";

    public override Task OnConnectedAsync()
    {
        // Over the per-device cap (or no usable device claim): drop the connection right after the handshake.
        var caller = DysonDeviceAuthHandler.ReadCaller(Context.User);
        if (caller.IsError)
        {
            Context.Abort();
            return Task.CompletedTask;
        }

        Context.Items[CallerKey] = caller.Value;
        if (!connections.TryAdd(new DysonSignalRRemotePeer(hubContext, Context, caller.Value)))
            Context.Abort();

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
        return Unwrap(await facade.SendPromptWithUploadsAsync(
            CallerDeviceId(), sessionId, text, clientMessageId, uploadIds, Context.ConnectionAborted));
    }

    // OnConnectedAsync already aborted a connection without a usable claim, so this never sees an empty id in practice.
    private Guid CallerDeviceId() =>
        Context.Items.TryGetValue(CallerKey, out var caller) && caller is DysonRemoteDeviceIdentity identity
            ? identity.DeviceId
            : throw new HubException("unauthorized");

    // The hub is the transport boundary: this is where Result errors turn into the exception SignalR reports.
    private static T Unwrap<T>(Result<T, string> result) =>
        result.IsError ? throw new HubException(result.Error) : result.Value;

    private static void Unwrap(VoidResult<string> result)
    {
        if (result.IsError)
            throw new HubException(result.Error);
    }
}

/// <summary>SignalR adapter of <see cref="IDysonRemotePeer"/>: pushes through the hub context, aborts through the caller context.</summary>
internal sealed class DysonSignalRRemotePeer(
    IHubContext<DysonRemoteHub> hub,
    HubCallerContext context,
    DysonRemoteDeviceIdentity caller) : IDysonRemotePeer
{
    public string ConnectionId => context.ConnectionId;

    public DysonRemoteDeviceIdentity Caller => caller;

    public async Task<VoidResult<string>> SendAsync(string method, object?[] args)
    {
        // Transport boundary: a gone connection throws in SignalR, here it becomes an error result.
        try
        {
            await hub.Clients.Client(ConnectionId).SendCoreAsync(method, args).ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
        catch (Exception ex)
        {
            return VoidResult<string>.AsError(ex.Message, ex);
        }
    }

    public void Abort() => context.Abort();
}
