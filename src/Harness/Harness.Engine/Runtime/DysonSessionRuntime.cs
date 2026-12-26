using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace DysonHarness;

/// <summary>
/// Subject-scoped live session graph owner. Registered scoped and retained by
/// <see cref="DysonSessionRuntimeRegistry"/>, not by a circuit.
/// Owns factory session leases, PersistenceId registration, parent-id tracking,
/// durable turn/log/tool persistence, per-session prompt execution (single-flight
/// gate + runtime-owned CTS), and per-session FIFO prompt queues (already-built
/// <see cref="DysonAgentTurn"/> plus an optional file-path snapshot). Queue storage
/// is not drained or executed here. Auto-turns and task-lifecycle evaluation stay
/// on the host.
/// </summary>
public sealed partial class DysonSessionRuntime : IAsyncDisposable
{
    private readonly IDysonSessionRepository _sessions;
    private readonly IDysonAgentSessionRuntimeFactory _sessionFactory;
    private readonly ConcurrentDictionary<Guid, DysonAgentSession> _sessionsById = new();
    private readonly ConcurrentDictionary<Guid, Guid> _parentSessionIdByChild = new();
    private readonly ConcurrentDictionary<DysonAgentSession, byte> _hookedSessions = new();
    private readonly ConcurrentDictionary<DysonAgentSession, IDisposable> _sessionEventTokens = new();
    private readonly DysonSessionEventPublisher? _sessionEvents;
    private readonly DysonMessageBus? _bus;
    private readonly IDisposable? _slugContextSubscription;
    private readonly DysonWorkDirectoryFocus? _focus;
    private readonly DysonVoiceMode? _voice;
    private readonly DysonVersionControlRegistry? _versionControl;
    private readonly IDysonWorkDirectoryRepository? _workDirectories;
    private readonly ConcurrentDictionary<Guid, DysonAgentSessionRuntimeLease> _leasesById = new();
    private readonly ConcurrentDictionary<Guid, EventHandler<DysonToolCallStatusChangedEventArgs>> _toolHandlers = new();
    private readonly ConcurrentDictionary<Guid, byte> _busySessions = new();
    // ponytail: one lock for all session queues; split per session if enqueue becomes hot.
    private readonly object _promptQueueGate = new();
    private readonly Dictionary<Guid, Queue<DysonQueuedPrompt>> _promptQueues = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _promptGates = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, Guid> _livePromptCts = new();
    // Gate holders only. Gate-waiters stay in _livePromptCts and are not cancelled by InterruptWithPrompt.
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _runningPromptCts = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _supersededPromptCts = new();

    /// <summary>
    /// Returned when a running prompt is cancelled by <see cref="InterruptWithPrompt"/>.
    /// A plain <see cref="CancelPrompt"/> still returns the run's own cancel result.
    /// </summary>
    public const string PromptSupersededError = "Prompt was interrupted by a newer voice message.";

    /// <summary>
    /// Returned when <see cref="ExecutePromptAsync"/> refuses to start because the session already
    /// has a background run (child <c>KickOffChildPrompt</c> / parent inject). The caller requeues
    /// the turn; it is not a failure to surface.
    /// </summary>
    public const string PromptDeferredError = "Prompt deferred: a background run is active on this session.";

    /// <summary><see cref="EnqueuePrompt"/> refused an automatic turn: the session's report was accepted.</summary>
    public const string ReportAcceptedDroppedError = "Turn dropped: the session already submitted its report.";
    private readonly ConcurrentDictionary<int, Task> _persistTasks = new();
    private readonly ConcurrentDictionary<int, Task> _executionTasks = new();
    private readonly SemaphoreSlim _graphGate = new(1, 1);
    private readonly SemaphoreSlim _persistGate = new(1, 1);
    private readonly SemaphoreSlim _lifetimeGate = new(1, 1);
    private readonly string _subjectId;
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private bool _recoveryCompleted;
    private int _persistSeq;
    private int _executionSeq;
    private long _changeVersion;
    private int _disposed;


    public DysonSessionRuntime(
        IDysonSubjectContext subjectContext,
        IDysonSessionRepository sessions,
        IDysonAgentSessionRuntimeFactory sessionFactory,
        DysonSessionEventPublisher? sessionEvents = null,
        DysonWorkDirectoryFocus? focus = null,
        DysonVoiceMode? voice = null,
        DysonMessageBus? bus = null,
        DysonVersionControlRegistry? versionControl = null,
        IDysonWorkDirectoryRepository? workDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(subjectContext);
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _sessionEvents = sessionEvents;
        _focus = focus;
        _voice = voice;
        _bus = bus;
        _versionControl = versionControl;
        _workDirectories = workDirectories;
        if (bus is not null)
        {
            var sub = bus.Subscribe<DysonSlugDefaultMaxTargetContextChangedEvent>(
                DysonBusScopes.Wildcard,
                OnSlugDefaultMaxTargetContextChanged);
            if (sub.IsSuccess)
                _slugContextSubscription = sub.Value;
        }

        var normalized = DysonSessionRuntimeRegistry.NormalizeSubjectId(subjectContext.SubjectId);
        if (normalized.IsError)
            throw new ArgumentException(normalized.Error, nameof(subjectContext));

        _subjectId = normalized.Value;
    }

    /// <summary>
    /// Subject captured at construction. Never re-reads <see cref="IDysonSubjectContext"/>,
    /// so a later rebound scoped context cannot change this runtime's identity.
    /// </summary>
    public string SubjectId => _subjectId;

    /// <summary>Subject work-directory focus from the retained scope. Null when the host did not supply one.</summary>
    public DysonWorkDirectoryFocus? Focus => _focus;

    /// <summary>Subject voice service from the retained scope. Null off Windows.</summary>
    public DysonVoiceMode? Voice => _voice;

    /// <summary>
    /// A slug default context was saved. Copy it onto live sessions of that slug and their provider.
    /// Does not cancel, change status, switch models, or publish a limit event.
    /// </summary>
    private void OnSlugDefaultMaxTargetContextChanged(DysonSlugDefaultMaxTargetContextChangedEvent evt)
    {
        if (_disposed != 0 || evt.SlugId == Guid.Empty)
            return;

        foreach (var session in SnapshotLiveSessions())
        {
            if (session.SelectedProvider is OpenAiCompatibleAgentProvider selected
                && selected.SlugId == evt.SlugId)
            {
                selected.SetDefaultMaxTargetContextTokens(evt.MaxTargetContextTokens);
                session.SlugDefaultMaxTargetContextTokens = evt.MaxTargetContextTokens;
                continue;
            }

            if (session.Provider is OpenAiCompatibleAgentProvider applied
                && applied.SlugId == evt.SlugId)
            {
                applied.SetDefaultMaxTargetContextTokens(evt.MaxTargetContextTokens);
                session.SlugDefaultMaxTargetContextTokens = evt.MaxTargetContextTokens;
            }
        }
    }

    /// <summary>
    /// Copy of the live session map. <see cref="ConcurrentDictionary{TKey,TValue}"/> is the only guard.
    /// </summary>
    public IReadOnlyList<DysonAgentSession> SnapshotLiveSessions()
    {
        if (_disposed != 0)
            return [];

        return _sessionsById.Values.ToArray();
    }

    /// <summary>Current runtime-level error, if any. Circuit-local UI errors stay on the facade.</summary>
    public string? LastError { get; private set; }

    /// <summary>Process-restart recovery result from the first retained-scope attach, if it ran successfully.</summary>
    public DysonSessionRecoveryReport? LastRecoveryReport { get; private set; }

    public event EventHandler<DysonRuntimeChange>? Changed;

    /// <summary>
    /// Repairs durable unfinished work once for this retained subject runtime. It never replays
    /// a model/tool call; registry creation invokes it before exposing the runtime to a circuit.
    /// </summary>
    public async Task<Result<DysonSessionRecoveryReport, string>> EnsureRecoveredAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_disposed != 0)
            return Result<DysonSessionRecoveryReport, string>.AsError("Session runtime has been disposed.");

        await _recoveryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed != 0)
                return Result<DysonSessionRecoveryReport, string>.AsError("Session runtime has been disposed.");

            if (_recoveryCompleted && LastRecoveryReport is { } completed)
                return Result<DysonSessionRecoveryReport, string>.AsValue(completed);

            var recovered = await new DysonSessionRecoveryService(_sessions)
                .RecoverAsync(cancellationToken)
                .ConfigureAwait(false);
            if (recovered.IsError)
                return Result<DysonSessionRecoveryReport, string>.AsError(recovered.Error);

            LastRecoveryReport = recovered.Value;
            _recoveryCompleted = true;
            RaiseChanged(DysonRuntimeChangeKind.Recovery);
            return Result<DysonSessionRecoveryReport, string>.AsValue(recovered.Value);
        }
        finally
        {
            _recoveryGate.Release();
        }
    }

    /// <summary>In-memory live session lookup. Does not cold-load from persistence.</summary>
    public bool TryGetSession(Guid sessionId, [NotNullWhen(true)] out DysonAgentSession? session)
    {
        session = null;
        if (_disposed != 0 || sessionId == Guid.Empty)
            return false;

        if (_sessionsById.TryGetValue(sessionId, out session))
            return true;

        foreach (var candidate in _hookedSessions.Keys)
        {
            if (candidate.PersistenceId != sessionId)
                continue;

            EnsureSessionMapped(candidate);
            session = candidate;
            return true;
        }

        return false;
    }

    /// <summary>In-memory live session lookup. Does not cold-load from persistence.</summary>
    public Task<Result<DysonAgentSession, string>> GetSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed != 0)
            return Task.FromResult(Result<DysonAgentSession, string>.AsError("Session runtime has been disposed."));

        if (sessionId == Guid.Empty)
            return Task.FromResult(Result<DysonAgentSession, string>.AsError("Session id is required."));

        if (TryGetSession(sessionId, out var session))
            return Task.FromResult(Result<DysonAgentSession, string>.AsValue(session));

        return Task.FromResult(Result<DysonAgentSession, string>.AsError("Session was not found."));
    }

    public bool TryGetParentSessionId(Guid sessionId, out Guid parentSessionId)
    {
        parentSessionId = Guid.Empty;
        if (_disposed != 0 || sessionId == Guid.Empty)
            return false;

        if (!_parentSessionIdByChild.TryGetValue(sessionId, out var parent) || parent == Guid.Empty)
            return false;

        parentSessionId = parent;
        return true;
    }

    public bool IsBusy(Guid sessionId) =>
        _disposed == 0 && sessionId != Guid.Empty && _busySessions.ContainsKey(sessionId);

    /// <summary>
    /// True when this session has a live prompt CTS, including the gate-wait window
    /// before <see cref="IsBusy(Guid)"/> is set. Not folded into busy.
    /// </summary>
    public bool HasLivePrompt(Guid sessionId)
    {
        if (_disposed != 0 || sessionId == Guid.Empty)
            return false;

        foreach (var kv in _livePromptCts)
        {
            if (kv.Value == sessionId)
                return true;
        }

        return false;
    }

    public int GetQueuedPromptCount(Guid sessionId)
    {
        if (_disposed != 0 || sessionId == Guid.Empty)
            return 0;

        lock (_promptQueueGate)
        {
            return _promptQueues.TryGetValue(sessionId, out var queue) ? queue.Count : 0;
        }
    }

    /// <summary>
    /// Enqueues an already-built turn for a registered, persisted session. Copies
    /// <paramref name="filePaths"/> into an immutable snapshot. Does not execute the prompt.
    /// <paramref name="atHead"/> puts it first (a deferred turn going back where it was), order of the rest kept.
    /// </summary>
    public Result<DysonQueuedPrompt, string> EnqueuePrompt(
        Guid sessionId,
        DysonAgentTurn turn,
        IReadOnlyList<string>? filePaths = null,
        bool atHead = false)
    {
        ArgumentNullException.ThrowIfNull(turn);

        if (_disposed != 0)
            return Result<DysonQueuedPrompt, string>.AsError("Session runtime has been disposed.");

        if (sessionId == Guid.Empty)
            return Result<DysonQueuedPrompt, string>.AsError("Session id is required.");

        if (!_sessionsById.TryGetValue(sessionId, out var session) || session.PersistenceId == Guid.Empty)
            return Result<DysonQueuedPrompt, string>.AsError("Session is not registered with this runtime.");

        if (!turn.AllowEnqueue)
            return Result<DysonQueuedPrompt, string>.AsError("TaskEndReflect cannot be enqueued.");

        // A reported child takes no automatic turn until a deliberate reopen (plan 552).
        if (!session.ShouldRunAutomaticTurn(turn))
        {
            session.AppendLog($"report accepted: dropped late {turn.Kind} turn");
            return Result<DysonQueuedPrompt, string>.AsError(ReportAcceptedDroppedError);
        }

        var entry = new DysonQueuedPrompt
        {
            SessionId = sessionId,
            Turn = turn,
            FilePaths = CopyFilePaths(filePaths),
        };

        lock (_promptQueueGate)
        {
            if (_disposed != 0)
                return Result<DysonQueuedPrompt, string>.AsError("Session runtime has been disposed.");

            if (!_sessionsById.ContainsKey(sessionId))
                return Result<DysonQueuedPrompt, string>.AsError("Session is not registered with this runtime.");

            if (!_promptQueues.TryGetValue(sessionId, out var queue))
            {
                queue = new Queue<DysonQueuedPrompt>();
                _promptQueues[sessionId] = queue;
            }

            if (atHead)
            {
                var rebuilt = new Queue<DysonQueuedPrompt>();
                rebuilt.Enqueue(entry);
                while (queue.TryDequeue(out var queued))
                    rebuilt.Enqueue(queued);
                _promptQueues[sessionId] = rebuilt;
            }
            else
            {
                queue.Enqueue(entry);
            }
        }

        RaiseChanged(DysonRuntimeChangeKind.Queue, sessionId);
        return Result<DysonQueuedPrompt, string>.AsValue(entry);
    }

    /// <summary>
    /// Enqueues <paramref name="turn"/> and drains the queue through the same route the voice sidecar uses:
    /// <see cref="MetaPromptDrainHook"/> when a host set it and accepts, else the runtime drain. For headless
    /// callers (remote access). The session must be live; load a cold one with <see cref="LoadSessionAsync"/> first.
    /// Returns once the queue is drained, so a long turn blocks the caller; queued turns return at once while
    /// another drain runs. <paramref name="onQueued"/> runs right after a successful enqueue (before the drain),
    /// so a caller that must not wait for the turn can still learn the turn was accepted.
    /// </summary>
    public async Task<VoidResult<string>> EnqueueAndDrainAsync(
        Guid sessionId,
        DysonAgentTurn turn,
        CancellationToken cancellationToken = default,
        Action? onQueued = null)
    {
        ArgumentNullException.ThrowIfNull(turn);

        var queued = EnqueuePrompt(sessionId, turn);
        if (queued.IsError)
            return VoidResult<string>.AsError(queued.Error);
        onQueued?.Invoke();

        if (!TryGetSession(sessionId, out var session))
            return VoidResult<string>.AsError("Session is not registered with this runtime.");

        return await DrainRoutedAsync(session, toSidecar: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read-only FIFO snapshot (order kept) for display projections.</summary>
    public IReadOnlyList<DysonQueuedPrompt> GetQueuedPrompts(Guid sessionId)
    {
        if (_disposed != 0 || sessionId == Guid.Empty)
            return [];

        lock (_promptQueueGate)
            return _promptQueues.TryGetValue(sessionId, out var queue) ? [.. queue] : [];
    }

    public bool TryPeekPrompt(Guid sessionId, [NotNullWhen(true)] out DysonQueuedPrompt? prompt)
    {
        prompt = null;
        if (_disposed != 0 || sessionId == Guid.Empty)
            return false;

        lock (_promptQueueGate)
        {
            if (!_promptQueues.TryGetValue(sessionId, out var queue) || queue.Count == 0)
                return false;

            return queue.TryPeek(out prompt) && prompt is not null;
        }
    }

    public bool TryDequeuePrompt(Guid sessionId, [NotNullWhen(true)] out DysonQueuedPrompt? prompt)
    {
        prompt = null;
        if (_disposed != 0 || sessionId == Guid.Empty)
            return false;

        lock (_promptQueueGate)
        {
            if (!_promptQueues.TryGetValue(sessionId, out var queue) || !queue.TryDequeue(out prompt))
                return false;

            if (queue.Count == 0)
                _promptQueues.Remove(sessionId);
        }

        RaiseChanged(DysonRuntimeChangeKind.Queue, sessionId);
        return prompt is not null;
    }

    /// <summary>
    /// Drops every queued prompt for <paramref name="sessionId"/>. Succeeds when the
    /// queue is already empty or the session is gone. Does not cancel in-flight execution.
    /// </summary>
    public VoidResult<string> DiscardQueuedPrompts(Guid sessionId)
    {
        if (_disposed != 0)
            return VoidResult<string>.AsError("Session runtime has been disposed.");

        if (sessionId == Guid.Empty)
            return VoidResult<string>.AsError("Session id is required.");

        if (!ClearPromptQueue(sessionId))
            return VoidResult<string>.Success;

        RaiseChanged(DysonRuntimeChangeKind.Queue, sessionId);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Runs <paramref name="run"/> under the per-session single-flight gate. The runtime
    /// owns a linked CTS (caller token + <see cref="CancelPrompt"/> / dispose) so a circuit
    /// token is not required for cancellation. Successful runs persist every unfinished turn.
    /// Does not enqueue, drain, or evaluate task lifecycle.
    /// </summary>
    public async Task<VoidResult<string>> ExecutePromptAsync(
        DysonAgentSession session,
        Func<DysonAgentSession, CancellationToken, Task<VoidResult<string>>> run,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(run);

        await _lifetimeGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        Task<VoidResult<string>> execution;
        try
        {
            if (_disposed != 0)
                return VoidResult<string>.AsError("Session runtime has been disposed.");

            if (session.PersistenceId == Guid.Empty)
                return VoidResult<string>.AsError("Session is not persisted.");

            EnsureSessionMapped(session);
            if (!_sessionsById.TryGetValue(session.PersistenceId, out var live)
                || !ReferenceEquals(live, session))
            {
                return VoidResult<string>.AsError("Session is not registered with this runtime.");
            }

            execution = ExecutePromptCoreAsync(session, run, cancellationToken);
            TrackExecution(execution);
        }
        finally
        {
            _lifetimeGate.Release();
        }

        return await execution.ConfigureAwait(false);
    }

    /// <summary>Cancels every in-flight / waiting prompt CTS for <paramref name="sessionId"/>.</summary>
    public VoidResult<string> CancelPrompt(Guid sessionId)
    {
        if (_disposed != 0)
            return VoidResult<string>.AsError("Session runtime has been disposed.");

        if (sessionId == Guid.Empty)
            return VoidResult<string>.AsError("Session id is required.");

        CancelPromptTokens(sessionId);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Inserts <paramref name="turn"/> at the head of the session queue (existing order kept)
    /// and cancels only the prompt that holds the gate, unless a summary is in flight.
    /// Gate-waiters are not cancelled. No grace wait.
    /// </summary>
    public Result<DysonQueuedPrompt, string> InterruptWithPrompt(Guid sessionId, DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);

        if (_disposed != 0)
            return Result<DysonQueuedPrompt, string>.AsError("Session runtime has been disposed.");

        if (sessionId == Guid.Empty)
            return Result<DysonQueuedPrompt, string>.AsError("Session id is required.");

        if (!_sessionsById.TryGetValue(sessionId, out var session) || session.PersistenceId == Guid.Empty)
            return Result<DysonQueuedPrompt, string>.AsError("Session is not registered with this runtime.");

        if (!turn.AllowEnqueue)
            return Result<DysonQueuedPrompt, string>.AsError("TaskEndReflect cannot be enqueued.");

        var entry = new DysonQueuedPrompt
        {
            SessionId = sessionId,
            Turn = turn,
        };

        lock (_promptQueueGate)
        {
            if (_disposed != 0)
                return Result<DysonQueuedPrompt, string>.AsError("Session runtime has been disposed.");

            if (!_sessionsById.TryGetValue(sessionId, out session))
                return Result<DysonQueuedPrompt, string>.AsError("Session is not registered with this runtime.");

            var rebuilt = new Queue<DysonQueuedPrompt>();
            rebuilt.Enqueue(entry);
            if (_promptQueues.TryGetValue(sessionId, out var existing))
            {
                while (existing.TryDequeue(out var queued))
                    rebuilt.Enqueue(queued);
            }

            _promptQueues[sessionId] = rebuilt;
        }

        RaiseChanged(DysonRuntimeChangeKind.Queue, sessionId);

        if (!session.HasAnySummarizingTurn && !session.IsSummaryInFlight
            && _runningPromptCts.TryGetValue(sessionId, out var running))
        {
            _supersededPromptCts.TryAdd(running, 0);
            try
            {
                running.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        return Result<DysonQueuedPrompt, string>.AsValue(entry);
    }

    /// <summary>
    /// Removes one queued entry by id under the queue gate. False when it is already gone.
    /// </summary>
    public bool TryRemovePrompt(Guid sessionId, Guid queuedId)
    {
        if (_disposed != 0 || sessionId == Guid.Empty || queuedId == Guid.Empty)
            return false;

        var removed = false;
        lock (_promptQueueGate)
        {
            if (!_promptQueues.TryGetValue(sessionId, out var queue))
                return false;

            var kept = new Queue<DysonQueuedPrompt>();
            while (queue.TryDequeue(out var entry))
            {
                if (!removed && entry.Id == queuedId)
                {
                    removed = true;
                    continue;
                }

                kept.Enqueue(entry);
            }

            if (kept.Count == 0)
                _promptQueues.Remove(sessionId);
            else
                _promptQueues[sessionId] = kept;
        }

        if (removed)
            RaiseChanged(DysonRuntimeChangeKind.Queue, sessionId);

        return removed;
    }

    public async Task<Result<DysonAgentSession, string>> CreateRootAsync(
        DysonAgentSessionRuntimeCreateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed != 0)
            return Result<DysonAgentSession, string>.AsError("Session runtime has been disposed.");

        if (string.IsNullOrWhiteSpace(request.AgentMode))
            return FailSession("Agent mode is required.");

        await _graphGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed != 0)
                return Result<DysonAgentSession, string>.AsError("Session runtime has been disposed.");

            var created = await _sessionFactory.CreateRootAsync(request, cancellationToken)
                .ConfigureAwait(false);
            if (created.IsError)
                return FailSession(created.Error);

            var adopted = await AdoptFactoryLeaseAsync(created.Value, parentSessionId: null, cancellationToken)
                .ConfigureAwait(false);
            if (adopted.IsSuccess)
                AttachSharedVoice(adopted.Value);
            return adopted;
        }
        finally
        {
            _graphGate.Release();
        }
    }

    /// <summary>
    /// Registers <paramref name="session"/> as the live instance for its persistence id
    /// when none is mapped. Returns the already-mapped instance otherwise (same reference
    /// or a different object). Does not construct or load a second session.
    /// </summary>
    public Result<DysonAgentSession, string> AdoptLiveSession(DysonAgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (_disposed != 0)
            return Result<DysonAgentSession, string>.AsError("Session runtime has been disposed.");

        if (session.PersistenceId == Guid.Empty)
            return FailSession("Session is not persisted.");

        var id = session.PersistenceId;
        if (_sessionsById.TryGetValue(id, out var mapped))
        {
            AttachSharedVoice(mapped);
            return Result<DysonAgentSession, string>.AsValue(mapped);
        }

        // ponytail: TryAdd so a racing adopt cannot replace the mapped graph. No merge.
        if (!_sessionsById.TryAdd(id, session))
        {
            if (_sessionsById.TryGetValue(id, out mapped))
            {
                AttachSharedVoice(mapped);
                return Result<DysonAgentSession, string>.AsValue(mapped);
            }

            return FailSession("Session is already registered.");
        }

        EnsureRegistered(session);
        AttachSharedVoice(session);
        ClearLastError();
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, id);
        return Result<DysonAgentSession, string>.AsValue(session);
    }

    public async Task<Result<DysonAgentSession, string>> LoadSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed != 0)
            return Result<DysonAgentSession, string>.AsError("Session runtime has been disposed.");

        if (sessionId == Guid.Empty)
            return FailSession("Session id is required.");

        if (_sessionsById.TryGetValue(sessionId, out var live))
        {
            AttachSharedVoice(live);
            return Result<DysonAgentSession, string>.AsValue(live);
        }

        await _graphGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed != 0)
                return Result<DysonAgentSession, string>.AsError("Session runtime has been disposed.");

            if (_sessionsById.TryGetValue(sessionId, out live))
            {
                AttachSharedVoice(live);
                return Result<DysonAgentSession, string>.AsValue(live);
            }

            var loaded = await _sessionFactory.LoadAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (loaded.IsError)
                return FailSession(loaded.Error);

            Guid? parentId = null;
            var full = await _sessions.GetFullSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (full.IsSuccess)
                parentId = full.Value.Session.ParentSessionId;

            var adopted = await AdoptFactoryLeaseAsync(loaded.Value, parentId, cancellationToken)
                .ConfigureAwait(false);
            if (adopted.IsError)
                return adopted;

            AttachSharedVoice(adopted.Value);
            var hydrated = await adopted.Value
                .HydratePersistedChildrenAsync(
                    LoadChildUnderGraphGateAsync,
                    child =>
                    {
                        RememberParentId(child, child.Parent?.PersistenceId);
                        EnsureRegistered(child);
                    },
                    // The runtime does not consume InterruptEnqueued; recovery already logged the parent report.
                    // A UI host that hydrates the same tree afterwards runs the (idempotent) watch.
                    runReportWatch: false,
                    cancellationToken)
                .ConfigureAwait(false);
            if (hydrated.IsError)
                ReportError(hydrated.Error);
            return adopted;
        }
        finally
        {
            _graphGate.Release();
        }
    }

    public async Task<VoidResult<string>> DeleteSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_disposed != 0)
            return VoidResult<string>.AsError("Session runtime has been disposed.");

        if (sessionId == Guid.Empty)
            return FailVoid("Session id is required.");

        await FlushPersistenceAsync().ConfigureAwait(false);
        await _graphGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed != 0)
                return VoidResult<string>.AsError("Session runtime has been disposed.");

            if (await IsMetaAgentSessionAsync(sessionId, cancellationToken).ConfigureAwait(false))
                return FailVoid(DysonSessionPolicy.CannotDeleteMessage);

            await UnregisterSessionTreeAsync(sessionId).ConfigureAwait(false);

            var deleted = await _sessions.DeleteSessionAsync(sessionId, cancellationToken)
                .ConfigureAwait(false);
            if (deleted.IsError)
                return FailVoid(deleted.Error);

            ClearLastError();
            RaiseChanged(DysonRuntimeChangeKind.SessionGraph, sessionId);
            return VoidResult<string>.Success;
        }
        finally
        {
            _graphGate.Release();
        }
    }

    /// <summary>
    /// Unmaps <paramref name="sessionId"/> and its mapped descendants and disposes their leases,
    /// without touching the database (provider-kind conversion reloads the same id afterwards).
    /// Cancels their prompt tokens and clears their queues, so callers must only release idle sessions.
    /// </summary>
    public async Task ReleaseSessionTreeAsync(Guid sessionId)
    {
        if (_disposed != 0 || sessionId == Guid.Empty)
            return;

        await FlushPersistenceAsync().ConfigureAwait(false);
        await _graphGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await UnregisterSessionTreeAsync(sessionId).ConfigureAwait(false);
            RaiseChanged(DysonRuntimeChangeKind.SessionGraph, sessionId);
        }
        finally
        {
            _graphGate.Release();
        }
    }

    /// <summary>
    /// Before a work-directory delete: stops the live Meta Agent trees on
    /// <paramref name="workDirectoryId"/> (subagents stopped, prompts cancelled, queues cleared),
    /// waits up to <paramref name="stopTimeout"/> (default 10 s) for them to go idle, then flushes
    /// persistence and unregisters the trees. Fails without unregistering when they will not stop.
    /// </summary>
    public async Task<VoidResult<string>> ReleaseWorkDirectoryMetaTreesAsync(
        Guid workDirectoryId,
        TimeSpan? stopTimeout = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed != 0)
            return VoidResult<string>.AsError("Session runtime has been disposed.");

        var roots = await _sessions.ListSessionsAsync(workDirectoryId, rootsOnly: true, cancellationToken)
            .ConfigureAwait(false);
        if (roots.IsError)
            return VoidResult<string>.AsError(roots.Error);

        var metaRootIds = roots.Value
            .Where(s => s.ParentSessionId is null && DysonSessionPolicy.IsMetaAgent(s.AgentMode))
            .Select(s => s.Id)
            .ToList();
        if (metaRootIds.Count == 0)
            return VoidResult<string>.Success;

        const string reason = "Work directory deleted.";
        var liveTrees = new List<DysonAgentSession>();
        foreach (var rootId in metaRootIds)
        {
            if (TryGetSession(rootId, out var root))
            {
                liveTrees.Add(root);
                root.ClearPendingTurns();
                await StopLiveChildrenAsync(root, reason, cancellationToken).ConfigureAwait(false);
            }

            foreach (var id in CollectMappedDescendantIds(rootId))
            {
                if (ClearPromptQueue(id))
                    RaiseChanged(DysonRuntimeChangeKind.Queue, id);
                CancelPromptTokens(id);
            }
        }

        var deadline = DateTime.UtcNow + (stopTimeout ?? TimeSpan.FromSeconds(10));
        while (metaRootIds.Any(IsTreeRunning) || liveTrees.Any(HasRunningChild))
        {
            if (DateTime.UtcNow >= deadline)
            {
                return FailVoid(
                    "Could not stop the running agents for this work directory; nothing was deleted.");
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        await FlushPersistenceAsync().ConfigureAwait(false);
        await _graphGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var rootId in metaRootIds)
            {
                await UnregisterSessionTreeAsync(rootId).ConfigureAwait(false);
                RaiseChanged(DysonRuntimeChangeKind.SessionGraph, rootId);
            }
        }
        finally
        {
            _graphGate.Release();
        }

        return VoidResult<string>.Success;

        bool IsTreeRunning(Guid rootId) =>
            CollectMappedDescendantIds(rootId).Any(id => IsBusy(id) || HasLivePrompt(id));

        static bool HasRunningChild(DysonAgentSession session) =>
            session.SubSessions.Any(c => c.HasActiveBackgroundRun || HasRunningChild(c));
    }

    private static async Task StopLiveChildrenAsync(
        DysonAgentSession session,
        string reason,
        CancellationToken cancellationToken)
    {
        foreach (var child in session.SubSessions.ToList())
        {
            if (child.Id > 0 && (!child.IsTerminal || child.HasActiveBackgroundRun))
            {
                await session.StopSubagentAsync(child.Id, reason, recursive: false, cancellationToken).ConfigureAwait(false);
            }

            await StopLiveChildrenAsync(child, reason, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Loaded live mode, else the persisted row. Missing rows are not Meta Agent
    /// (delete then returns not-found).
    /// </summary>
    private async Task<bool> IsMetaAgentSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (TryGetSession(sessionId, out var live))
            return DysonSessionPolicy.IsMetaAgent(live.Mode);

        var full = await _sessions.GetFullSessionAsync(sessionId, cancellationToken)
            .ConfigureAwait(false);
        return full.IsSuccess && DysonSessionPolicy.IsMetaAgent(full.Value.Session.AgentMode);
    }

    public void ReportError(string message)
    {
        if (_disposed != 0)
            return;

        LastError = string.IsNullOrWhiteSpace(message) ? "Unexpected error." : message.Trim();
        RaiseChanged(DysonRuntimeChangeKind.Error);
    }

    public void ClearLastError()
    {
        if (_disposed != 0 || LastError is null)
            return;

        LastError = null;
        RaiseChanged(DysonRuntimeChangeKind.Error);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetimeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            CancelAllPromptTokens();
            DisposeVoiceSidecarSubscriptions();
            DisposePipelineRelay();
            _slugContextSubscription?.Dispose();
        }
        finally
        {
            _lifetimeGate.Release();
        }

        if (_voice is not null)
        {
            try
            {
                await _voice.StopAsync(DysonVoiceStopReason.AppExit).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // App exit still disposes sessions if the mic driver throws.
            }
        }

        await FlushExecutionAsync().ConfigureAwait(false);
        await FlushPersistenceAsync().ConfigureAwait(false);

        await _graphGate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var session in _hookedSessions.Keys.ToArray())
                UnhookSession(session);

            foreach (var lease in _leasesById.Values.ToArray())
                await lease.DisposeAsync().ConfigureAwait(false);

            foreach (var gate in _promptGates.Values)
                gate.Dispose();

            foreach (var cts in _livePromptCts.Keys)
                cts.Dispose();

            _runningPromptCts.Clear();
            _supersededPromptCts.Clear();
            _sessionsById.Clear();
            _parentSessionIdByChild.Clear();
            _hookedSessions.Clear();
            _sessionEventTokens.Clear();
            _leasesById.Clear();
            _toolHandlers.Clear();
            _busySessions.Clear();
            lock (_promptQueueGate)
                _promptQueues.Clear();
            _promptGates.Clear();
            _livePromptCts.Clear();
            LastError = null;
        }
        finally
        {
            _graphGate.Release();
        }
    }

    /// <summary>
    /// While voice is on, a root Meta session or its voice sidecar loaded or created later
    /// gets the shared service. Same instance is a no-op inside <see cref="DysonAgentSession.SetVoiceMode"/>.
    /// A root Meta session also kicks sidecar ensure off this call.
    /// </summary>
    private void AttachSharedVoice(DysonAgentSession session)
    {
        if (_voice is not { IsOn: true })
            return;

        var rootMeta = session.Parent is null && DysonSessionPolicy.IsMetaAgent(session.Mode);
        if (!rootMeta && !session.IsVoiceSidecar)
            return;

        session.SetVoiceMode(_voice);
        if (!rootMeta)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var ensured = await EnsureVoiceSidecarAsync(session).ConfigureAwait(false);
                if (ensured.IsError)
                    ReportError(ensured.Error);
            }
            catch (Exception ex)
            {
                ReportError(ex.Message);
            }
        });
    }

    internal IDysonSessionRepository Sessions => _sessions;

    internal IDysonAgentSessionRuntimeFactory SessionFactory => _sessionFactory;

    internal Task FlushPersistenceAsync()
    {
        var pending = _persistTasks.Values.ToArray();
        return pending.Length == 0 ? Task.CompletedTask : Task.WhenAll(pending);
    }

    internal async Task FlushExecutionAsync()
    {
        var pending = _executionTasks.Values.ToArray();
        foreach (var task in pending)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // Observed so dispose can finish after a faulted prompt.
            }
        }
    }

    private async Task<VoidResult<string>> ExecutePromptCoreAsync(
        DysonAgentSession session,
        Func<DysonAgentSession, CancellationToken, Task<VoidResult<string>>> run,
        CancellationToken cancellationToken)
    {
        var sessionId = session.PersistenceId;
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _livePromptCts[linked] = sessionId;
        var token = linked.Token;
        var promptGate = _promptGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        var gateHeld = false;
        var sessionGateHeld = false;

        try
        {
            if (_disposed != 0)
                return VoidResult<string>.AsError("Session runtime has been disposed.");

            // A KickOff / inject background run on this session is not on the gate. Starting a second
            // provider loop now emits the first loop's tool rounds twice (Claude 400). Hand the turn
            // back so the host drain retries once that run detaches.
            if (session.HasActiveBackgroundRun)
                return VoidResult<string>.AsError(PromptDeferredError);

            try
            {
                await promptGate.WaitAsync(token).ConfigureAwait(false);
                gateHeld = true;
                // Same per-session gate KickOff takes: an inject that cancels this run waits for it to unwind.
                await session.EnterPromptGateAsync(token).ConfigureAwait(false);
                sessionGateHeld = true;
            }
            catch (OperationCanceledException)
            {
                return VoidResult<string>.AsError("Prompt was cancelled.");
            }

            if (_disposed != 0)
                return VoidResult<string>.AsError("Session runtime has been disposed.");

            // A KickOff attached while this prompt waited for the gates (it now waits on the session gate).
            if (session.HasActiveBackgroundRun)
                return VoidResult<string>.AsError(PromptDeferredError);

            _busySessions[sessionId] = 0;
            _runningPromptCts[sessionId] = linked;
            RaiseChanged(DysonRuntimeChangeKind.Busy, sessionId);

            try
            {
                VoidResult<string> result;
                var turnsBefore = session.Turns.Count;
                try
                {
                    result = await run(session, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return SupersededOrCancelled(linked);
                }

                if (result.IsError && _supersededPromptCts.ContainsKey(linked))
                    return VoidResult<string>.AsError(PromptSupersededError);

                // A report accepted during this prompt: automatic turns already copied into the FIFO go too.
                RetainPrompts(sessionId, session.ShouldRunAutomaticTurn);

                // A child no-report finish still reaches the watch below (hold / remind / synthesize).
                if (result.IsError && !DysonChildReportWatch.IsHarnessNoReportError(result.Error))
                    return result;

                // The turn this prompt ran, not Turns[^1]: a concurrent child turn may be newer and still running.
                if (session.TryGetTurnRanSince(turnsBefore, out var last))
                {
                    if (last.Kind == DysonAgentTurnKind.ShellExited)
                        DysonLongRunningShellExitedFlow.TrimInstructionAfterCompletion(last);

                    IReadOnlyList<DysonAgentTurn> dropped = [];
                    if (DysonFullSummarizeFlow.ShouldApplyAfterCompletion(last.Kind))
                    {
                        dropped = DysonFullSummarizeFlow.ApplyAfterCompletion(session, last);
                        // Children and a pre-prompt summary already cleared _pendingTurns inside RunAsync.
                        // Classify the FIFO first: QueueFreshContinuationIfNeeded enqueues the fresh
                        // continuation onto the session queue, and a host drain copies it in afterwards.
                        var fifoDropped = RetainPrompts(sessionId, DysonQueuedTurnAfterSummary.KeepAfterSummary);
                        if (session.Parent is null)
                            DysonCompactionFlow.QueueFreshContinuationIfNeeded(session, resume: false, fifoDropped);
                    }

                    // Skip a turn a concurrent prompt is still running: it persists when it ends.
                    foreach (var turn in session.Turns.ToArray())
                    {
                        if (turn.CompletedUtc is not null || session.IsTurnInFlight(turn.Id))
                            continue;

                        var complete = await PersistTurnCompletedAsync(session, turn, token)
                            .ConfigureAwait(false);
                        if (complete.IsError)
                            return complete;
                    }

                    var persistDropped = await PersistDroppedTurnsAsync(session, dropped, token)
                        .ConfigureAwait(false);
                    if (persistDropped.IsError)
                        return persistDropped;

                    await session.ApplyChildReportWatchAsync(token).ConfigureAwait(false);

                    if (!token.IsCancellationRequested
                        && DysonPostMessageReminderFlow.TryCreate(session, GetQueuedPromptCount(sessionId) > 0, out var reminder))
                        EnqueuePrompt(sessionId, reminder);

                    RaiseChanged(DysonRuntimeChangeKind.SessionGraph, sessionId);
                }

                return result;
            }
            finally
            {
                _busySessions.TryRemove(sessionId, out _);
                if (_runningPromptCts.TryGetValue(sessionId, out var running) && ReferenceEquals(running, linked))
                    _runningPromptCts.TryRemove(sessionId, out _);
                _supersededPromptCts.TryRemove(linked, out _);
                RaiseChanged(DysonRuntimeChangeKind.Busy, sessionId);
            }
        }
        finally
        {
            if (sessionGateHeld)
                session.ExitPromptGate();

            if (gateHeld)
                promptGate.Release();

            _livePromptCts.TryRemove(linked, out _);
            linked.Dispose();
        }
    }

    private async Task<VoidResult<string>> PersistTurnCompletedAsync(
        DysonAgentSession session,
        DysonAgentTurn turn,
        CancellationToken cancellationToken)
    {
        if (session.PersistenceId == Guid.Empty)
            return VoidResult<string>.Success;

        var sessionId = session.PersistenceId;
        var sequence = IndexOfTurn(session, turn);
        turn.CompletedUtc = DateTime.UtcNow;
        var entity = DysonTurnPersistence.ToEntity(
            turn,
            sessionId,
            sequence,
            completedUtc: turn.CompletedUtc);

        var upsert = await PersistAsync(() => _sessions.UpsertTurnAsync(entity, cancellationToken))
            .ConfigureAwait(false);
        if (upsert.IsError)
            return upsert;

        var reply = DysonSessionLogPayload.CreateEntry(
            sessionId,
            DysonSessionLogKind.AgentReply,
            new DysonSessionLogAgentReply(turn.Id, turn.AgentTitle, turn.AssistantText ?? ""),
            turnId: turn.Id);

        var appendReply = await PersistAsync(() => _sessions.AppendLogAsync(reply, cancellationToken))
            .ConfigureAwait(false);
        if (appendReply.IsError)
            return appendReply;

        var completed = DysonSessionLogPayload.CreateEntry(
            sessionId,
            DysonSessionLogKind.TurnCompleted,
            new DysonSessionLogTurnCompleted(turn.Id, turn.Kind, turn.AgentTitle),
            turnId: turn.Id);

        return await PersistAsync(() => _sessions.AppendLogAsync(completed, cancellationToken))
            .ConfigureAwait(false);
    }

    private async Task<VoidResult<string>> PersistDroppedTurnsAsync(
        DysonAgentSession session,
        IReadOnlyList<DysonAgentTurn> dropped,
        CancellationToken cancellationToken)
    {
        if (session.PersistenceId == Guid.Empty || dropped.Count == 0)
            return VoidResult<string>.Success;

        var sessionId = session.PersistenceId;
        foreach (var turn in dropped)
        {
            var sequence = IndexOfTurn(session, turn);
            var entity = DysonTurnPersistence.ToEntity(turn, sessionId, sequence);
            var upsert = await PersistAsync(() => _sessions.UpsertTurnAsync(entity, cancellationToken))
                .ConfigureAwait(false);
            if (upsert.IsError)
                return upsert;
        }

        return VoidResult<string>.Success;
    }

    private VoidResult<string> SupersededOrCancelled(CancellationTokenSource linked) =>
        _supersededPromptCts.ContainsKey(linked)
            ? VoidResult<string>.AsError(PromptSupersededError)
            : VoidResult<string>.AsError("Prompt was cancelled.");

    private void CancelPromptTokens(Guid sessionId)
    {
        foreach (var kv in _livePromptCts)
        {
            if (kv.Value != sessionId)
                continue;

            try
            {
                kv.Key.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void CancelAllPromptTokens()
    {
        foreach (var cts in _livePromptCts.Keys)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void TrackExecution(Task task)
    {
        var id = Interlocked.Increment(ref _executionSeq);
        _executionTasks[id] = task;
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                if (state is not ValueTuple<ConcurrentDictionary<int, Task>, int> boxed)
                    return;

                boxed.Item1.TryRemove(boxed.Item2, out _);
                _ = completed.Exception;
            },
            (_executionTasks, id),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Child loader for <see cref="DysonAgentSession.HydratePersistedChildrenAsync"/>. Runs inside
    /// <c>_graphGate</c>, so it must not call <see cref="LoadSessionAsync"/> (non-reentrant gate).
    /// </summary>
    private async Task<Result<DysonAgentSession, string>> LoadChildUnderGraphGateAsync(
        Guid childId,
        CancellationToken cancellationToken)
    {
        if (_sessionsById.TryGetValue(childId, out var live))
            return Result<DysonAgentSession, string>.AsValue(live);

        var loaded = await _sessionFactory.LoadAsync(childId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Result<DysonAgentSession, string>.AsError(loaded.Error);

        return await AdoptFactoryLeaseAsync(loaded.Value, parentSessionId: null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<Result<DysonAgentSession, string>> AdoptFactoryLeaseAsync(
        DysonAgentSessionRuntimeLease lease,
        Guid? parentSessionId,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        ArgumentNullException.ThrowIfNull(lease);

        var session = lease.Session;
        if (session.PersistenceId == Guid.Empty)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            return FailSession("Factory session is missing PersistenceId.");
        }

        var id = session.PersistenceId;
        if (_sessionsById.TryGetValue(id, out var existing))
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            RememberParentId(existing, parentSessionId);
            EnsureRegistered(existing);
            ClearLastError();
            return Result<DysonAgentSession, string>.AsValue(existing);
        }

        if (!_leasesById.TryAdd(id, lease))
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            if (_sessionsById.TryGetValue(id, out existing))
            {
                RememberParentId(existing, parentSessionId);
                EnsureRegistered(existing);
                ClearLastError();
                return Result<DysonAgentSession, string>.AsValue(existing);
            }

            return FailSession("Session is already registered.");
        }

        RememberParentId(session, parentSessionId ?? session.Parent?.PersistenceId);
        EnsureRegistered(session);
        ClearLastError();
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, id);
        return Result<DysonAgentSession, string>.AsValue(session);
    }

    private void EnsureRegistered(DysonAgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        RefreshRegistryKey(session);

        if (!_hookedSessions.TryAdd(session, 0))
        {
            RegisterSubSessions(session);
            return;
        }

        session.TurnAdded += OnTurnAdded;
        session.TurnUpdated += OnTurnUpdated;
        session.LogAppended += OnLogAppended;
        session.TodosChanged += OnTodosChanged;
        session.SubagentSpawned += OnSubagentSpawned;
        session.PersistenceIdAssigned += OnPersistenceIdAssigned;
        TryAttachSessionEvents(session);

        foreach (var turn in session.Turns)
            HookTurn(turn);

        RegisterSubSessions(session);
    }

    private void RegisterSubSessions(DysonAgentSession session)
    {
        foreach (var child in session.SubSessions)
        {
            RememberParentId(child, session.PersistenceId == Guid.Empty ? null : session.PersistenceId);
            EnsureRegistered(child);
        }
    }

    private void RefreshRegistryKey(DysonAgentSession session)
    {
        if (session.PersistenceId == Guid.Empty)
            return;

        _sessionsById[session.PersistenceId] = session;
        if (session.Parent?.PersistenceId is Guid parentId && parentId != Guid.Empty)
            _parentSessionIdByChild[session.PersistenceId] = parentId;
    }

    private void RememberParentId(DysonAgentSession session, Guid? parentSessionId)
    {
        if (session.PersistenceId == Guid.Empty)
            return;

        if (parentSessionId is Guid pid && pid != Guid.Empty)
            _parentSessionIdByChild[session.PersistenceId] = pid;
        else if (session.Parent?.PersistenceId is Guid live && live != Guid.Empty)
            _parentSessionIdByChild[session.PersistenceId] = live;
    }

    private async Task UnregisterSessionTreeAsync(Guid rootPersistenceId)
    {
        if (_sessionsById.TryGetValue(rootPersistenceId, out var root))
            UnhookUnmappedDescendants(root);

        foreach (var hooked in _hookedSessions.Keys)
        {
            if (hooked.PersistenceId != Guid.Empty)
                continue;
            if (IsLiveDescendantOf(hooked, rootPersistenceId))
                UnhookSession(hooked);
        }

        var toRemove = CollectMappedDescendantIds(rootPersistenceId);
        foreach (var id in toRemove)
            await UnregisterSessionAsync(id).ConfigureAwait(false);
    }

    private HashSet<Guid> CollectMappedDescendantIds(Guid rootPersistenceId)
    {
        var ids = new HashSet<Guid> { rootPersistenceId };
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var kv in _sessionsById)
            {
                if (ids.Contains(kv.Key))
                    continue;

                var parentId = kv.Value.Parent?.PersistenceId ?? Guid.Empty;
                if (parentId != Guid.Empty && ids.Contains(parentId))
                {
                    ids.Add(kv.Key);
                    grew = true;
                    continue;
                }

                if (_parentSessionIdByChild.TryGetValue(kv.Key, out var mapped) && ids.Contains(mapped))
                {
                    ids.Add(kv.Key);
                    grew = true;
                }
            }
        }

        return ids;
    }

    private static bool IsLiveDescendantOf(DysonAgentSession session, Guid rootPersistenceId)
    {
        for (var current = session; current is not null; current = current.Parent)
        {
            if (current.PersistenceId == rootPersistenceId)
                return true;
        }

        return false;
    }

    private void UnhookUnmappedDescendants(DysonAgentSession session)
    {
        foreach (var child in session.SubSessions)
        {
            UnhookUnmappedDescendants(child);
            if (child.PersistenceId == Guid.Empty)
                UnhookSession(child);
        }
    }

    private async Task UnregisterSessionAsync(Guid persistenceId)
    {
        _busySessions.TryRemove(persistenceId, out _);
        if (ClearPromptQueue(persistenceId))
            RaiseChanged(DysonRuntimeChangeKind.Queue, persistenceId);
        _parentSessionIdByChild.TryRemove(persistenceId, out _);
        CancelPromptTokens(persistenceId);

        if (_sessionsById.TryRemove(persistenceId, out var session))
            UnhookSession(session);

        if (_leasesById.TryRemove(persistenceId, out var lease))
            await lease.DisposeAsync().ConfigureAwait(false);
    }

    private void UnhookSession(DysonAgentSession session)
    {
        if (!_hookedSessions.TryRemove(session, out _))
            return;

        TryDisposeSessionEventToken(session);

        session.TurnAdded -= OnTurnAdded;
        session.TurnUpdated -= OnTurnUpdated;
        session.LogAppended -= OnLogAppended;
        session.TodosChanged -= OnTodosChanged;
        session.SubagentSpawned -= OnSubagentSpawned;
        session.PersistenceIdAssigned -= OnPersistenceIdAssigned;

        foreach (var turn in session.Turns)
            UnhookTurn(turn);
    }

    private void TryAttachSessionEvents(DysonAgentSession session)
    {
        if (_sessionEvents is null)
            return;

        var attached = _sessionEvents.Attach(session);
        if (attached.IsSuccess)
            _sessionEventTokens[session] = attached.Value;
    }

    private void TryDisposeSessionEventToken(DysonAgentSession session)
    {
        if (_sessionEventTokens.TryRemove(session, out var token))
            token.Dispose();
    }

    private void HookTurn(DysonAgentTurn turn)
    {
        EventHandler<DysonToolCallStatusChangedEventArgs> toolHandler = (_, args) =>
            QueuePersist(() => OnToolStatusAsync(turn, args));

        if (_toolHandlers.TryAdd(turn.Id, toolHandler))
            turn.ToolCallStatusChanged += toolHandler;
    }

    private void UnhookTurn(DysonAgentTurn turn)
    {
        if (_toolHandlers.TryRemove(turn.Id, out var toolHandler))
            turn.ToolCallStatusChanged -= toolHandler;
    }

    private void OnTurnAdded(object? sender, DysonAgentTurn turn)
    {
        if (sender is not DysonAgentSession session)
            return;

        RefreshRegistryKey(session);
        HookTurn(turn);
        QueuePersist(() => PersistTurnStartedAsync(session, turn));
        if (session.Config.PendingUserQuestions is not null
            && session.PersistenceId != Guid.Empty
            && DysonPendingUserQuestionHooks.IsPendingQuestionTurn(turn))
            QueuePersist(() => InsertPendingQuestionAsync(session, turn));
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, session.PersistenceId);
    }

    private void OnTurnUpdated(object? sender, DysonAgentTurn turn)
    {
        if (sender is not DysonAgentSession session)
            return;

        RefreshRegistryKey(session);
        QueuePersist(() => PersistTurnUpdatedAsync(session, turn));
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, session.PersistenceId);
    }

    private void OnLogAppended(object? sender, string line)
    {
        if (sender is not DysonAgentSession session || session.PersistenceId == Guid.Empty)
            return;

        RefreshRegistryKey(session);

        var entry = DysonSessionLogPayload.CreateEntry(
            session.PersistenceId,
            DysonSessionLogKind.LogLine,
            new DysonSessionLogLogLine(line));

        QueuePersist(() => PersistAsync(() => _sessions.AppendLogAsync(entry)));
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, session.PersistenceId);
    }

    private void OnTodosChanged(object? sender, EventArgs e)
    {
        if (sender is not DysonAgentSession session)
            return;

        RefreshRegistryKey(session);
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, session.PersistenceId);
    }

    private void OnSubagentSpawned(object? sender, DysonAgentSession child)
    {
        if (sender is not DysonAgentSession parent)
            return;

        RememberParentId(child, parent.PersistenceId == Guid.Empty ? null : parent.PersistenceId);
        EnsureRegistered(child);
        if (child.PersistenceId != Guid.Empty)
            EnsureSessionMapped(child);
        RaiseChanged(
            DysonRuntimeChangeKind.SessionGraph,
            child.PersistenceId == Guid.Empty ? parent.PersistenceId : child.PersistenceId);
    }

    private void OnPersistenceIdAssigned(object? sender, EventArgs e)
    {
        if (sender is not DysonAgentSession session)
            return;

        EnsureSessionMapped(session);
        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, session.PersistenceId);
    }

    private void EnsureSessionMapped(DysonAgentSession session)
    {
        if (session.PersistenceId == Guid.Empty || !_hookedSessions.ContainsKey(session))
            return;

        RememberParentId(session, session.Parent?.PersistenceId);
        RefreshRegistryKey(session);
    }

    private async Task PersistTurnStartedAsync(DysonAgentSession session, DysonAgentTurn turn)
    {
        if (session.PersistenceId == Guid.Empty)
            return;

        var sessionId = session.PersistenceId;
        var sequence = IndexOfTurn(session, turn);
        if (sequence < 0)
            sequence = Math.Max(0, session.Turns.Count - 1);

        var entity = DysonTurnPersistence.ToEntity(turn, sessionId, sequence);
        var upsert = await PersistAsync(() => _sessions.UpsertTurnAsync(entity)).ConfigureAwait(false);
        if (upsert.IsError)
        {
            ReportError(upsert.Error);
            return;
        }

        var started = DysonTurnPersistence.CreateTurnStartedLog(sessionId, turn);
        await PersistAsync(() => _sessions.AppendLogAsync(started)).ConfigureAwait(false);
    }

    private async Task PersistTurnUpdatedAsync(DysonAgentSession session, DysonAgentTurn turn)
    {
        if (session.PersistenceId == Guid.Empty)
            return;

        var sessionId = session.PersistenceId;
        var sequence = IndexOfTurn(session, turn);
        if (sequence < 0)
            sequence = Math.Max(0, session.Turns.Count - 1);

        var entity = DysonTurnPersistence.ToEntity(turn, sessionId, sequence);
        var upsert = await PersistAsync(() => _sessions.UpsertTurnAsync(entity)).ConfigureAwait(false);
        if (upsert.IsError)
            ReportError(upsert.Error);
    }

    private async Task OnToolStatusAsync(
        DysonAgentTurn turn,
        DysonToolCallStatusChangedEventArgs args)
    {
        var session = FindSessionOwningTurn(turn);
        if (session is null || session.PersistenceId == Guid.Empty)
            return;

        var sessionId = session.PersistenceId;
        var kind = DysonTurnPersistence.LogKindForToolStatus(args.NewStatus);
        if (kind is DysonSessionLogKind logKind)
        {
            var log = DysonTurnPersistence.CreateToolCallLog(
                sessionId,
                turn.Id,
                args.Tracked,
                logKind);
            await PersistAsync(() => _sessions.AppendLogAsync(log)).ConfigureAwait(false);
        }

        var sequence = IndexOfTurn(session, turn);
        var entity = DysonTurnPersistence.ToEntity(turn, sessionId, sequence);
        var upsert = await PersistAsync(() => _sessions.UpsertTurnAsync(entity)).ConfigureAwait(false);
        if (upsert.IsError)
            ReportError(upsert.Error);

        RaiseChanged(DysonRuntimeChangeKind.SessionGraph, sessionId);
    }

    private DysonAgentSession? FindSessionOwningTurn(DysonAgentTurn turn)
    {
        foreach (var session in _sessionsById.Values)
        {
            if (IndexOfTurn(session, turn) >= 0)
                return session;
        }

        foreach (var session in _hookedSessions.Keys)
        {
            if (IndexOfTurn(session, turn) >= 0)
                return session;
        }

        return null;
    }

    private static int IndexOfTurn(DysonAgentSession session, DysonAgentTurn turn)
    {
        for (var i = 0; i < session.Turns.Count; i++)
        {
            if (session.Turns[i].Id == turn.Id)
                return i;
        }

        return -1;
    }

    private async Task InsertPendingQuestionAsync(DysonAgentSession session, DysonAgentTurn turn)
    {
        var inserted = await DysonPendingUserQuestionHooks.InsertAsync(session, turn).ConfigureAwait(false);
        if (inserted.IsError)
            ReportError(inserted.Error);
    }

    private void QueuePersist(Func<Task> action)
    {
        if (_disposed != 0)
            return;

        var id = Interlocked.Increment(ref _persistSeq);
        var task = PersistQueuedAsync(action);
        _persistTasks[id] = task;
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                if (state is not ValueTuple<ConcurrentDictionary<int, Task>, int> boxed)
                    return;

                boxed.Item1.TryRemove(boxed.Item2, out _);
                _ = completed.Exception;
            },
            (_persistTasks, id),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task PersistQueuedAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ponytail: persistence is best-effort until shutdown flush; do not crash the session graph
        }
    }

    private async Task<VoidResult<string>> PersistAsync(Func<Task<VoidResult<string>>> action)
    {
        if (_disposed != 0)
            return VoidResult<string>.Success;

        await _persistGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed != 0)
                return VoidResult<string>.Success;

            return await action().ConfigureAwait(false);
        }
        finally
        {
            _persistGate.Release();
        }
    }

    private bool ClearPromptQueue(Guid sessionId)
    {
        lock (_promptQueueGate)
            return _promptQueues.Remove(sessionId);
    }

    /// <summary>
    /// Drops prompts already copied into this session's FIFO that <paramref name="keep"/> rejects: harness
    /// follow-ups after a successful summary, or automatic turns after an accepted report. Order kept.
    /// Raises <see cref="DysonRuntimeChangeKind.Queue"/> when the queue changes.
    /// </summary>
    private int RetainPrompts(Guid sessionId, Func<DysonAgentTurn, bool> keep)
    {
        var dropped = 0;
        lock (_promptQueueGate)
        {
            if (!_promptQueues.TryGetValue(sessionId, out var queue))
                return 0;

            var kept = new Queue<DysonQueuedPrompt>();
            while (queue.TryDequeue(out var entry))
            {
                if (keep(entry.Turn))
                    kept.Enqueue(entry);
                else
                    dropped++;
            }

            if (kept.Count == 0)
                _promptQueues.Remove(sessionId);
            else
                _promptQueues[sessionId] = kept;
        }

        if (dropped > 0)
            RaiseChanged(DysonRuntimeChangeKind.Queue, sessionId);

        return dropped;
    }

    private static IReadOnlyList<string> CopyFilePaths(IReadOnlyList<string>? filePaths)
    {
        if (filePaths is null || filePaths.Count == 0)
            return [];

        var copy = new string[filePaths.Count];
        for (var i = 0; i < filePaths.Count; i++)
            copy[i] = filePaths[i];

        return Array.AsReadOnly(copy);
    }

    private Result<DysonAgentSession, string> FailSession(string error)
    {
        ReportError(error);
        return Result<DysonAgentSession, string>.AsError(error);
    }

    private VoidResult<string> FailVoid(string error)
    {
        ReportError(error);
        return VoidResult<string>.AsError(error);
    }

    private void RaiseChanged(DysonRuntimeChangeKind kind, Guid? sessionId = null)
    {
        if (_disposed != 0)
            return;

        var version = Interlocked.Increment(ref _changeVersion);
        Changed?.Invoke(this, new DysonRuntimeChange
        {
            SubjectId = _subjectId,
            SessionId = sessionId is Guid id && id != Guid.Empty ? id : null,
            Kind = kind,
            Version = version,
        });
        if (kind is DysonRuntimeChangeKind.SessionGraph or DysonRuntimeChangeKind.Busy)
            SchedulePipelineRelaySync();
    }
}
