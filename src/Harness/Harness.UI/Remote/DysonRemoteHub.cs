using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Harness.UI.Remote;

/// <summary>
/// <c>/hubs/remote</c> (contract v1). Hubs are transient: all per-connection state lives in the singleton
/// <see cref="DysonRemoteConnections"/>, and every typed method delegates to the one method table in
/// <see cref="DysonRemoteDispatcher"/> (drift-tested against this class). A failed <c>Result</c> becomes a
/// <see cref="HubException"/>, whose message reaches the client. Server to client: <c>TurnUpserted(sessionId, TurnDto)</c>,
/// <c>SessionStatus(sessionId, SessionStatusDto)</c>, <c>Revoked()</c>, <c>DesktopActive(bool)</c> (C46, on connect and on change); for a Meta root also
/// <c>MetaAgentsChanged(sessionId, MetaAgentsDto)</c>, <c>PlansChanged(workDirectoryId, PlanDto[])</c> and
/// <c>ScratchChanged(workDirectoryId, ScratchFileSummaryDto[])</c> and <c>MetaHudChanged(sessionId, MetaHudDto?)</c> (null: HUD cleared).
/// </summary>
[Authorize(AuthenticationSchemes = DysonDeviceAuthHandler.SchemeName)]
public sealed class DysonRemoteHub(
    DysonRemoteConnections connections,
    IHubContext<DysonRemoteHub> hubContext,
    // Null only in host tests that start the remote app without a session facade; the first hub call then fails "unavailable".
    DysonRemoteDispatcher? dispatcher = null) : Hub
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

    // Synchronous like before: the signature stays identical, and the answer is the dispatcher's own server info.
    public ServerInfo GetServerInfo() =>
        dispatcher?.Info ?? throw new HubException(DysonRemoteDispatcher.UnavailableError);

    public async Task<IReadOnlyList<WorkDirectoryDto>> ListWorkDirectories() =>
        await Call<IReadOnlyList<WorkDirectoryDto>>(nameof(ListWorkDirectories)).ConfigureAwait(false);

    public async Task<IReadOnlyList<SessionDto>> ListSessions(Guid workDirectoryId) =>
        await Call<IReadOnlyList<SessionDto>>(nameof(ListSessions), workDirectoryId).ConfigureAwait(false);

    public async Task<ConversationDto> GetConversation(
        Guid sessionId,
        Guid? beforeTurnId,
        Guid? sinceTurnId,
        int limit = DysonRemoteSessionFacade.DefaultConversationLimit) =>
        await Call<ConversationDto>(nameof(GetConversation), sessionId, beforeTurnId, sinceTurnId, limit).ConfigureAwait(false);

    public async Task<ToolCallDetailDto> GetToolCall(Guid sessionId, Guid turnId, string callId) =>
        await Call<ToolCallDetailDto>(nameof(GetToolCall), sessionId, turnId, callId).ConfigureAwait(false);

    public async Task<MetaAgentsDto> ListMetaAgents(Guid sessionId) =>
        await Call<MetaAgentsDto>(nameof(ListMetaAgents), sessionId).ConfigureAwait(false);

    /// <summary>C38. Open question cards of a Meta root, oldest first. Errors: <c>not_meta_session</c>, <c>unknown_session</c>.</summary>
    public async Task<IReadOnlyList<PendingQuestionDto>> ListPendingQuestions(Guid sessionId) =>
        await Call<IReadOnlyList<PendingQuestionDto>>(nameof(ListPendingQuestions), sessionId).ConfigureAwait(false);

    /// <summary>C43. Pending-question index rows of a Meta root (secure-data requests included, read-only: keys and descriptions, never values), oldest first. Errors: <c>not_meta_session</c>, <c>unknown_session</c>.</summary>
    public async Task<IReadOnlyList<PendingUserQuestionDto>> ListPendingUserQuestions(Guid sessionId) =>
        await Call<IReadOnlyList<PendingUserQuestionDto>>(nameof(ListPendingUserQuestions), sessionId).ConfigureAwait(false);

    /// <summary>C44. Drops one pending-question row (the chat card stays); a missing row is success. Errors: <c>not_meta_session</c>, <c>unknown_session</c>, <c>secure_data_host_only</c>.</summary>
    public async Task DismissPendingQuestion(Guid sessionId, Guid questionId) =>
        await CallVoid(nameof(DismissPendingQuestion), sessionId, questionId).ConfigureAwait(false);

    public async Task<IReadOnlyList<PlanDto>> ListPlans(Guid workDirectoryId) =>
        await Call<IReadOnlyList<PlanDto>>(nameof(ListPlans), workDirectoryId).ConfigureAwait(false);

    /// <summary>C40. Meta scratch files without bodies, newest first. Errors: <c>unknown_work_directory</c>.</summary>
    public async Task<IReadOnlyList<ScratchFileSummaryDto>> ListScratchFiles(Guid workDirectoryId) =>
        await Call<IReadOnlyList<ScratchFileSummaryDto>>(nameof(ListScratchFiles), workDirectoryId).ConfigureAwait(false);

    /// <summary>C45. The Meta root's persistent HUD surface, or null (no HUD, or not a Meta root). Errors: <c>unknown_session</c>.</summary>
    public async Task<MetaHudDto?> GetMetaHud(Guid sessionId) =>
        await Call<MetaHudDto?>(nameof(GetMetaHud), sessionId).ConfigureAwait(false);

    public async Task<PlanDetailDto> GetPlan(Guid workDirectoryId, long planId) =>
        await Call<PlanDetailDto>(nameof(GetPlan), workDirectoryId, planId).ConfigureAwait(false);

    /// <summary>C29. Errors: <c>unknown_work_directory</c>, <c>unknown_scratch</c>.</summary>
    public async Task<ScratchFileDto> GetScratchFile(Guid workDirectoryId, long scratchId) =>
        await Call<ScratchFileDto>(nameof(GetScratchFile), workDirectoryId, scratchId).ConfigureAwait(false);

    /// <summary>C30. Media tokens are bound to the calling device. Errors: <c>unknown_work_directory</c>, <c>invalid_path</c>, <c>file_not_found</c>.</summary>
    public async Task<WorkFileDto> GetWorkFile(Guid workDirectoryId, string relativePath) =>
        await Call<WorkFileDto>(nameof(GetWorkFile), workDirectoryId, relativePath).ConfigureAwait(false);

    /// <summary>C31. Errors: <c>unknown_work_directory</c>, <c>invalid_path</c>, <c>file_not_found</c>.</summary>
    public async Task<WorkDirectoryListingDto> ListWorkDirectoryEntries(Guid workDirectoryId, string relativePath) =>
        await Call<WorkDirectoryListingDto>(nameof(ListWorkDirectoryEntries), workDirectoryId, relativePath).ConfigureAwait(false);

    public async Task Subscribe(Guid sessionId) =>
        await CallVoid(nameof(Subscribe), sessionId).ConfigureAwait(false);

    public async Task Unsubscribe(Guid sessionId) =>
        await CallVoid(nameof(Unsubscribe), sessionId).ConfigureAwait(false);

    public async Task<SendPromptResultDto> SendPrompt(Guid sessionId, string text, string? clientMessageId) =>
        await Call<SendPromptResultDto>(nameof(SendPrompt), sessionId, text, clientMessageId).ConfigureAwait(false);

    public async Task<SendPromptResultDto> SendPromptWithImages(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        PromptImageDto[] images) =>
        await Call<SendPromptResultDto>(nameof(SendPromptWithImages), sessionId, text, clientMessageId, images).ConfigureAwait(false);

    public async Task<SessionModelDto> GetSessionModel(Guid sessionId) =>
        await Call<SessionModelDto>(nameof(GetSessionModel), sessionId).ConfigureAwait(false);

    public async Task<SessionModelDto> SetSessionModel(Guid sessionId, string slug, string? effort) =>
        await Call<SessionModelDto>(nameof(SetSessionModel), sessionId, slug, effort).ConfigureAwait(false);

    public async Task<SessionDto> OpenMetaSession(Guid workDirectoryId) =>
        await Call<SessionDto>(nameof(OpenMetaSession), workDirectoryId).ConfigureAwait(false);

    public async Task CancelPrompt(Guid sessionId) =>
        await CallVoid(nameof(CancelPrompt), sessionId).ConfigureAwait(false);

    public async Task AnswerQuestion(Guid sessionId, Guid questionId, string[] selected, string? customText) =>
        await CallVoid(nameof(AnswerQuestion), sessionId, questionId, selected, customText).ConfigureAwait(false);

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
        await Call<SubmitA2uiActionResultDto>(
            nameof(SubmitA2uiAction), sessionId, turnId, surfaceId, sourceComponentId, localModel).ConfigureAwait(false);

    /// <summary>C41. Todo rows of a Meta root or one of its descendants. Errors: <c>unknown_session</c>, <c>not_meta_descendant</c>.</summary>
    public async Task<IReadOnlyList<TodoDto>> GetSessionTodos(Guid sessionId) =>
        await Call<IReadOnlyList<TodoDto>>(nameof(GetSessionTodos), sessionId).ConfigureAwait(false);

    /// <summary>C42. Stops a descendant of a Meta root, recursively. Errors: <c>unknown_session</c>, <c>not_meta_descendant</c>.</summary>
    public async Task StopAgent(Guid sessionId) =>
        await CallVoid(nameof(StopAgent), sessionId).ConfigureAwait(false);

    /// <summary>C36. Snapshot of a PipelineRun component of a surface (ids come from the stored surface). Errors: <c>not_meta_session</c>, <c>unknown_turn</c>, <c>unknown_surface</c>, <c>unknown_component</c>.</summary>
    public async Task<PipelineCardDto> GetPipelineCard(Guid sessionId, Guid turnId, string componentId) =>
        await Call<PipelineCardDto>(nameof(GetPipelineCard), sessionId, turnId, componentId).ConfigureAwait(false);

    /// <summary>Share to Dyson: prompt carrying files staged through <c>POST /api/remote/uploads</c> (1 to 8 ids, or text alone).</summary>
    public async Task<SendPromptResultDto> SendPromptWithUploads(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        Guid[] uploadIds) =>
        await Call<SendPromptResultDto>(nameof(SendPromptWithUploads), sessionId, text, clientMessageId, uploadIds).ConfigureAwait(false);

    // OnConnectedAsync already aborted a connection without a usable claim, so this never sees an empty identity in practice.
    private DysonRemoteDeviceIdentity Caller() =>
        Context.Items.TryGetValue(CallerKey, out var caller) && caller is DysonRemoteDeviceIdentity identity
            ? identity
            : throw new HubException("unauthorized");

    private Task<Result<object?, string>> Dispatch(string method, object?[] args) =>
        dispatcher is null
            ? Task.FromResult(Result<object?, string>.AsError(DysonRemoteDispatcher.UnavailableError))
            : dispatcher.InvokeAsync(Caller(), Context.ConnectionId, method, args, Context.ConnectionAborted);

    // The hub is the transport boundary: this is where Result errors turn into the exception SignalR reports.
    private async Task<T> Call<T>(string method, params object?[] args)
    {
        var result = await Dispatch(method, args).ConfigureAwait(false);
        return result.IsError ? throw new HubException(result.Error) : (T)result.Value!;
    }

    private async Task CallVoid(string method, params object?[] args)
    {
        var result = await Dispatch(method, args).ConfigureAwait(false);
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
