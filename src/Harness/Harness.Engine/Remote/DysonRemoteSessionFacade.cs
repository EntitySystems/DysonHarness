using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

/// <summary>
/// Hub-facing reads and actions for remote devices (API v1). Singleton over the local-subject
/// <see cref="DysonSessionRuntime"/>. Repositories are Scoped, so each call opens a short
/// <see cref="IServiceScopeFactory"/> scope. Prompts go through
/// <see cref="DysonSessionRuntime.EnqueueAndDrainAsync"/>; live turns are pushed as full snapshots.
/// </summary>
public sealed partial class DysonRemoteSessionFacade
{
    public const int MaxPromptLength = 20_000;
    public const int MaxClientMessageIdLength = 64;
    public const int DefaultConversationLimit = 50;
    public const int MaxConversationLimit = 200;
    public const int PushIntervalMs = 250;
    public const int MetaPanelPushIntervalMs = 500;
    public const int MaxRememberedClientMessageIds = 1000;
    public const string UnknownTurnError = "unknown_turn";
    public const string UnknownSessionError = "unknown_session";
    public const string UnknownToolCallError = "unknown_tool_call";
    public const string OpenOnDesktopError = "Open this session on the desktop first.";
    public const string NotMetaSessionError = "not_meta_session";
    public const string NotMetaDescendantError = "not_meta_descendant";
    public const string UnknownPlanError = "unknown_plan";
    public const string ModelSwitchUnsupportedError = "model_switch_unsupported";
    public const string UnknownModelError = "unknown_model";
    /// <summary>C44: a secure-data request can only be answered or cancelled on the host PC.</summary>
    public const string SecureDataHostOnlyError = "secure_data_host_only";
    public const string UnknownEffortError = "unknown_effort";
    public const int MaxPromptImages = 4;
    public const int MaxPromptImageBytes = 5 * 1024 * 1024;
    public const int MaxPromptUploads = DysonComposerUploads.MaxPendingFiles;
    public const string NoWorkDirectoryError = "Session has no work directory.";
    private const string SpokenPrefix = "[spoken] ";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DysonSessionRuntimeRegistry _registry;
    private readonly DysonMessageBus? _bus;
    private readonly DysonRemoteUploadStaging? _uploads;

    // ponytail: in-memory echo map, lost on restart; clients also match by turnId from the SendPrompt result.
    private readonly ConcurrentDictionary<Guid, string> _clientMessageIds = new();
    private readonly ConcurrentQueue<Guid> _clientMessageIdOrder = new();

    private readonly object _feedGate = new();
    private readonly Dictionary<Guid, SessionFeed> _feeds = [];
    private readonly Dictionary<Guid, MetaPanelFeed> _metaFeeds = [];

    /// <param name="bus">Optional. Without it the Meta panel lists work and no live pushes are sent.</param>
    /// <param name="uploads">Optional. Without it <see cref="SendPromptWithUploadsAsync"/> fails with a clear error.</param>
    /// <param name="workFiles">Optional (C29 to C32 reads and media tokens). Defaults to one over <paramref name="scopeFactory"/>.</param>
    public DysonRemoteSessionFacade(
        IServiceScopeFactory scopeFactory,
        DysonSessionRuntimeRegistry registry,
        DysonMessageBus? bus = null,
        DysonRemoteUploadStaging? uploads = null,
        DysonRemoteWorkFiles? workFiles = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _bus = bus;
        _uploads = uploads;
        WorkFiles = workFiles ?? new DysonRemoteWorkFiles(scopeFactory);
    }

    /// <summary>Work-directory file reads and the media token store behind <c>/api/remote/media/{token}</c>.</summary>
    public DysonRemoteWorkFiles WorkFiles { get; }

    // ---- Scratch, files, folders (C29 to C31) ----------------------------------------------

    public Task<Result<ScratchFileDto, string>> GetScratchFileAsync(
        Guid workDirectoryId, long scratchId, CancellationToken cancellationToken = default) =>
        WorkFiles.GetScratchFileAsync(workDirectoryId, scratchId, cancellationToken);

    /// <summary>Media tokens are minted for <paramref name="deviceId"/> only.</summary>
    public Task<Result<WorkFileDto, string>> GetWorkFileAsync(
        Guid deviceId, Guid workDirectoryId, string? relativePath, CancellationToken cancellationToken = default) =>
        WorkFiles.GetWorkFileAsync(deviceId, workDirectoryId, relativePath, cancellationToken);

    public Task<Result<WorkDirectoryListingDto, string>> ListWorkDirectoryEntriesAsync(
        Guid workDirectoryId, string? relativePath, CancellationToken cancellationToken = default) =>
        WorkFiles.ListWorkDirectoryEntriesAsync(workDirectoryId, relativePath, cancellationToken);

    // ---- Reads -----------------------------------------------------------------------------

    public async Task<Result<IReadOnlyList<WorkDirectoryDto>, string>> ListWorkDirectoriesAsync(
        CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonWorkDirectoryRepository>();
        var listed = await repo.ListAsync(cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Result<IReadOnlyList<WorkDirectoryDto>, string>.AsError(listed.Error);

        IReadOnlyList<WorkDirectoryDto> dtos = listed.Value
            .OrderByDescending(w => w.LastOpenedUtc)
            .Select(w => new WorkDirectoryDto(w.Id, w.Name, w.AbsolutePath, AsUtc(w.LastOpenedUtc)))
            .ToList();
        return Result<IReadOnlyList<WorkDirectoryDto>, string>.AsValue(dtos);
    }

    /// <summary>
    /// Root sessions of the work directory, newest activity first. Legacy duplicate Meta Agent roots collapse to
    /// the one the desktop uses (<see cref="DysonMetaAgentRoots.SelectCurrent"/>); older ids still load by id.
    /// </summary>
    public async Task<Result<IReadOnlyList<SessionDto>, string>> ListSessionsAsync(
        Guid workDirectoryId,
        CancellationToken cancellationToken = default)
    {
        if (workDirectoryId == Guid.Empty)
            return Result<IReadOnlyList<SessionDto>, string>.AsError("Work directory id is required.");

        var runtime = await GetRuntimeAsync(cancellationToken).ConfigureAwait(false);
        if (runtime.IsError)
            return Result<IReadOnlyList<SessionDto>, string>.AsError(runtime.Error);

        Result<IReadOnlyList<DysonSessionSummary>, string> listed;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
            listed = await repo.ListSessionsAsync(workDirectoryId, rootsOnly: true, cancellationToken)
                .ConfigureAwait(false);
        }

        if (listed.IsError)
            return Result<IReadOnlyList<SessionDto>, string>.AsError(listed.Error);

        var live = runtime.Value;
        var currentMeta = DysonMetaAgentRoots.SelectCurrent(listed.Value);
        IReadOnlyList<SessionDto> dtos = listed.Value
            .Where(s => !DysonSessionPolicy.IsMetaAgent(s.AgentMode) || s.Id == currentMeta?.Id)
            .Order(DysonMetaAgentRoots.Comparer)
            .Select(s => new SessionDto(
                s.Id,
                s.Title,
                s.AgentMode,
                s.Status.ToString(),
                DysonSessionPolicy.IsMetaAgent(s.AgentMode),
                live.IsBusy(s.Id),
                live.GetQueuedPromptCount(s.Id),
                AsUtc(s.LastActivityUtc)))
            .ToList();
        return Result<IReadOnlyList<SessionDto>, string>.AsValue(dtos);
    }

    /// <summary>
    /// Neither cursor: newest <paramref name="limit"/> turns. <paramref name="beforeTurnId"/>: older, exclusive.
    /// <paramref name="sinceTurnId"/>: catch-up, inclusive. Unknown cursor: error <see cref="UnknownTurnError"/>.
    /// </summary>
    public async Task<Result<ConversationDto, string>> GetConversationAsync(
        Guid sessionId,
        Guid? beforeTurnId = null,
        Guid? sinceTurnId = null,
        int limit = DefaultConversationLimit,
        CancellationToken cancellationToken = default,
        Guid deviceId = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<ConversationDto, string>.AsError(loaded.Error);

        var session = loaded.Value.Session;
        var allTurns = session.Turns.ToArray();
        var window = SelectWindow(
            allTurns,
            beforeTurnId,
            sinceTurnId,
            limit,
            IsMetaRoot(session) ? IsRemoteVisible : null);
        if (window.IsError)
            return Result<ConversationDto, string>.AsError(window.Error);

        var metaRoot = IsMetaRoot(session);
        // C34: one projection per page (O(turns)), shared by every turn of it.
        var projection = metaRoot ? DysonA2uiFeedProjection.Build(allTurns) : null;
        var dtos = window.Value.Turns.Select(t => ToTurnDto(t, ClientMessageIdFor, metaRoot, projection)).ToList();
        // C37: media tokens are per device, so a page for a known device gets them minted on its copy of the surface.
        if (deviceId != Guid.Empty && dtos.Any(d => d.A2ui is not null))
        {
            var workDirectoryId = await WorkDirectoryIdAsync(sessionId, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < dtos.Count; i++)
            {
                if (dtos[i].A2ui is { } surface)
                    dtos[i] = dtos[i] with { A2ui = await DecorateMediaAsync(deviceId, workDirectoryId, surface, cancellationToken).ConfigureAwait(false) };
            }
        }

        return Result<ConversationDto, string>.AsValue(new ConversationDto(dtos, window.Value.HasMore));
    }

    /// <summary>
    /// Full arguments and result of one tool call (C27), any session. Errors <see cref="UnknownSessionError"/>,
    /// <see cref="UnknownTurnError"/>, <see cref="UnknownToolCallError"/>.
    /// </summary>
    public async Task<Result<ToolCallDetailDto, string>> GetToolCallAsync(
        Guid sessionId,
        Guid turnId,
        string callId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<ToolCallDetailDto, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);

        var turn = loaded.Value.Session.Turns.ToArray().FirstOrDefault(t => t.Id == turnId);
        if (turn is null)
            return Result<ToolCallDetailDto, string>.AsError(UnknownTurnError);

        var detail = DysonRemoteToolCalls.Detail(turn, callId);
        return detail is null
            ? Result<ToolCallDetailDto, string>.AsError(UnknownToolCallError)
            : Result<ToolCallDetailDto, string>.AsValue(detail);
    }

    /// <summary>
    /// The Meta root's agent tree: top level newest first, children ascending. Persisted-only nodes carry no
    /// model, activity or todos. Error <see cref="NotMetaSessionError"/> for any other session.
    /// </summary>
    public async Task<Result<MetaAgentsDto, string>> ListMetaAgentsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<MetaAgentsDto, string>.AsError(loaded.Error);
        if (!DysonSessionPolicy.IsMetaAgent(loaded.Value.Session.Mode))
            return Result<MetaAgentsDto, string>.AsError(NotMetaSessionError);

        return Result<MetaAgentsDto, string>.AsValue(
            await ProjectAgentsAsync(loaded.Value.Session, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// C38: the Meta root's open question cards (unanswered, not withdrawn, embedded ones included), oldest first.
    /// Error <see cref="NotMetaSessionError"/> for any other session. Live changes arrive as the usual <c>TurnUpserted</c>.
    /// </summary>
    public async Task<Result<IReadOnlyList<PendingQuestionDto>, string>> ListPendingQuestionsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<IReadOnlyList<PendingQuestionDto>, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);
        if (!IsMetaRoot(loaded.Value.Session))
            return Result<IReadOnlyList<PendingQuestionDto>, string>.AsError(NotMetaSessionError);

        IReadOnlyList<PendingQuestionDto> pending = loaded.Value.Session.Turns.ToArray()
            .Where(t => t.Kind == DysonAgentTurnKind.DisplayInfo && t.SecureDataRequest is null && t.UserQuestion is { Answer: null })
            .OrderBy(t => t.StartedUtc)
            .Select(t => new PendingQuestionDto(
                t.Id,
                (t.AssistantText ?? "").Trim(),
                AsUtc(t.StartedUtc),
                ToQuestionDto(t.UserQuestion!)))
            .ToList();
        return Result<IReadOnlyList<PendingQuestionDto>, string>.AsValue(pending);
    }

    /// <summary>
    /// C43: the Meta root's pending-question index rows (the desktop Questions list), oldest first, secure-data requests
    /// included. A host without the repository lists nothing. Errors as <see cref="ListPendingQuestionsAsync"/>.
    /// </summary>
    public async Task<Result<IReadOnlyList<PendingUserQuestionDto>, string>> ListPendingUserQuestionsAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);
        if (!IsMetaRoot(loaded.Value.Session))
            return Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsError(NotMetaSessionError);

        var repo = loaded.Value.Session.Config.PendingUserQuestions;
        if (repo is null)
            return Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsValue([]);

        var listed = await repo.ListAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsError(listed.Error);

        IReadOnlyList<PendingUserQuestionDto> rows = listed.Value.Select(ToPendingUserQuestionDto).ToList();
        return Result<IReadOnlyList<PendingUserQuestionDto>, string>.AsValue(rows);
    }

    /// <summary>
    /// C45: the Meta root's persistent HUD surface, or null when it has none (never written, deleted, or empty). A session that
    /// is not a Meta root has no HUD, so it answers null too. Unknown sessions answer <see cref="UnknownSessionError"/>.
    /// Like a chat surface it carries <c>embeddedQuestions</c> (QuestionSlot) and, for a known <paramref name="deviceId"/>, C37 <c>@media</c> tokens.
    /// </summary>
    public async Task<Result<MetaHudDto?, string>> GetMetaHudAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default,
        Guid deviceId = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<MetaHudDto?, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);

        var hud = IsMetaRoot(loaded.Value.Session) ? ProjectHud(loaded.Value.Session) : null;
        if (hud is not null && deviceId != Guid.Empty)
        {
            var workDirectoryId = await WorkDirectoryIdAsync(sessionId, cancellationToken).ConfigureAwait(false);
            hud = hud with { Surface = await DecorateMediaAsync(deviceId, workDirectoryId, hud.Surface, cancellationToken).ConfigureAwait(false) };
        }

        return Result<MetaHudDto?, string>.AsValue(hud);
    }

    private static MetaHudDto? ProjectHud(DysonAgentSession session)
    {
        var turns = session.Turns.ToArray();
        return DysonMetaHud.Find(turns) is { } hud
            ? new MetaHudDto(hud.TurnId, A2uiToJson(hud.Surface, DysonMetaHud.EmbeddedQuestions(turns, hud.Surface)))
            : null;
    }

    /// <summary>
    /// C44: drops one pending-question row of a Meta root (the chat card stays) and refreshes the desktop list. A row that is
    /// already gone is success. A secure-data row is refused with <see cref="SecureDataHostOnlyError"/>.
    /// </summary>
    public async Task<VoidResult<string>> DismissPendingQuestionAsync(
        Guid sessionId,
        Guid questionId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return VoidResult<string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);
        var session = loaded.Value.Session;
        if (!IsMetaRoot(session))
            return VoidResult<string>.AsError(NotMetaSessionError);

        var repo = session.Config.PendingUserQuestions;
        if (repo is null)
            return VoidResult<string>.Success;

        var listed = await repo.ListAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return VoidResult<string>.AsError(listed.Error);

        var row = listed.Value.FirstOrDefault(r => r.QuestionGuid == questionId);
        if (row is null)
            return VoidResult<string>.Success;
        if (row.Kind == DysonPendingUserQuestionKind.SecureData)
            return VoidResult<string>.AsError(SecureDataHostOnlyError);

        return await DysonPendingUserQuestionHooks.DeleteAnsweredAsync(session, questionId, cancellationToken).ConfigureAwait(false);
    }

    private static PendingUserQuestionDto ToPendingUserQuestionDto(DysonPendingUserQuestion row)
    {
        var message = row.Message;
        if (row.Kind != DysonPendingUserQuestionKind.SecureData)
            return new PendingUserQuestionDto(
                row.TurnId, row.QuestionGuid, "question", message, row.Question,
                row.Choices, row.MultiSelect, row.AllowCustomAnswer, AsUtc(row.CreatedUtc));

        List<SecureFieldDto> fields = [];
        foreach (var choice in row.Choices)
        {
            if (DysonSecureDataRequest.DecodePendingChoice(choice) is { } field)
                fields.Add(new SecureFieldDto(field.Key, field.Description));
        }

        return new PendingUserQuestionDto(
            row.TurnId, row.QuestionGuid, "secureData", message, row.Question,
            [], MultiSelect: false, AllowCustomAnswer: false, AsUtc(row.CreatedUtc), fields);
    }

    /// <summary>Plans of the work directory incl. archived, repository order (newest first). Unknown directory: empty.</summary>
    public async Task<Result<IReadOnlyList<PlanDto>, string>> ListPlansAsync(
        Guid workDirectoryId,
        CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonPlanRepository>();
        var listed = await repo.ListAsync(workDirectoryId, includeArchived: true, cancellationToken)
            .ConfigureAwait(false);
        if (listed.IsError)
        {
            // ponytail: the repository has no typed not-found; matching its message keeps unknown directories an empty list.
            return IsNotFound(listed.Error)
                ? Result<IReadOnlyList<PlanDto>, string>.AsValue([])
                : Result<IReadOnlyList<PlanDto>, string>.AsError(listed.Error);
        }

        IReadOnlyList<PlanDto> dtos = listed.Value.Select(ToPlanDto).ToList();
        return Result<IReadOnlyList<PlanDto>, string>.AsValue(dtos);
    }

    /// <summary>C40. Meta scratch files of the work directory without bodies, newest <c>UpdatedUtc</c> first. Error <c>unknown_work_directory</c>.</summary>
    public async Task<Result<IReadOnlyList<ScratchFileSummaryDto>, string>> ListScratchFilesAsync(
        Guid workDirectoryId,
        CancellationToken cancellationToken = default)
    {
        if (workDirectoryId == Guid.Empty)
            return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsError(DysonRemoteWorkFiles.UnknownWorkDirectoryError);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var directories = scope.ServiceProvider.GetRequiredService<IDysonWorkDirectoryRepository>();
        var directory = await directories.GetAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (directory.IsError)
        {
            return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsError(
                IsNotFound(directory.Error) ? DysonRemoteWorkFiles.UnknownWorkDirectoryError : directory.Error);
        }

        var repo = scope.ServiceProvider.GetRequiredService<IDysonMetaScratchFileRepository>();
        var listed = await repo.ListAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsError(listed.Error);

        IReadOnlyList<ScratchFileSummaryDto> dtos = listed.Value
            .OrderByDescending(f => f.UpdatedUtc)
            .ThenByDescending(f => f.Id)
            .Select(f => new ScratchFileSummaryDto(f.Id, f.Title, AsUtc(f.UpdatedUtc), f.ContentLength))
            .ToList();
        return Result<IReadOnlyList<ScratchFileSummaryDto>, string>.AsValue(dtos);
    }

    /// <summary>One plan with its body. Error <see cref="UnknownPlanError"/> when missing or in another work directory.</summary>
    public async Task<Result<PlanDetailDto, string>> GetPlanAsync(
        Guid workDirectoryId,
        long planId,
        CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonPlanRepository>();
        var loaded = await repo.GetAsync(planId, workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
        {
            return Result<PlanDetailDto, string>.AsError(IsNotFound(loaded.Error) ? UnknownPlanError : loaded.Error);
        }

        var p = loaded.Value;
        return Result<PlanDetailDto, string>.AsValue(new PlanDetailDto(
            p.Id,
            p.Title,
            p.Status.ToString(),
            AsUtc(p.UpdatedUtc),
            p.ArchivedUtc is { } archived ? AsUtc(archived) : null,
            p.BuildAgentId,
            p.Markdown ?? string.Empty));
    }

    // ---- Actions ---------------------------------------------------------------------------

    /// <summary>
    /// Queues a Normal turn and returns once it is accepted (it does not wait for the turn to finish).
    /// <c>Queued</c> is true when the session was busy and the prompt waits its turn.
    /// </summary>
    public async Task<Result<SendPromptResultDto, string>> SendPromptAsync(
        Guid sessionId,
        string? text,
        string? clientMessageId = null,
        CancellationToken cancellationToken = default)
    {
        var valid = ValidatePrompt(text, clientMessageId);
        if (valid.IsError)
            return Result<SendPromptResultDto, string>.AsError(valid.Error);

        return await SendCoreAsync(sessionId, text, clientMessageId, [], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="SendPromptAsync"/> with 1 to <see cref="MaxPromptImages"/> images (C23). Each image is base64 bytes of at most
    /// <see cref="MaxPromptImageBytes"/>, re-encoded by <see cref="DysonUserImageFactory"/>. Text may be blank.
    /// </summary>
    public async Task<Result<SendPromptResultDto, string>> SendPromptWithImagesAsync(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        IReadOnlyList<PromptImageDto>? images,
        CancellationToken cancellationToken = default)
    {
        var decoded = DecodeImages(images);
        if (decoded.IsError)
            return Result<SendPromptResultDto, string>.AsError(decoded.Error);

        var valid = ValidatePrompt(text, clientMessageId, allowBlank: true);
        if (valid.IsError)
            return Result<SendPromptResultDto, string>.AsError(valid.Error);

        return await SendCoreAsync(sessionId, text, clientMessageId, decoded.Value, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<SendPromptResultDto, string>> SendCoreAsync(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        IReadOnlyList<DysonBinaryAttachment> images,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<SendPromptResultDto, string>.AsError(loaded.Error);

        var sendable = CheckSendable(loaded.Value.Session);
        if (sendable.IsError)
            return Result<SendPromptResultDto, string>.AsError(sendable.Error);

        // S5: with file storage configured phone images get RemoteUrl/ObjectKey like desktop composer images.
        await EnsureRemoteUrlsAsync(images, cancellationToken).ConfigureAwait(false);

        return await QueueNewTurnAsync(loaded.Value, text, clientMessageId, images, [], cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Share to Dyson: sends a prompt carrying files that a device staged through <c>POST /api/remote/uploads</c>.
    /// Images become user images (like a desktop composer image); other files are written under the session work
    /// root's composer uploads and listed in the turn's hidden instruction (like a desktop composer attachment).
    /// 1 to <see cref="MaxPromptUploads"/> ids (text may then be blank), or text alone. Unknown, foreign or expired ids
    /// give <see cref="DysonRemoteUploadStaging.NotFound"/> and nothing is queued. Staged files are deleted after a
    /// successful send; a failed send releases them so the same ids can be retried (until they expire).
    /// </summary>
    public async Task<Result<SendPromptResultDto, string>> SendPromptWithUploadsAsync(
        Guid deviceId,
        Guid sessionId,
        string? text,
        string? clientMessageId,
        IReadOnlyList<Guid>? uploadIds,
        CancellationToken cancellationToken = default)
    {
        var ids = uploadIds ?? [];
        var valid = ValidatePrompt(text, clientMessageId, allowBlank: true);
        if (valid.IsError)
            return Result<SendPromptResultDto, string>.AsError(valid.Error);
        if (ids.Count > MaxPromptUploads)
            return Result<SendPromptResultDto, string>.AsError($"At most {MaxPromptUploads} uploads per prompt.");
        if (ids.Count == 0 && string.IsNullOrWhiteSpace(text))
            return Result<SendPromptResultDto, string>.AsError("Prompt text or at least one upload is required.");
        if (ids.Count > 0 && _uploads is null)
            return Result<SendPromptResultDto, string>.AsError("Uploads are not available on this host.");

        IReadOnlyList<StagedUpload> staged = [];
        if (ids.Count > 0)
        {
            var claimed = _uploads!.Claim(deviceId, ids);
            if (claimed.IsError)
                return Result<SendPromptResultDto, string>.AsError(claimed.Error);
            staged = claimed.Value;
        }

        var sent = false;
        try
        {
            var result = await SendUploadsCoreAsync(sessionId, text, clientMessageId, staged, cancellationToken)
                .ConfigureAwait(false);
            sent = result.IsSuccess;
            return result;
        }
        finally
        {
            if (sent)
            {
                foreach (var upload in staged)
                    _uploads!.Delete(upload);
            }
            else if (staged.Count > 0)
            {
                _uploads!.Release(staged);
            }
        }
    }

    private async Task<Result<SendPromptResultDto, string>> SendUploadsCoreAsync(
        Guid sessionId,
        string? text,
        string? clientMessageId,
        IReadOnlyList<StagedUpload> staged,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<SendPromptResultDto, string>.AsError(loaded.Error);

        var session = loaded.Value.Session;
        var sendable = CheckSendable(session);
        if (sendable.IsError)
            return Result<SendPromptResultDto, string>.AsError(sendable.Error);

        // Decode every image first so a bad image fails before any file is written.
        var images = new List<DysonBinaryAttachment>();
        var files = new List<StagedUpload>();
        foreach (var upload in staged)
        {
            if (!DysonComposerUploads.LooksLikeImage(null, upload.FileName))
            {
                files.Add(upload);
                continue;
            }

            var bytes = await ReadStagedAsync(upload, cancellationToken).ConfigureAwait(false);
            if (bytes.IsError)
                return Result<SendPromptResultDto, string>.AsError(bytes.Error);
            var created = DysonUserImageFactory.CreateFromBytes(upload.FileName, bytes.Value);
            if (created.IsError)
                return Result<SendPromptResultDto, string>.AsError($"{upload.FileName}: {created.Error}");
            images.Add(created.Value);
        }

        await EnsureRemoteUrlsAsync(images, cancellationToken).ConfigureAwait(false);

        var paths = new List<string>(files.Count);
        if (files.Count > 0)
        {
            var root = await ResolveSessionWorkRootAsync(session, cancellationToken).ConfigureAwait(false);
            if (root.IsError)
                return Result<SendPromptResultDto, string>.AsError(root.Error);
            var fs = await DysonWorkspaceFileSystems.CreateLocalAsync(root.Value, cancellationToken).ConfigureAwait(false);
            if (fs.IsError)
                return Result<SendPromptResultDto, string>.AsError(fs.Error);

            foreach (var upload in files)
            {
                var bytes = await ReadStagedAsync(upload, cancellationToken).ConfigureAwait(false);
                if (bytes.IsError)
                    return Result<SendPromptResultDto, string>.AsError(bytes.Error);
                var written = await DysonComposerUploads.WriteAsync(fs.Value, upload.FileName, bytes.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (written.IsError)
                    return Result<SendPromptResultDto, string>.AsError($"{upload.FileName}: {written.Error}");
                paths.Add(written.Value);
            }
        }

        return await QueueNewTurnAsync(loaded.Value, text, clientMessageId, images, paths, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<SendPromptResultDto, string>> QueueNewTurnAsync(
        Loaded loaded,
        string? text,
        string? clientMessageId,
        IReadOnlyList<DysonBinaryAttachment> images,
        IReadOnlyList<string> attachedPaths,
        CancellationToken cancellationToken)
    {
        var echo = string.IsNullOrEmpty(clientMessageId) ? null : clientMessageId;
        // Blank text is the desktop's empty-instruction turn (attachments carry the prompt).
        var turn = string.IsNullOrWhiteSpace(text)
            ? new DysonAgentTurn
            {
                Kind = DysonAgentTurnKind.Normal,
                Instruction = string.Empty,
                StartedUtc = DateTime.UtcNow,
            }
            : DysonAgentSession.CreateNormalTurn(text);
        foreach (var image in images)
            turn.AddUserImage(image);
        if (attachedPaths.Count > 0)
            turn.HiddenInstruction = DysonComposerUploads.FormatAttachedPaths(attachedPaths);
        if (echo is not null)
            RememberClientMessageId(turn.Id, echo);

        var queued = await QueueTurnAsync(loaded, turn, cancellationToken).ConfigureAwait(false);
        if (queued.IsError)
            return Result<SendPromptResultDto, string>.AsError(queued.Error);

        return Result<SendPromptResultDto, string>.AsValue(new SendPromptResultDto(turn.Id, queued.Value, echo));
    }

    /// <summary>Mirrors DysonUiHost.EnsureSessionWorktreeIfNeededAsync: the worktree fork needs the desktop host.</summary>
    private static VoidResult<string> CheckSendable(DysonAgentSession session) =>
        session.Parent is null
        && string.Equals(session.Mode, DysonAgentModes.Work, StringComparison.OrdinalIgnoreCase)
        && session.WorktreeEnabled
        && string.IsNullOrWhiteSpace(session.WorktreeAbsolutePath)
            ? VoidResult<string>.AsError(OpenOnDesktopError)
            : VoidResult<string>.Success;

    /// <summary>The desktop's active work root: the session worktree when it has one, else its work directory.</summary>
    private async Task<Result<string, string>> ResolveSessionWorkRootAsync(
        DysonAgentSession session,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(session.WorktreeAbsolutePath))
            return Result<string, string>.AsValue(session.WorktreeAbsolutePath);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
        var full = await sessions.GetFullSessionAsync(session.PersistenceId, cancellationToken).ConfigureAwait(false);
        if (full.IsError)
            return Result<string, string>.AsError(full.Error);
        if (full.Value.Session.WorkDirectoryId is not { } workDirectoryId)
            return Result<string, string>.AsError(NoWorkDirectoryError);

        var workDirectories = scope.ServiceProvider.GetRequiredService<IDysonWorkDirectoryRepository>();
        var wd = await workDirectories.GetAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        return wd.IsError || string.IsNullOrWhiteSpace(wd.Value.AbsolutePath)
            ? Result<string, string>.AsError(NoWorkDirectoryError)
            : Result<string, string>.AsValue(wd.Value.AbsolutePath);
    }

    /// <summary>
    /// Uploads images to the configured S3 storage (desktop composer behaviour). No storage, or no settings source in
    /// this host: a no-op, the images stay inline base64. A storage setting or upload error is logged and never fails
    /// the send (the image stays inline), like the desktop session's vision step.
    /// </summary>
    private async Task EnsureRemoteUrlsAsync(
        IReadOnlyList<DysonBinaryAttachment> images,
        CancellationToken cancellationToken)
    {
        if (images.Count == 0)
            return;

        DysonS3FileStorage? storage;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var settings = scope.ServiceProvider.GetService<IDysonSubjectSettingsRepository>();
            if (settings is null)
                return;
            var resolved = await DysonS3FileStorage.ResolveAsync(settings, cancellationToken).ConfigureAwait(false);
            if (resolved.IsError)
            {
                System.Diagnostics.Debug.WriteLine($"Remote file storage: {resolved.Error}");
                return;
            }

            storage = resolved.Value;
        }

        if (storage is null)
            return;

        foreach (var image in images)
        {
            var uploaded = await storage.EnsureRemoteUrlAsync(image, cancellationToken).ConfigureAwait(false);
            if (uploaded.IsError)
                System.Diagnostics.Debug.WriteLine($"Remote file storage: {uploaded.Error}");
        }
    }

    private static async Task<Result<byte[], string>> ReadStagedAsync(StagedUpload upload, CancellationToken cancellationToken)
    {
        try
        {
            return Result<byte[], string>.AsValue(
                await File.ReadAllBytesAsync(upload.Path, cancellationToken).ConfigureAwait(false));
        }
        catch (IOException)
        {
            return Result<byte[], string>.AsError(DysonRemoteUploadStaging.NotFound);
        }
        catch (UnauthorizedAccessException)
        {
            return Result<byte[], string>.AsError(DysonRemoteUploadStaging.NotFound);
        }
    }

    /// <summary>Cancels the running and waiting prompts of the session (queued turns stay queued).</summary>
    public async Task<VoidResult<string>> CancelPromptAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            return VoidResult<string>.AsError("Session id is required.");

        var runtime = await GetRuntimeAsync(cancellationToken).ConfigureAwait(false);
        if (runtime.IsError)
            return VoidResult<string>.AsError(runtime.Error);

        return runtime.Value.CancelPrompt(sessionId);
    }

    /// <summary>
    /// C41: the todo rows of a Meta root or any descendant of one, in creation order. Errors:
    /// <see cref="UnknownSessionError"/>, <see cref="NotMetaDescendantError"/> (a session outside every Meta tree).
    /// </summary>
    public async Task<Result<IReadOnlyList<TodoDto>, string>> GetSessionTodosAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var member = await LoadTreeMemberAsync(sessionId, allowRoot: true, cancellationToken).ConfigureAwait(false);
        if (member.IsError)
            return Result<IReadOnlyList<TodoDto>, string>.AsError(member.Error);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
        var listed = await repo.ListTodosAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Result<IReadOnlyList<TodoDto>, string>.AsError(IsNotFound(listed.Error) ? UnknownSessionError : listed.Error);

        IReadOnlyList<TodoDto> dtos = listed.Value
            .OrderBy(t => t.Sequence)
            .Select(t => new TodoDto(t.TaskCode, t.DisplayName, t.Status.ToString(), t.Comments, AsUtc(t.UpdatedUtc)))
            .ToList();
        return Result<IReadOnlyList<TodoDto>, string>.AsValue(dtos);
    }

    /// <summary>
    /// C42: stops a descendant of a Meta root and everything below it, like the desktop roster's "Cancel execution"
    /// (drop queued prompts, cancel prompts, <c>StopSubagentAsync</c>, persist Stopped). Already terminal or not live: success.
    /// Errors: <see cref="UnknownSessionError"/>, <see cref="NotMetaDescendantError"/> (also for the Meta root itself).
    /// </summary>
    public async Task<VoidResult<string>> StopAgentAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var member = await LoadTreeMemberAsync(sessionId, allowRoot: false, cancellationToken).ConfigureAwait(false);
        if (member.IsError)
            return VoidResult<string>.AsError(member.Error);

        var runtime = member.Value.Runtime;
        // ponytail: only the live tree is stopped; a persisted-Active child nobody loaded (after a restart) is left to recovery.
        if (FindWithParent(member.Value.Root, sessionId) is not { } hit || hit.Node.IsTerminal)
            return VoidResult<string>.Success;

        await StopDescendantsAsync(runtime, hit.Node).ConfigureAwait(false);
        await StopOneAsync(runtime, hit.Parent, hit.Node).ConfigureAwait(false);
        return VoidResult<string>.Success;
    }

    private static (DysonAgentSession Parent, DysonAgentSession Node)? FindWithParent(DysonAgentSession parent, Guid id)
    {
        foreach (var child in parent.SubSessions.ToArray())
        {
            if (child.PersistenceId == id)
                return (parent, child);
            if (FindWithParent(child, id) is { } deeper)
                return deeper;
        }

        return null;
    }

    private async Task StopDescendantsAsync(DysonSessionRuntime runtime, DysonAgentSession parent)
    {
        // Snapshot, deepest first: StopSubagentAsync mutates the parent's maps.
        foreach (var child in parent.SubSessions.ToArray())
        {
            await StopDescendantsAsync(runtime, child).ConfigureAwait(false);
            await StopOneAsync(runtime, parent, child).ConfigureAwait(false);
        }
    }

    private async Task StopOneAsync(DysonSessionRuntime runtime, DysonAgentSession parent, DysonAgentSession child)
    {
        if (child.PersistenceId != Guid.Empty)
        {
            _ = runtime.DiscardQueuedPrompts(child.PersistenceId);
            _ = runtime.CancelPrompt(child.PersistenceId);
        }

        if (child.Id <= 0 || child.IsTerminal || child.PersistenceId == Guid.Empty)
            return;

        var stopped = await parent.StopSubagentAsync(child.Id, "Stopped by user.", recursive: false).ConfigureAwait(false);
        if (stopped.IsError)
            return;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
        _ = await repo.UpdateSessionMetaAsync(
            new DysonSessionMetaUpdate { SessionId = child.PersistenceId, Status = child.Status },
            CancellationToken.None).ConfigureAwait(false);
        _ = await repo.AppendLogAsync(
            DysonSessionLogPayload.CreateEntry(
                child.PersistenceId,
                DysonSessionLogKind.SessionStatusChanged,
                new DysonSessionLogSessionStatusChanged(child.Status, child.LastReportSummary ?? "Stopped by user.")),
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads <paramref name="sessionId"/> and proves it sits in a Meta tree: walks the remembered parent ids to the root and
    /// requires a Meta root. The root itself passes only with <paramref name="allowRoot"/>.
    /// </summary>
    private async Task<Result<TreeMember, string>> LoadTreeMemberAsync(
        Guid sessionId,
        bool allowRoot,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<TreeMember, string>.AsError(IsNotFound(loaded.Error) ? UnknownSessionError : loaded.Error);

        var runtime = loaded.Value.Runtime;
        // The persisted ParentSessionId chain is authoritative; the runtime's parent map is only filled for hydrated trees.
        var rootId = sessionId;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
            // ponytail: depth guard so a ParentSessionId cycle in bad data cannot loop forever.
            for (var depth = 0; depth < 64; depth++)
            {
                var full = await repo.GetFullSessionAsync(rootId, cancellationToken).ConfigureAwait(false);
                if (full.IsError || full.Value.Session.ParentSessionId is not { } parentId || parentId == Guid.Empty)
                    break;

                rootId = parentId;
            }
        }

        var root = loaded.Value.Session;
        if (rootId != sessionId)
        {
            var rootLoaded = await runtime.LoadSessionAsync(rootId, cancellationToken).ConfigureAwait(false);
            if (rootLoaded.IsError)
                return Result<TreeMember, string>.AsError(NotMetaDescendantError);

            root = rootLoaded.Value;
        }

        if (!IsMetaRoot(root) || (rootId == sessionId && !allowRoot))
            return Result<TreeMember, string>.AsError(NotMetaDescendantError);

        return Result<TreeMember, string>.AsValue(new TreeMember(runtime, root));
    }

    private sealed record TreeMember(DysonSessionRuntime Runtime, DysonAgentSession Root);

    /// <summary>
    /// Answers a Meta <c>PostUserQuestion</c> card: records the answer, queues the answer turn and deletes the
    /// pending row. A failed send clears the recorded answer. Parked-parent-event reminders are not appended
    /// (they live in the UI host).
    /// </summary>
    public async Task<VoidResult<string>> AnswerQuestionAsync(
        Guid sessionId,
        Guid questionId,
        IReadOnlyList<string>? selected,
        string? customText,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return VoidResult<string>.AsError(loaded.Error);

        return await AnswerAndQueueAsync(loaded.Value, questionId, selected ?? [], customText).ConfigureAwait(false);
    }

    /// <summary>Shared by <see cref="AnswerQuestionAsync"/> and <see cref="SubmitA2uiActionAsync"/>.</summary>
    private async Task<VoidResult<string>> AnswerAndQueueAsync(
        Loaded loaded,
        Guid questionId,
        IReadOnlyList<string> selected,
        string? customText)
    {
        var session = loaded.Session;
        // The flow records the answer first; a phone dropping mid-call must not leave it answered but undelivered,
        // so nothing after this point observes the caller's token.
        var built = await DysonUserQuestionAnswerFlow
            .BuildAnswerTurnAsync(session, questionId, selected, customText, CancellationToken.None)
            .ConfigureAwait(false);
        if (built.IsError)
            return VoidResult<string>.AsError(built.Error);

        var queued = await QueueTurnAsync(loaded, built.Value.Turn, CancellationToken.None).ConfigureAwait(false);
        if (queued.IsError)
        {
            session.TryClearUserQuestionAnswer(questionId, built.Value.Answer.AnsweredUtc);
            return VoidResult<string>.AsError(queued.Error);
        }

        var deleted = await DysonPendingUserQuestionHooks
            .DeleteAnsweredAsync(session, questionId, CancellationToken.None)
            .ConfigureAwait(false);
        if (deleted.IsError)
            session.AppendLog($"Pending question row not deleted: {deleted.Error}");

        // The card's TurnUpdated (raised when the answer was recorded) already reached the feed.
        return VoidResult<string>.Success;
    }

    // ---- Model (C24) and Meta root (C25) ---------------------------------------------------

    /// <summary>
    /// The session's model and effort plus the enabled models of its provider kind. Error
    /// <see cref="ModelSwitchUnsupportedError"/> for a session that is not OpenAI-compatible.
    /// </summary>
    public async Task<Result<SessionModelDto, string>> GetSessionModelAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<SessionModelDto, string>.AsError(loaded.Error);

        return await BuildSessionModelAsync(loaded.Value.Session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Switches the session to <paramref name="slug"/> (slug or alias) with <paramref name="effort"/> (null = the slug default).
    /// A busy session applies it at its next provider request. Returns the new <see cref="SessionModelDto"/>.
    /// </summary>
    public async Task<Result<SessionModelDto, string>> SetSessionModelAsync(
        Guid sessionId,
        string? slug,
        string? effort,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return Result<SessionModelDto, string>.AsError(UnknownModelError);

        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<SessionModelDto, string>.AsError(loaded.Error);

        var session = loaded.Value.Session;
        var listed = await BuildSessionModelAsync(session, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return listed;

        var wanted = slug.Trim();
        var option = listed.Value.Models.FirstOrDefault(m => string.Equals(m.Slug, wanted, StringComparison.OrdinalIgnoreCase));
        if (option is null)
            return Result<SessionModelDto, string>.AsError(UnknownModelError);

        var normalized = OpenAiCompatibleAgentProvider.NormalizeReasoningEffort(effort);
        // The slug default and the session's current effort are what the client preselects, so they pass even when
        // the slug's mode list omits them.
        var current = listed.Value.Current;
        if (normalized is not null
            && !option.Efforts.Contains(normalized, StringComparer.OrdinalIgnoreCase)
            && !string.Equals(normalized, option.DefaultEffort, StringComparison.OrdinalIgnoreCase)
            && !(string.Equals(option.Slug, current.Slug, StringComparison.OrdinalIgnoreCase)
                && string.Equals(normalized, current.Effort, StringComparison.OrdinalIgnoreCase)))
        {
            return Result<SessionModelDto, string>.AsError(UnknownEffortError);
        }

        // BuildSessionModelAsync proved the provider is OpenAI-compatible.
        var resolved = await session
            .ResolveSwitchProviderAsync((OpenAiCompatibleAgentProvider)session.SelectedProvider, option.Slug, normalized, cancellationToken)
            .ConfigureAwait(false);
        if (resolved.IsError)
            return Result<SessionModelDto, string>.AsError(resolved.Error);

        var applied = await session.ApplyProviderAsync(resolved.Value, cancellationToken).ConfigureAwait(false);
        if (applied.IsError)
            return Result<SessionModelDto, string>.AsError(applied.Error);

        return await BuildSessionModelAsync(session, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Find-or-create the work directory's Meta Agent root (the one the desktop uses) and return its row.
    /// Concurrent callers share one root (<see cref="DysonMetaAgentRoots.GetOrCreateAsync"/>).
    /// </summary>
    public async Task<Result<SessionDto, string>> OpenMetaSessionAsync(
        Guid workDirectoryId,
        CancellationToken cancellationToken = default)
    {
        if (workDirectoryId == Guid.Empty)
            return Result<SessionDto, string>.AsError("Work directory id is required.");

        var runtime = await GetRuntimeAsync(cancellationToken).ConfigureAwait(false);
        if (runtime.IsError)
            return Result<SessionDto, string>.AsError(runtime.Error);

        Result<(Guid Id, bool Created), string> opened;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
            opened = await DysonMetaAgentRoots.GetOrCreateAsync(
                    repo,
                    workDirectoryId,
                    async ct =>
                    {
                        var created = await runtime.Value.CreateRootAsync(
                                new DysonAgentSessionRuntimeCreateRequest
                                {
                                    AgentMode = DysonAgentModes.MetaAgent,
                                    WorkDirectoryId = workDirectoryId,
                                },
                                ct)
                            .ConfigureAwait(false);
                        return created.IsError
                            ? Result<Guid, string>.AsError(created.Error)
                            : Result<Guid, string>.AsValue(created.Value.PersistenceId);
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (opened.IsError)
            return Result<SessionDto, string>.AsError(opened.Error);

        var listed = await ListSessionsAsync(workDirectoryId, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Result<SessionDto, string>.AsError(listed.Error);

        var row = listed.Value.FirstOrDefault(s => s.Id == opened.Value.Id);
        return row is null
            ? Result<SessionDto, string>.AsError("Could not open the Meta Agent session.")
            : Result<SessionDto, string>.AsValue(row);
    }

    // ---- Push ------------------------------------------------------------------------------

    /// <summary>
    /// Attaches to the (cold-loaded if needed) live session and pushes full <see cref="TurnDto"/> snapshots,
    /// at most one per <see cref="PushIntervalMs"/> per turn, plus <see cref="SessionStatusDto"/> on busy/queue
    /// changes. Ref-counted per session; dispose the result to detach. Callbacks run on engine threads and must
    /// not block.
    /// </summary>
    public async Task<Result<IDisposable, string>> SubscribeSessionAsync(
        Guid sessionId,
        Action<Guid, TurnDto> onTurn,
        Action<Guid, SessionStatusDto> onStatus,
        CancellationToken cancellationToken = default,
        Guid deviceId = default)
    {
        ArgumentNullException.ThrowIfNull(onTurn);
        ArgumentNullException.ThrowIfNull(onStatus);

        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<IDisposable, string>.AsError(loaded.Error);

        // deviceId: C37 media tokens are minted for it on each pushed surface. Default = no decoration (tests, no device).
        var subscriber = new Subscriber(onTurn, onStatus, deviceId);
        lock (_feedGate)
        {
            if (!_feeds.TryGetValue(sessionId, out var feed))
            {
                feed = new SessionFeed(this, loaded.Value.Runtime, loaded.Value.Session);
                _feeds[sessionId] = feed;
            }

            feed.Add(subscriber);
            return Result<IDisposable, string>.AsValue(new FeedLease(this, sessionId, subscriber));
        }
    }

    /// <summary>
    /// Meta root only (any other session gets a no-op lease): full <see cref="MetaAgentsDto"/> snapshots when the
    /// tree changes, full plan lists when the root's work directory plans change and (C40, when <c>onScratch</c> is set)
    /// full scratch lists when its scratch files change and (C45, when <c>onHud</c> is set) the HUD surface or null when it
    /// is cleared (re-pushed when an embedded question changes; <c>@media</c> decorated for a subscriber with a <c>deviceId</c>), each coalesced to one push per
    /// <see cref="MetaPanelPushIntervalMs"/>. Callbacks run on thread-pool threads and must not block. Ref-counted per
    /// Meta root; disposing the last lease unsubscribes from the bus.
    /// </summary>
    public async Task<Result<IDisposable, string>> SubscribeMetaPanelAsync(
        Guid sessionId,
        Action<Guid, MetaAgentsDto> onAgents,
        Action<Guid, IReadOnlyList<PlanDto>> onPlans,
        CancellationToken cancellationToken = default,
        Action<Guid, IReadOnlyList<ScratchFileSummaryDto>>? onScratch = null,
        Action<Guid, MetaHudDto?>? onHud = null,
        Guid deviceId = default)
    {
        ArgumentNullException.ThrowIfNull(onAgents);
        ArgumentNullException.ThrowIfNull(onPlans);

        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<IDisposable, string>.AsError(loaded.Error);
        if (_bus is null || !DysonSessionPolicy.IsMetaAgent(loaded.Value.Session.Mode))
            return Result<IDisposable, string>.AsValue(NoopLease.Instance);

        var workDirectoryId = Guid.Empty;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
            var full = await repo.GetFullSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (full.IsError)
                return Result<IDisposable, string>.AsError(full.Error);
            workDirectoryId = full.Value.Session.WorkDirectoryId ?? Guid.Empty;
        }

        var subscriber = new MetaSubscriber(onAgents, onPlans, onScratch, onHud, deviceId);
        MetaPanelFeed? created = null;
        lock (_feedGate)
        {
            if (!_metaFeeds.TryGetValue(sessionId, out var feed))
            {
                feed = new MetaPanelFeed(this, loaded.Value.Session, workDirectoryId);
                var started = feed.Start(_bus);
                if (started.IsError)
                {
                    feed.Close();
                    return Result<IDisposable, string>.AsError(started.Error);
                }

                _metaFeeds[sessionId] = feed;
                created = feed;
            }

            feed.Add(subscriber);
        }

        // After Start, so an agent spawned meanwhile is either in this projection or reported by its event (see MetaPanelFeed).
        if (created is not null)
            await created.InitialRefreshAsync().ConfigureAwait(false);

        return Result<IDisposable, string>.AsValue(new MetaLease(this, sessionId, subscriber));
    }

    // ---- Pure helpers ----------------------------------------------------------------------

    /// <param name="allowBlank">True when images carry the prompt (C23).</param>
    public static VoidResult<string> ValidatePrompt(string? text, string? clientMessageId, bool allowBlank = false)
    {
        if (!allowBlank && string.IsNullOrWhiteSpace(text))
            return VoidResult<string>.AsError("Prompt text is required.");
        if (text is { Length: > MaxPromptLength })
            return VoidResult<string>.AsError($"Prompt text cannot exceed {MaxPromptLength} characters.");
        if (clientMessageId is { Length: > MaxClientMessageIdLength })
            return VoidResult<string>.AsError($"clientMessageId cannot exceed {MaxClientMessageIdLength} characters.");
        return VoidResult<string>.Success;
    }

    /// <summary>Decodes and re-encodes the images of a C23 prompt: 1 to <see cref="MaxPromptImages"/>, each at most <see cref="MaxPromptImageBytes"/> decoded.</summary>
    public static Result<IReadOnlyList<DysonBinaryAttachment>, string> DecodeImages(IReadOnlyList<PromptImageDto>? images)
    {
        if (images is not { Count: > 0 })
            return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError("At least one image is required.");
        if (images.Count > MaxPromptImages)
            return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError($"At most {MaxPromptImages} images per prompt.");

        // Longest base64 text of MaxPromptImageBytes bytes; checked before allocating the decode buffer.
        const int maxBase64Length = (MaxPromptImageBytes + 2) / 3 * 4;
        var decoded = new List<DysonBinaryAttachment>(images.Count);
        for (var i = 0; i < images.Count; i++)
        {
            var base64 = images[i]?.DataBase64;
            if (string.IsNullOrWhiteSpace(base64))
                return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError($"Image {i + 1} is empty.");
            if (base64.Length > maxBase64Length)
                return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError($"Image {i + 1} is too large (max 5 MB).");

            var buffer = new byte[(base64.Length / 4 + 1) * 3];
            if (!Convert.TryFromBase64String(base64, buffer, out var written))
                return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError($"Image {i + 1} is not valid base64.");
            if (written > MaxPromptImageBytes)
                return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError($"Image {i + 1} is too large (max 5 MB).");

            var created = DysonUserImageFactory.CreateFromBytes(images[i].FileName, buffer.AsSpan(0, written).ToArray());
            if (created.IsError)
                return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsError($"Image {i + 1}: {created.Error}");
            decoded.Add(created.Value);
        }

        return Result<IReadOnlyList<DysonBinaryAttachment>, string>.AsValue(decoded);
    }

    /// <summary>True for a root (parentless) Meta Agent session: the only one whose transcript is projected (C26).</summary>
    public static bool IsMetaRoot(DysonAgentSession session) =>
        DysonMetaChatWindow.Applies(session.Parent?.PersistenceId, session.Mode);

    /// <summary>Mobile visibility of a root Meta turn: the desktop bubble rule, minus the <c>[spoken] </c> echoes.</summary>
    public static bool IsRemoteVisible(DysonAgentTurn turn) =>
        DysonMetaChatWindow.IsVisible(turn)
        && !(turn.Kind == DysonAgentTurnKind.DisplayInfo
            && turn.AssistantText?.StartsWith(SpokenPrefix, StringComparison.Ordinal) == true);

    /// <summary>
    /// Applies the conversation cursor rules to <paramref name="turns"/> (session order, oldest first). With
    /// <paramref name="visible"/>, cursors still resolve against all turns (a hidden cursor id works), but the window
    /// holds only visible turns, so <paramref name="limit"/> and <c>HasMore</c> count visible turns.
    /// </summary>
    public static Result<DysonConversationWindow, string> SelectWindow(
        IReadOnlyList<DysonAgentTurn> turns,
        Guid? beforeTurnId,
        Guid? sinceTurnId,
        int limit,
        Func<DysonAgentTurn, bool>? visible = null)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (beforeTurnId is not null && sinceTurnId is not null)
            return Result<DysonConversationWindow, string>.AsError("Pass at most one of beforeTurnId and sinceTurnId.");

        limit = Math.Clamp(limit, 1, MaxConversationLimit);
        // Candidate range [from, to) of full-list indices, resolved against all turns.
        var from = 0;
        var to = turns.Count;
        if (beforeTurnId is { } before)
        {
            to = IndexOfTurn(turns, before);
            if (to < 0)
                return Result<DysonConversationWindow, string>.AsError(UnknownTurnError);
        }
        else if (sinceTurnId is { } since)
        {
            from = IndexOfTurn(turns, since);
            if (from < 0)
                return Result<DysonConversationWindow, string>.AsError(UnknownTurnError);
        }

        var candidates = new List<DysonAgentTurn>();
        for (var i = from; i < to; i++)
        {
            if (visible is null || visible(turns[i]))
                candidates.Add(turns[i]);
        }

        // since: the first `limit` from the cursor on; otherwise the newest `limit` before it.
        var hasMore = candidates.Count > limit;
        var slice = sinceTurnId is not null
            ? candidates.Take(limit).ToList()
            : candidates.Skip(Math.Max(0, candidates.Count - limit)).ToList();
        return Result<DysonConversationWindow, string>.AsValue(new DysonConversationWindow(slice, hasMore));
    }

    /// <summary>
    /// Pure turn mapping. <paramref name="clientMessageId"/> resolves the echoed id for a turn id. With
    /// <paramref name="metaRoot"/> (C26) the turn is projected like the desktop Meta chat: only a DisplayInfo turn carries
    /// assistant text, only a user's Normal turn carries its instruction (never a harness prompt such as a subagent
    /// report or a pipeline batch), and comments injected during the turn travel as <see cref="TurnDto.Comments"/>.
    /// Without it (C27) the turn also carries its tool-call log and interim texts.
    /// </summary>
    public static TurnDto ToTurnDto(
        DysonAgentTurn turn,
        Func<Guid, string?>? clientMessageId = null,
        bool metaRoot = false,
        DysonA2uiFeedProjection? projection = null)
    {
        ArgumentNullException.ThrowIfNull(turn);

        // A voice utterance is the user's side: show it as the instruction so clients draw a user bubble (C26).
        var voice = DysonVoiceMode.IsVoiceInputDisplay(turn);
        // C34: the desktop surface rules (window, voice, embedded question) applied by the shared projection. Meta root only.
        JsonObject? a2ui = null;
        var agentSurface = false;
        var embedded = false;
        if (metaRoot && projection is not null)
        {
            embedded = !voice && projection.IsEmbedded(turn);
            var index = projection.IndexOf(turn);
            var surface = projection.SurfaceFor(turn, index, voice);
            if (surface is { Components.Count: > 0 })
            {
                a2ui = A2uiToJson(surface, projection.EmbeddedFor(surface));
                agentSurface = true;
            }
            else if (projection.QuestionCardFor(turn, index, voice) is { } card)
            {
                // C34c: no agent form to draw, so the question's host-derived card is the a2ui.
                a2ui = A2uiToJson(card, projection.EmbeddedFor(card));
            }
        }

        // A question drawn inside another surface (QuestionSlot) has no standalone card (C34b).
        QuestionDto? question = turn.UserQuestion is { } q && !embedded ? ToQuestionDto(q) : null;
        IReadOnlyList<ToolCallDto>? toolCalls = null;
        IReadOnlyList<InterimTextDto>? interimTexts = null;
        if (!metaRoot)
        {
            // ponytail: the projection reads engine lists written on other threads; a failure drops the log (not the turn) so it never
            // reaches the engine thread or fails GetConversation. Upgrade path: lock the engine lists.
            try
            {
                (toolCalls, interimTexts) = DysonRemoteToolCalls.Project(turn);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Remote tool-call projection failed: {ex.Message}");
            }
        }

        return new TurnDto(
            turn.Id,
            turn.Kind.ToString(),
            voice ? turn.AssistantText![DysonVoiceMode.InputPrefix.Length..]
                : metaRoot && !DysonMetaChatWindow.ShowsInstruction(turn) ? null
                : turn.Instruction,
            voice || (metaRoot && turn.Kind != DysonAgentTurnKind.DisplayInfo) ? null : turn.AssistantText ?? turn.StreamingPreview,
            turn.AgentTitle,
            AsUtc(turn.StartedUtc),
            turn.CompletedUtc is { } done ? AsUtc(done) : null,
            turn.ToolCalls.Count,
            clientMessageId?.Invoke(turn.Id),
            question,
            turn.UserImages.Count > 0 ? turn.UserImages.Count : null,
            metaRoot ? MetaComments(turn) : null,
            turn.UserImages.Count > 0
                ? turn.UserImages.Select(i => new TurnImageDto(i.FileName, DysonS3FileStorage.HasValidRemoteUrl(i) ? i.RemoteUrl!.Trim() : null)).ToList()
                : null,
            toolCalls,
            interimTexts,
            // C28: root Meta turns only; a voice utterance is the user's bubble and carries no buttons (as the desktop Meta chat).
            // The surface wins: a rendered agent surface's ActionButtons are the actions (desktop rule); a derived question card keeps them.
            metaRoot && !voice && !agentSurface && turn.ConversationActions.Count > 0
                ? turn.ConversationActions
                    .Select(a => new TurnActionDto(a.Name, a.FuncKey, DysonBuiltInConversationActions.RunsOn(a.FuncKey)))
                    .ToList()
                : null,
            a2ui,
            embedded ? true : null);
    }

    internal static QuestionDto ToQuestionDto(DysonUserQuestion q)
    {
        var answer = q.Answer is { } a
            ? new QuestionAnswerDto(a.SelectedChoices, a.CustomText, AsUtc(a.AnsweredUtc))
            : null;
        return new QuestionDto(q.Id, q.Question, q.Choices, q.MultiSelect, q.AllowCustomAnswer, answer);
    }

    /// <summary>The turn's desktop comment bubbles, oldest first. Null when there are none (omitted on the wire).</summary>
    private static IReadOnlyList<string>? MetaComments(DysonAgentTurn turn)
    {
        List<string>? comments = null;
        foreach (var segment in turn.ReasoningLog)
        {
            if (DysonMetaChatWindow.IsChatComment(segment))
                (comments ??= []).Add(segment.Text);
        }

        return comments;
    }

    // ---- Internals -------------------------------------------------------------------------

    private sealed record Loaded(DysonSessionRuntime Runtime, DysonAgentSession Session);

    private async Task<Result<SessionModelDto, string>> BuildSessionModelAsync(
        DysonAgentSession session,
        CancellationToken cancellationToken)
    {
        if (session.SelectedProvider is not OpenAiCompatibleAgentProvider current)
            return Result<SessionModelDto, string>.AsError(ModelSwitchUnsupportedError);

        Result<IReadOnlyList<DysonModelProviderEntity>, string> listed;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IDysonModelRepository>();
            listed = await repo.ListProvidersAsync(cancellationToken).ConfigureAwait(false);
        }

        if (listed.IsError)
            return Result<SessionModelDto, string>.AsError(listed.Error);

        var models = new List<ModelOptionDto>();
        DysonModelSlugEntity? currentSlug = null;
        foreach (var provider in listed.Value)
        {
            var kind = DysonProviderKinds.EffectiveKind(provider.ProviderKind, provider.BaseUrl, provider.ApiKey);
            if (!string.Equals(kind, DysonProviderKinds.OpenAICompatible, StringComparison.Ordinal))
                continue;

            foreach (var slug in provider.Slugs)
            {
                if (current.SlugId is { } currentId && slug.Id == currentId)
                    currentSlug = slug;
                if (!slug.IsEnabled)
                    continue;

                var alias = string.IsNullOrWhiteSpace(slug.DisplayAlias) ? slug.Slug : slug.DisplayAlias.Trim();
                models.Add(ToModelOption(slug, $"{alias} · {provider.DisplayName} / {slug.Slug}", null));
            }
        }

        var currentOption = new ModelOptionDto(
            current.Slug,
            $"{current.DisplayAlias} · {current.ProviderDisplayName} / {current.Slug}",
            currentSlug is null ? [] : Efforts(currentSlug),
            currentSlug is null ? null : DefaultEffort(currentSlug),
            current.ReasoningEffort);
        return Result<SessionModelDto, string>.AsValue(new SessionModelDto(currentOption, models));
    }

    private static ModelOptionDto ToModelOption(DysonModelSlugEntity slug, string label, string? effort) =>
        new(slug.Slug, label, Efforts(slug), DefaultEffort(slug), effort);

    private static List<string> Efforts(DysonModelSlugEntity slug) =>
        [.. slug.ReasoningModes.Select(m => m.Trim()).Where(m => m.Length > 0)];

    private static string? DefaultEffort(DysonModelSlugEntity slug) =>
        string.IsNullOrWhiteSpace(slug.DefaultReasoningEffort) ? null : slug.DefaultReasoningEffort.Trim();

    private static bool IsNotFound(string error) => error.Contains("not found", StringComparison.OrdinalIgnoreCase);

    private static PlanDto ToPlanDto(DysonPlan p) => new(
        p.Id,
        p.Title,
        p.Status.ToString(),
        AsUtc(p.UpdatedUtc),
        p.ArchivedUtc is { } archived ? AsUtc(archived) : null,
        p.BuildAgentId);

    /// <summary>The C21 agent tree of a live Meta root (also the desktop page's projection when no facade is registered).</summary>
    public static async Task<MetaAgentsDto> ProjectAgentsAsync(DysonAgentSession root, CancellationToken cancellationToken)
    {
        var roster = await root.GetChildRosterAsync(includeReports: true, loadPersistedReports: false, cancellationToken)
            .ConfigureAwait(false);
        return new MetaAgentsDto(roster.OrderByDescending(n => n.SubagentId).Select(ToAgentDto).ToList());
    }

    private static AgentNodeDto ToAgentDto(DysonRosterNode n)
    {
        var running = n.Status == DysonSessionStatus.Active;
        var activity = running ? n.LatestStep : DysonAgentSession.RosterReportPreview(n.LastReport);
        return new AgentNodeDto(
            n.PersistenceId,
            n.SubagentId,
            n.AgentMode,
            n.Title,
            n.Status.ToString(),
            running,
            n.ModelLabel,
            string.IsNullOrWhiteSpace(activity) ? null : activity,
            n.TodoTotal > 0 ? n.TodoDone : null,
            n.TodoTotal > 0 ? n.TodoTotal : null,
            n.Children.Select(ToAgentDto).ToList());
    }

    private static HashSet<Guid> CollectIds(MetaAgentsDto tree, Guid rootId)
    {
        var ids = new HashSet<Guid> { rootId };
        var stack = new Stack<AgentNodeDto>(tree.Agents);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            ids.Add(node.Id);
            foreach (var child in node.Children)
                stack.Push(child);
        }

        return ids;
    }

    private async Task<Result<DysonSessionRuntime, string>> GetRuntimeAsync(CancellationToken cancellationToken) =>
        await _registry.GetOrCreateAsync(DysonSubjects.Local, cancellationToken).ConfigureAwait(false);

    private async Task<Result<Loaded, string>> LoadAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (sessionId == Guid.Empty)
            return Result<Loaded, string>.AsError("Session id is required.");

        var runtime = await GetRuntimeAsync(cancellationToken).ConfigureAwait(false);
        if (runtime.IsError)
            return Result<Loaded, string>.AsError(runtime.Error);

        // ponytail: any session id of the local subject loads, children included; the hub only lists roots.
        var session = await runtime.Value.LoadSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session.IsError)
            return Result<Loaded, string>.AsError(session.Error);

        return Result<Loaded, string>.AsValue(new Loaded(runtime.Value, session.Value));
    }

    /// <summary>
    /// Logs the user prompt, then enqueues and drains on the runtime without waiting for the turn to finish.
    /// Returns whether the turn had to wait behind other work.
    /// </summary>
    private async Task<Result<bool, string>> QueueTurnAsync(
        Loaded loaded,
        DysonAgentTurn turn,
        CancellationToken cancellationToken)
    {
        var runtime = loaded.Runtime;
        var session = loaded.Session;
        var sessionId = session.PersistenceId;
        if (sessionId == Guid.Empty)
            return Result<bool, string>.AsError("Session is not persisted.");

        var queued = runtime.IsBusy(sessionId)
            || runtime.HasLivePrompt(sessionId)
            || runtime.GetQueuedPromptCount(sessionId) > 0
            || session.HasAnySummarizingTurn;

        var userLog = DysonSessionLogPayload.CreateEntry(
            sessionId,
            DysonSessionLogKind.UserPrompt,
            new DysonSessionLogUserPrompt(turn.Instruction ?? string.Empty));
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IDysonSessionRepository>();
            var appended = await repo.AppendLogAsync(userLog, cancellationToken).ConfigureAwait(false);
            if (appended.IsError)
                return Result<bool, string>.AsError(appended.Error);
        }

        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The drain runs the whole turn: it must outlive this request, so it gets no request token.
        var drain = runtime.EnqueueAndDrainAsync(
            sessionId,
            turn,
            CancellationToken.None,
            () => accepted.TrySetResult());

        var first = await Task.WhenAny(accepted.Task, drain).ConfigureAwait(false);
        if (ReferenceEquals(first, accepted.Task))
        {
            _ = drain.ContinueWith(
                static t => { _ = t.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            return Result<bool, string>.AsValue(queued);
        }

        var result = await drain.ConfigureAwait(false);
        return result.IsError ? Result<bool, string>.AsError(result.Error) : Result<bool, string>.AsValue(queued);
    }

    private static int IndexOfTurn(IReadOnlyList<DysonAgentTurn> turns, Guid id)
    {
        for (var i = 0; i < turns.Count; i++)
        {
            if (turns[i].Id == id)
                return i;
        }

        return -1;
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private string? ClientMessageIdFor(Guid turnId) =>
        _clientMessageIds.TryGetValue(turnId, out var id) ? id : null;

    private void RememberClientMessageId(Guid turnId, string clientMessageId)
    {
        if (!_clientMessageIds.TryAdd(turnId, clientMessageId))
            return;

        _clientMessageIdOrder.Enqueue(turnId);
        while (_clientMessageIds.Count > MaxRememberedClientMessageIds
            && _clientMessageIdOrder.TryDequeue(out var oldest))
        {
            _clientMessageIds.TryRemove(oldest, out _);
        }
    }

    private void Release(Guid sessionId, Subscriber subscriber)
    {
        lock (_feedGate)
        {
            if (!_feeds.TryGetValue(sessionId, out var feed))
                return;

            if (feed.Remove(subscriber) == 0)
            {
                _feeds.Remove(sessionId);
                feed.Close();
            }
        }
    }

    private void ReleaseMeta(Guid sessionId, MetaSubscriber subscriber)
    {
        lock (_feedGate)
        {
            if (!_metaFeeds.TryGetValue(sessionId, out var feed))
                return;

            if (feed.Remove(subscriber) == 0)
            {
                _metaFeeds.Remove(sessionId);
                feed.Close();
            }
        }
    }

    private sealed class Subscriber(Action<Guid, TurnDto> onTurn, Action<Guid, SessionStatusDto> onStatus, Guid deviceId)
    {
        public Action<Guid, TurnDto> OnTurn { get; } = onTurn;
        public Action<Guid, SessionStatusDto> OnStatus { get; } = onStatus;
        public Guid DeviceId { get; } = deviceId;

        /// <summary>Guarded by <c>lock (subscriber)</c>. Keeps decorated (async) pushes in order for this subscriber.</summary>
        public Task Tail { get; set; } = Task.CompletedTask;
    }

    private sealed record MetaSubscriber(
        Action<Guid, MetaAgentsDto> OnAgents,
        Action<Guid, IReadOnlyList<PlanDto>> OnPlans,
        Action<Guid, IReadOnlyList<ScratchFileSummaryDto>>? OnScratch = null,
        Action<Guid, MetaHudDto?>? OnHud = null,
        Guid DeviceId = default);

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class MetaLease(DysonRemoteSessionFacade owner, Guid sessionId, MetaSubscriber subscriber) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseMeta(sessionId, subscriber);
        }
    }

    private sealed class FeedLease(DysonRemoteSessionFacade owner, Guid sessionId, Subscriber subscriber) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(sessionId, subscriber);
        }
    }

    /// <summary>Leading + trailing throttle: at most one fire per interval (default <see cref="PushIntervalMs"/>).</summary>
    // ponytail: DysonNotifyCoalescer has a fixed 75 ms window; this configurable one is separate on purpose.
    private sealed class Throttle(Action fire, int intervalMs = PushIntervalMs)
    {
        private readonly object _gate = new();
        private long _last = long.MinValue / 2;
        private bool _pending;
        private bool _disposed;

        public void Notify()
        {
            int delay;
            lock (_gate)
            {
                if (_disposed)
                    return;

                var now = Environment.TickCount64;
                var elapsed = now - _last;
                if (elapsed >= intervalMs)
                {
                    _last = now;
                    delay = -1;
                }
                else if (_pending)
                {
                    return;
                }
                else
                {
                    _pending = true;
                    delay = (int)(intervalMs - elapsed);
                }
            }

            if (delay < 0)
            {
                fire();
                return;
            }

            _ = Task.Delay(delay).ContinueWith(
                _ =>
                {
                    lock (_gate)
                    {
                        if (_disposed)
                            return;
                        _pending = false;
                        _last = Environment.TickCount64;
                    }

                    fire();
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }

        public void Dispose()
        {
            lock (_gate)
                _disposed = true;
        }
    }

    /// <summary>One Meta root's panel push wiring, shared by every subscriber of that root.</summary>
    private sealed class MetaPanelFeed
    {
        private readonly DysonRemoteSessionFacade _owner;
        private readonly DysonAgentSession _root;
        private readonly Guid _rootId;
        private readonly Guid _workDirectoryId;
        private readonly object _gate = new();
        private readonly List<MetaSubscriber> _subscribers = [];
        private readonly List<IDisposable> _subscriptions = [];
        // Serializes projection + push so a slow older snapshot cannot overtake a newer one.
        private readonly SemaphoreSlim _projecting = new(1, 1);
        // Same for plans lists.
        private readonly SemaphoreSlim _plansProjecting = new(1, 1);
        // And for scratch lists (C40).
        private readonly SemaphoreSlim _scratchProjecting = new(1, 1);
        // And for the HUD (C45).
        private readonly SemaphoreSlim _hudProjecting = new(1, 1);
        private readonly Throttle _hudThrottle;
        private readonly Throttle _agentsThrottle;
        private readonly Throttle _plansThrottle;
        private readonly Throttle _scratchThrottle;
        // Root + every node of the last projection: O(1) filter for the wildcard handlers. Starts as just the root; the
        // initial projection (run after Start) fills it in.
        private volatile HashSet<Guid> _treeIds;
        // True while a projection runs (initially: until the first one finishes). An event the old ids reject in that
        // window may belong to a node the projection missed, so it is remembered and re-notified after the ids swap.
        private volatile bool _projectionRunning = true;
        private volatile bool _missedWhileProjecting;
        private volatile bool _closed;

        public MetaPanelFeed(
            DysonRemoteSessionFacade owner,
            DysonAgentSession root,
            Guid workDirectoryId)
        {
            _owner = owner;
            _root = root;
            _rootId = root.PersistenceId;
            _workDirectoryId = workDirectoryId;
            _treeIds = [_rootId];
            _agentsThrottle = new Throttle(() => _ = Task.Run(PushAgentsAsync), MetaPanelPushIntervalMs);
            _plansThrottle = new Throttle(() => _ = Task.Run(PushPlansAsync), MetaPanelPushIntervalMs);
            _scratchThrottle = new Throttle(() => _ = Task.Run(PushScratchAsync), MetaPanelPushIntervalMs);
            _hudThrottle = new Throttle(() => _ = Task.Run(PushHudAsync), MetaPanelPushIntervalMs);
        }

        // Fires on the publisher thread: only cheap tests and a Notify. A question turn re-pushes only when the HUD slots it (QuestionSlot).
        private void OnHudTurn(object? sender, DysonAgentTurn turn)
        {
            if (DysonMetaHud.IsHudTurn(turn)
                || (turn.UserQuestion is { } question
                    && DysonMetaHud.FindTurn(_root.Turns.ToArray())?.A2uiSurface is { } hud
                    && DysonA2uiSurfaces.QuestionSlotIds(hud).Contains(question.Id)))
            {
                _hudThrottle.Notify();
            }
        }

        /// <summary>Handlers only call <see cref="Throttle.Notify"/>: they run on the publisher thread.</summary>
        public VoidResult<string> Start(DysonMessageBus bus)
        {
            _root.TurnAdded += OnHudTurn;
            _root.TurnUpdated += OnHudTurn;
            var wildcard = DysonBusScopes.Wildcard;
            var results = new List<Result<IDisposable, string>>
            {
                bus.Subscribe<DysonSubagentSpawnedEvent>(wildcard, e => OnAgentEvent(Guid.Empty, e.ParentPersistenceId)),
                bus.Subscribe<DysonSubagentStatusChangedEvent>(wildcard, e => OnAgentEvent(e.PersistenceId, e.ParentPersistenceId)),
                bus.Subscribe<DysonSubagentActivityChangedEvent>(wildcard, e => OnAgentEvent(e.PersistenceId, null)),
                bus.Subscribe<DysonSubagentModelChangedEvent>(wildcard, e => OnAgentEvent(e.PersistenceId, null)),
                bus.Subscribe<DysonSessionTodosChangedEvent>(wildcard, e => OnAgentEvent(e.PersistenceId, null)),
            };
            if (_workDirectoryId != Guid.Empty)
            {
                results.Add(bus.Subscribe<DysonPlansChangedEvent>(
                    DysonBusScopes.WorkDirectory(_workDirectoryId),
                    _ => _plansThrottle.Notify()));
                results.Add(bus.Subscribe<DysonMetaScratchFilesChangedEvent>(
                    DysonBusScopes.WorkDirectory(_workDirectoryId),
                    _ => _scratchThrottle.Notify()));
            }

            foreach (var result in results)
            {
                if (result.IsError)
                {
                    foreach (var ok in results.Where(r => r.IsSuccess))
                        _subscriptions.Add(ok.Value);
                    return VoidResult<string>.AsError(result.Error);
                }
            }

            _subscriptions.AddRange(results.Select(r => r.Value));
            return VoidResult<string>.Success;
        }

        public void Add(MetaSubscriber subscriber)
        {
            lock (_gate)
                _subscribers.Add(subscriber);
        }

        public int Remove(MetaSubscriber subscriber)
        {
            lock (_gate)
            {
                _subscribers.Remove(subscriber);
                return _subscribers.Count;
            }
        }

        public void Close()
        {
            _closed = true;
            _root.TurnAdded -= OnHudTurn;
            _root.TurnUpdated -= OnHudTurn;
            foreach (var subscription in _subscriptions)
                subscription.Dispose();
            _subscriptions.Clear();
            _agentsThrottle.Dispose();
            _plansThrottle.Dispose();
            _scratchThrottle.Dispose();
            _hudThrottle.Dispose();
        }

        // The root's own events (its streaming activity, todos) are not panel content; its children's are.
        private void OnAgentEvent(Guid persistenceId, Guid? parentPersistenceId)
        {
            var running = _projectionRunning; // read first: if false, the ids below are already the post-projection ones
            var ids = _treeIds;
            if ((persistenceId != _rootId && ids.Contains(persistenceId))
                || (parentPersistenceId is { } parent && ids.Contains(parent)))
            {
                _agentsThrottle.Notify();
            }
            else if (running)
            {
                _missedWhileProjecting = true;
                if (!_projectionRunning) // the projection ended between the check and the flag: nobody will read it
                    _agentsThrottle.Notify();
            }
        }

        /// <summary>Fills the id filter from the current tree without pushing (subscribers list the tree themselves).</summary>
        public Task InitialRefreshAsync() => RefreshAsync(push: false);

        private Task PushAgentsAsync() => RefreshAsync(push: true);

        private async Task RefreshAsync(bool push)
        {
            try
            {
                await _projecting.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_closed)
                        return;

                    _projectionRunning = true;
                    MetaAgentsDto dto;
                    try
                    {
                        dto = await ProjectAgentsAsync(_root, CancellationToken.None).ConfigureAwait(false);
                        _treeIds = CollectIds(dto, _rootId);
                    }
                    finally
                    {
                        _projectionRunning = false;
                    }

                    if (_missedWhileProjecting)
                    {
                        _missedWhileProjecting = false;
                        _agentsThrottle.Notify();
                    }

                    if (!push)
                        return;

                    foreach (var subscriber in Snapshot())
                    {
                        try
                        {
                            subscriber.OnAgents(_rootId, dto);
                        }
                        catch (Exception)
                        {
                            // A broken subscriber must not stop the others.
                        }
                    }
                }
                finally
                {
                    _projecting.Release();
                }
            }
            catch (Exception)
            {
                // Projection failed (store gone, disposed): the next event retries.
            }
        }

        private async Task PushPlansAsync()
        {
            try
            {
                // Serialized like agents: an older list must not overtake a newer one.
                await _plansProjecting.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_closed)
                        return;

                    var plans = await _owner.ListPlansAsync(_workDirectoryId, CancellationToken.None).ConfigureAwait(false);
                    if (plans.IsError)
                        return;

                    foreach (var subscriber in Snapshot())
                    {
                        try
                        {
                            subscriber.OnPlans(_workDirectoryId, plans.Value);
                        }
                        catch (Exception)
                        {
                            // See RefreshAsync.
                        }
                    }
                }
                finally
                {
                    _plansProjecting.Release();
                }
            }
            catch (Exception)
            {
                // The next plan event retries.
            }
        }

        private async Task PushScratchAsync()
        {
            try
            {
                // Serialized like plans: an older list must not overtake a newer one.
                await _scratchProjecting.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_closed)
                        return;

                    var files = await _owner.ListScratchFilesAsync(_workDirectoryId, CancellationToken.None).ConfigureAwait(false);
                    if (files.IsError)
                        return;

                    foreach (var subscriber in Snapshot())
                    {
                        try
                        {
                            subscriber.OnScratch?.Invoke(_workDirectoryId, files.Value);
                        }
                        catch (Exception)
                        {
                            // See RefreshAsync.
                        }
                    }
                }
                finally
                {
                    _scratchProjecting.Release();
                }
            }
            catch (Exception)
            {
                // The next scratch event retries.
            }
        }

        private async Task PushHudAsync()
        {
            try
            {
                // Serialized like scratch: an older snapshot must not overtake a newer one.
                await _hudProjecting.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_closed)
                        return;

                    // Null is a real value here: the HUD was cleared.
                    var hud = ProjectHud(_root);
                    foreach (var subscriber in Snapshot())
                    {
                        try
                        {
                            var pushed = hud is not null && subscriber.DeviceId != Guid.Empty
                                ? hud with { Surface = await _owner.DecorateMediaAsync(subscriber.DeviceId, _workDirectoryId, hud.Surface, CancellationToken.None).ConfigureAwait(false) }
                                : hud;
                            subscriber.OnHud?.Invoke(_rootId, pushed);
                        }
                        catch (Exception)
                        {
                            // See RefreshAsync.
                        }
                    }
                }
                finally
                {
                    _hudProjecting.Release();
                }
            }
            catch (Exception)
            {
                // The next HUD turn change retries.
            }
        }

        private MetaSubscriber[] Snapshot()
        {
            lock (_gate)
                return [.. _subscribers];
        }
    }

    private sealed class TurnHook(DysonAgentTurn turn)
    {
        public DysonAgentTurn Turn { get; } = turn;
        public Throttle? Throttle { get; set; }
        public EventHandler? TextHandler { get; set; }
        public EventHandler<DysonToolCallStatusChangedEventArgs>? ToolHandler { get; set; }
    }

    /// <summary>One live session's push wiring, shared by every subscriber of that session.</summary>
    private sealed class SessionFeed
    {
        private readonly DysonRemoteSessionFacade _owner;
        private readonly DysonSessionRuntime _runtime;
        private readonly DysonAgentSession _session;
        private readonly object _gate = new();
        private readonly List<Subscriber> _subscribers = [];
        private readonly Dictionary<Guid, TurnHook> _hooks = [];
        // A root Meta transcript is projected (C26): hidden turns are never pushed.
        private readonly bool _metaRoot;
        private bool _closed;
        // C34 push rule state (guarded by _gate): question ids drawn inside a surface and the surface window start at the last push.
        private HashSet<Guid> _embedded = [];
        private int _firstSurface;

        public SessionFeed(DysonRemoteSessionFacade owner, DysonSessionRuntime runtime, DysonAgentSession session)
        {
            _owner = owner;
            _runtime = runtime;
            _session = session;
            _metaRoot = IsMetaRoot(session);
            if (_metaRoot)
            {
                var initial = DysonA2uiFeedProjection.Build(session.Turns.ToArray());
                _embedded = [.. initial.EmbeddedIds];
                _firstSurface = initial.FirstSurface;
            }

            session.TurnAdded += OnTurnAdded;
            session.TurnUpdated += OnTurnUpdated;
            runtime.Changed += OnRuntimeChanged;
            foreach (var turn in session.Turns.ToArray())
            {
                if (turn.CompletedUtc is null)
                    Hook(turn);
            }
        }

        public void Add(Subscriber subscriber)
        {
            lock (_gate)
                _subscribers.Add(subscriber);
        }

        public int Remove(Subscriber subscriber)
        {
            lock (_gate)
            {
                _subscribers.Remove(subscriber);
                return _subscribers.Count;
            }
        }

        public void Close()
        {
            TurnHook[] hooks;
            lock (_gate)
            {
                _closed = true;
                hooks = [.. _hooks.Values];
                _hooks.Clear();
            }

            _session.TurnAdded -= OnTurnAdded;
            _session.TurnUpdated -= OnTurnUpdated;
            _runtime.Changed -= OnRuntimeChanged;
            foreach (var hook in hooks)
                Detach(hook);
        }

        public void PushTurn(DysonAgentTurn turn)
        {
            if (_metaRoot && !IsRemoteVisible(turn))
                return;

            // Serialized: the projection is built from the live turn list and diffed against _embedded/_firstSurface, so a
            // concurrent push (stream throttle vs TurnUpdated vs hook) must not apply an older projection after a newer one.
            lock (_pushGate)
                PushTurnCore(turn);
        }

        private readonly object _pushGate = new();

        private void PushTurnCore(DysonAgentTurn turn)
        {

            // ponytail: the projection is O(turns) per push (one pass over the in-memory list, as the desktop does per render).
            var all = _metaRoot ? _session.Turns.ToArray() : null;
            var projection = all is null ? null : DysonA2uiFeedProjection.Build(all);
            PushOne(turn, projection);
            if (all is null || projection is null)
                return;

            // A surface change can flip other turns without a TurnUpdated of their own: a question turn gains or loses
            // its card (QuestionSlot added or the layout deleted) and the newest-50 window moves. Re-push those turns.
            var repush = new List<DysonAgentTurn>();
            // C34c: an embedded question's answer/card lives on the layout turn that slots it, so re-push that layout too.
            var slotted = turn.UserQuestion is { } own && projection.EmbeddedIds.Contains(own.Id) ? own.Id : (Guid?)null;
            lock (_gate)
            {
                var flipped = new HashSet<Guid>(_embedded);
                flipped.SymmetricExceptWith(projection.EmbeddedIds);
                var from = Math.Min(_firstSurface, projection.FirstSurface);
                var to = Math.Max(_firstSurface, projection.FirstSurface);
                for (var i = 0; i < all.Length; i++)
                {
                    var other = all[i];
                    if (other.Id == turn.Id)
                        continue;
                    if ((flipped.Count > 0 && other.UserQuestion is { } q && flipped.Contains(q.Id))
                        || (i >= from && i < to && DysonA2uiSurfaceWindow.HasLiveSurface(other))
                        || (slotted is { } sid && other.A2uiSurface is { } s && DysonA2uiSurfaces.QuestionSlotIds(s).Contains(sid)))
                    {
                        repush.Add(other);
                    }
                }

                _embedded = [.. projection.EmbeddedIds];
                _firstSurface = projection.FirstSurface;
            }

            foreach (var other in repush)
            {
                if (IsRemoteVisible(other))
                    PushOne(other, projection);
            }
        }

        private void PushOne(DysonAgentTurn turn, DysonA2uiFeedProjection? projection)
        {
            var dto = ToTurnDto(turn, _owner.ClientMessageIdFor, _metaRoot, projection);
            Subscriber[] subscribers;
            lock (_gate)
                subscribers = [.. _subscribers];

            foreach (var subscriber in subscribers)
            {
                try
                {
                    _owner.Deliver(subscriber, _session.PersistenceId, dto);
                }
                catch (Exception)
                {
                    // A broken subscriber must not break the session loop that raised the event.
                }
            }
        }

        private void PushStatus()
        {
            var id = _session.PersistenceId;
            var dto = new SessionStatusDto(
                _session.Status.ToString(),
                _runtime.IsBusy(id),
                _runtime.GetQueuedPromptCount(id));
            Subscriber[] subscribers;
            lock (_gate)
                subscribers = [.. _subscribers];

            foreach (var subscriber in subscribers)
            {
                try
                {
                    subscriber.OnStatus(id, dto);
                }
                catch (Exception)
                {
                    // See PushTurn.
                }
            }
        }

        private void OnTurnAdded(object? sender, DysonAgentTurn turn)
        {
            var hook = Hook(turn);
            hook?.Throttle?.Notify();
        }

        // Out-of-band changes (an answered question card, a surface edit, a desktop answer) reach the phone live.
        private void OnTurnUpdated(object? sender, DysonAgentTurn turn) => PushTurn(turn);

        private void OnRuntimeChanged(object? sender, DysonRuntimeChange change)
        {
            if (change.SessionId != _session.PersistenceId
                || change.Kind is not (DysonRuntimeChangeKind.Busy or DysonRuntimeChangeKind.Queue))
            {
                return;
            }

            PushStatus();

            // CompletedUtc can be stamped after the last text event; re-push finished turns still hooked.
            TurnHook[] hooks;
            lock (_gate)
                hooks = [.. _hooks.Values];
            foreach (var hook in hooks)
            {
                if (hook.Turn.CompletedUtc is not null)
                    hook.Throttle?.Notify();
            }
        }

        private TurnHook? Hook(DysonAgentTurn turn)
        {
            lock (_gate)
            {
                if (_closed)
                    return null;
                if (_hooks.TryGetValue(turn.Id, out var existing))
                    return existing;

                var hook = new TurnHook(turn);
                hook.Throttle = new Throttle(() => PushHooked(hook));
                hook.TextHandler = (_, _) => hook.Throttle.Notify();
                hook.ToolHandler = (_, _) => hook.Throttle.Notify();
                turn.AssistantTextChanged += hook.TextHandler;
                turn.ToolCallStatusChanged += hook.ToolHandler;
                _hooks[turn.Id] = hook;
                return hook;
            }
        }

        private void PushHooked(TurnHook hook)
        {
            PushTurn(hook.Turn);
            if (hook.Turn.CompletedUtc is null)
                return;

            lock (_gate)
                _hooks.Remove(hook.Turn.Id);
            Detach(hook);
        }

        private static void Detach(TurnHook hook)
        {
            if (hook.TextHandler is not null)
                hook.Turn.AssistantTextChanged -= hook.TextHandler;
            if (hook.ToolHandler is not null)
                hook.Turn.ToolCallStatusChanged -= hook.ToolHandler;
            hook.Throttle?.Dispose();
        }
    }
}

/// <summary>One page of <see cref="DysonRemoteSessionFacade.SelectWindow"/>.</summary>
public sealed record DysonConversationWindow(IReadOnlyList<DysonAgentTurn> Turns, bool HasMore);
