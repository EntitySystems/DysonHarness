using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

/// <summary>
/// Hub-facing reads and actions for remote devices (API v1). Singleton over the local-subject
/// <see cref="DysonSessionRuntime"/>. Repositories are Scoped, so each call opens a short
/// <see cref="IServiceScopeFactory"/> scope. Prompts go through
/// <see cref="DysonSessionRuntime.EnqueueAndDrainAsync"/>; live turns are pushed as full snapshots.
/// </summary>
public sealed class DysonRemoteSessionFacade
{
    public const int MaxPromptLength = 20_000;
    public const int MaxClientMessageIdLength = 64;
    public const int DefaultConversationLimit = 50;
    public const int MaxConversationLimit = 200;
    public const int PushIntervalMs = 250;
    public const int MetaPanelPushIntervalMs = 500;
    public const int MaxRememberedClientMessageIds = 1000;
    public const string UnknownTurnError = "unknown_turn";
    public const string OpenOnDesktopError = "Open this session on the desktop first.";
    public const string NotMetaSessionError = "not_meta_session";
    public const string UnknownPlanError = "unknown_plan";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DysonSessionRuntimeRegistry _registry;
    private readonly DysonMessageBus? _bus;

    // ponytail: in-memory echo map, lost on restart; clients also match by turnId from the SendPrompt result.
    private readonly ConcurrentDictionary<Guid, string> _clientMessageIds = new();
    private readonly ConcurrentQueue<Guid> _clientMessageIdOrder = new();

    private readonly object _feedGate = new();
    private readonly Dictionary<Guid, SessionFeed> _feeds = [];
    private readonly Dictionary<Guid, MetaPanelFeed> _metaFeeds = [];

    /// <param name="bus">Optional. Without it the Meta panel lists work and no live pushes are sent.</param>
    public DysonRemoteSessionFacade(
        IServiceScopeFactory scopeFactory,
        DysonSessionRuntimeRegistry registry,
        DysonMessageBus? bus = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _bus = bus;
    }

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
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<ConversationDto, string>.AsError(loaded.Error);

        var window = SelectWindow(loaded.Value.Session.Turns.ToArray(), beforeTurnId, sinceTurnId, limit);
        if (window.IsError)
            return Result<ConversationDto, string>.AsError(window.Error);

        var dtos = window.Value.Turns.Select(t => ToTurnDto(t, ClientMessageIdFor)).ToList();
        return Result<ConversationDto, string>.AsValue(new ConversationDto(dtos, window.Value.HasMore));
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

        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<SendPromptResultDto, string>.AsError(loaded.Error);

        var session = loaded.Value.Session;
        // Mirrors DysonUiHost.EnsureSessionWorktreeIfNeededAsync: the worktree fork needs the desktop host.
        if (session.Parent is null
            && string.Equals(session.Mode, DysonAgentModes.Work, StringComparison.OrdinalIgnoreCase)
            && session.WorktreeEnabled
            && string.IsNullOrWhiteSpace(session.WorktreeAbsolutePath))
        {
            return Result<SendPromptResultDto, string>.AsError(OpenOnDesktopError);
        }

        var echo = string.IsNullOrEmpty(clientMessageId) ? null : clientMessageId;
        var turn = DysonAgentSession.CreateNormalTurn(text!);
        if (echo is not null)
            RememberClientMessageId(turn.Id, echo);

        var queued = await QueueTurnAsync(loaded.Value, turn, cancellationToken).ConfigureAwait(false);
        if (queued.IsError)
            return Result<SendPromptResultDto, string>.AsError(queued.Error);

        return Result<SendPromptResultDto, string>.AsValue(new SendPromptResultDto(turn.Id, queued.Value, echo));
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

        var session = loaded.Value.Session;
        // The flow records the answer first; a phone dropping mid-call must not leave it answered but undelivered,
        // so nothing after this point observes the caller's token.
        var built = await DysonUserQuestionAnswerFlow
            .BuildAnswerTurnAsync(session, questionId, selected ?? [], customText, CancellationToken.None)
            .ConfigureAwait(false);
        if (built.IsError)
            return VoidResult<string>.AsError(built.Error);

        var queued = await QueueTurnAsync(loaded.Value, built.Value.Turn, CancellationToken.None).ConfigureAwait(false);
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

        // The card changed (answer stored); no turn event says so, so push the card turn.
        foreach (var turn in session.Turns.ToArray())
        {
            if (turn.UserQuestion?.Id == questionId)
            {
                PushTurnToFeed(sessionId, turn);
                break;
            }
        }

        return VoidResult<string>.Success;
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
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onTurn);
        ArgumentNullException.ThrowIfNull(onStatus);

        var loaded = await LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<IDisposable, string>.AsError(loaded.Error);

        var subscriber = new Subscriber(onTurn, onStatus);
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
    /// tree changes and full plan lists when the root's work directory plans change, each coalesced to one push per
    /// <see cref="MetaPanelPushIntervalMs"/>. Callbacks run on thread-pool threads and must not block. Ref-counted per
    /// Meta root; disposing the last lease unsubscribes from the bus.
    /// </summary>
    public async Task<Result<IDisposable, string>> SubscribeMetaPanelAsync(
        Guid sessionId,
        Action<Guid, MetaAgentsDto> onAgents,
        Action<Guid, IReadOnlyList<PlanDto>> onPlans,
        CancellationToken cancellationToken = default)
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

        var subscriber = new MetaSubscriber(onAgents, onPlans);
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

    public static VoidResult<string> ValidatePrompt(string? text, string? clientMessageId)
    {
        if (string.IsNullOrWhiteSpace(text))
            return VoidResult<string>.AsError("Prompt text is required.");
        if (text.Length > MaxPromptLength)
            return VoidResult<string>.AsError($"Prompt text cannot exceed {MaxPromptLength} characters.");
        if (clientMessageId is { Length: > MaxClientMessageIdLength })
            return VoidResult<string>.AsError($"clientMessageId cannot exceed {MaxClientMessageIdLength} characters.");
        return VoidResult<string>.Success;
    }

    /// <summary>Applies the conversation cursor rules to <paramref name="turns"/> (session order, oldest first).</summary>
    public static Result<DysonConversationWindow, string> SelectWindow(
        IReadOnlyList<DysonAgentTurn> turns,
        Guid? beforeTurnId,
        Guid? sinceTurnId,
        int limit)
    {
        ArgumentNullException.ThrowIfNull(turns);
        if (beforeTurnId is not null && sinceTurnId is not null)
            return Result<DysonConversationWindow, string>.AsError("Pass at most one of beforeTurnId and sinceTurnId.");

        limit = Math.Clamp(limit, 1, MaxConversationLimit);
        int start;
        int end;
        if (beforeTurnId is { } before)
        {
            var index = IndexOfTurn(turns, before);
            if (index < 0)
                return Result<DysonConversationWindow, string>.AsError(UnknownTurnError);
            end = index;
            start = Math.Max(0, end - limit);
        }
        else if (sinceTurnId is { } since)
        {
            var index = IndexOfTurn(turns, since);
            if (index < 0)
                return Result<DysonConversationWindow, string>.AsError(UnknownTurnError);
            start = index;
            end = Math.Min(turns.Count, start + limit);
        }
        else
        {
            end = turns.Count;
            start = Math.Max(0, end - limit);
        }

        var slice = new List<DysonAgentTurn>(end - start);
        for (var i = start; i < end; i++)
            slice.Add(turns[i]);

        var hasMore = sinceTurnId is not null ? end < turns.Count : start > 0;
        return Result<DysonConversationWindow, string>.AsValue(new DysonConversationWindow(slice, hasMore));
    }

    /// <summary>Pure turn mapping. <paramref name="clientMessageId"/> resolves the echoed id for a turn id.</summary>
    public static TurnDto ToTurnDto(DysonAgentTurn turn, Func<Guid, string?>? clientMessageId = null)
    {
        ArgumentNullException.ThrowIfNull(turn);

        QuestionDto? question = null;
        if (turn.UserQuestion is { } q)
        {
            var answer = q.Answer is { } a
                ? new QuestionAnswerDto(a.SelectedChoices, a.CustomText, AsUtc(a.AnsweredUtc))
                : null;
            question = new QuestionDto(q.Id, q.Question, q.Choices, q.MultiSelect, q.AllowCustomAnswer, answer);
        }

        return new TurnDto(
            turn.Id,
            turn.Kind.ToString(),
            turn.Instruction,
            turn.AssistantText ?? turn.StreamingPreview,
            turn.AgentTitle,
            AsUtc(turn.StartedUtc),
            turn.CompletedUtc is { } done ? AsUtc(done) : null,
            turn.ToolCalls.Count,
            clientMessageId?.Invoke(turn.Id),
            question);
    }

    // ---- Internals -------------------------------------------------------------------------

    private sealed record Loaded(DysonSessionRuntime Runtime, DysonAgentSession Session);

    private static bool IsNotFound(string error) => error.Contains("not found", StringComparison.OrdinalIgnoreCase);

    private static PlanDto ToPlanDto(DysonPlan p) => new(
        p.Id,
        p.Title,
        p.Status.ToString(),
        AsUtc(p.UpdatedUtc),
        p.ArchivedUtc is { } archived ? AsUtc(archived) : null,
        p.BuildAgentId);

    private static async Task<MetaAgentsDto> ProjectAgentsAsync(DysonAgentSession root, CancellationToken cancellationToken)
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

    private void PushTurnToFeed(Guid sessionId, DysonAgentTurn turn)
    {
        SessionFeed? feed;
        lock (_feedGate)
            _feeds.TryGetValue(sessionId, out feed);
        feed?.PushTurn(turn);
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

    private sealed record Subscriber(Action<Guid, TurnDto> OnTurn, Action<Guid, SessionStatusDto> OnStatus);

    private sealed record MetaSubscriber(
        Action<Guid, MetaAgentsDto> OnAgents,
        Action<Guid, IReadOnlyList<PlanDto>> OnPlans);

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
        private readonly Throttle _agentsThrottle;
        private readonly Throttle _plansThrottle;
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
        }

        /// <summary>Handlers only call <see cref="Throttle.Notify"/>: they run on the publisher thread.</summary>
        public VoidResult<string> Start(DysonMessageBus bus)
        {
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
            foreach (var subscription in _subscriptions)
                subscription.Dispose();
            _subscriptions.Clear();
            _agentsThrottle.Dispose();
            _plansThrottle.Dispose();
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
        private bool _closed;

        public SessionFeed(DysonRemoteSessionFacade owner, DysonSessionRuntime runtime, DysonAgentSession session)
        {
            _owner = owner;
            _runtime = runtime;
            _session = session;
            session.TurnAdded += OnTurnAdded;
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
            _runtime.Changed -= OnRuntimeChanged;
            foreach (var hook in hooks)
                Detach(hook);
        }

        public void PushTurn(DysonAgentTurn turn)
        {
            var dto = ToTurnDto(turn, _owner.ClientMessageIdFor);
            Subscriber[] subscribers;
            lock (_gate)
                subscribers = [.. _subscribers];

            foreach (var subscriber in subscribers)
            {
                try
                {
                    subscriber.OnTurn(_session.PersistenceId, dto);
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
