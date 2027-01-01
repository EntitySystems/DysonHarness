using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// One node of the typed child roster (<see cref="DysonAgentSession.GetChildRosterAsync"/>). Live nodes fill every field;
/// persisted-only nodes have no <see cref="ModelLabel"/>, <see cref="LatestStep"/> or todo counts, and
/// <see cref="WorktreeBranch"/> / <see cref="LastReport"/> / <see cref="FinishedAt"/> only when persisted reports were loaded.
/// <see cref="LastReport"/> is always the full text; callers cut previews themselves.
/// </summary>
public sealed record DysonRosterNode(
    int SubagentId,
    Guid PersistenceId,
    string AgentMode,
    string? Title,
    DysonSessionStatus Status,
    string? ModelLabel,
    string? WorktreeBranch,
    string? LastReport,
    DateTime? FinishedAt,
    string? LatestStep,
    int TodoDone,
    int TodoTotal,
    IReadOnlyList<DysonRosterNode> Children);

public abstract class DysonAgentSession
{
    private int _nextSubagentId;
    private readonly ConcurrentQueue<DysonAgentInterrupt> _interrupts = new();
    private readonly SemaphoreSlim _interruptSignal = new(0);
    private readonly ConcurrentQueue<string> _logLines = new();
    private readonly List<DysonSessionTodo> _todos = [];
    private readonly object _todosGate = new();
    // ponytail: one lock around the in-process action map; upgrade only if registration becomes hot.
    private readonly object _conversationActionsGate = new();
    // ponytail: one lock around question record/clear; upgrade only if answer writes become hot.
    private readonly object _userQuestionGate = new();

    /// <summary>Same lock <see cref="TryRecordUserQuestionAnswer"/> holds. Pending insert copies the live card under it.</summary>
    internal object UserQuestionGate => _userQuestionGate;
    private readonly Dictionary<string, Func<CancellationToken, Task<Result<string, string>>>> _conversationActions =
        new(StringComparer.Ordinal);
    private readonly List<DysonAgentSession> _subSessions = [];
    private readonly object _subSessionsGate = new();
    private readonly object _terminalGate = new();
    private TaskCompletionSource<(DysonSessionStatus Status, string? Summary)> _terminalTcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private const string TerminalReportRejectHint =
        "To communicate with the parent without a new report cycle, call TriggerParentEvent instead. After TriggerParentEvent, do not call any more tools; end the turn.";
    private const string AcceptedReportEndTurnHint =
        "Report accepted. Do not call any more tools; end the turn.";
    private CancellationTokenSource? _runCts;
    private readonly ConcurrentDictionary<Guid, DysonParentEvent> _pendingParentEvents = new();
    private readonly HashSet<int> _waitingOnSubagentIds = [];
    private readonly HashSet<int> _waitConsumedCompletionSubagentIds = [];
    // Child reports enqueued for a SubagentReportProcessing auto-turn that has not run yet (in-memory).
    private readonly HashSet<int> _undeliveredChildReportIds = [];
    private readonly object _waitingOnGate = new();
    private readonly ConcurrentQueue<DysonAgentTurn> _pendingTurns = new();
    // Parent waits on a positive inject timeout; signalled when KickOffChildPrompt starts that turn.
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _injectWaiters = new();
    // ponytail: one lock serializes the inject interrupt tail (cancel + requeue + kick); the wait is not locked.
    private readonly object _injectInterruptGate = new();
    // KickOff turns not yet inside PromptHarnessTurnAsync. An interrupt claims them here so a late
    // gate-wait cancellation cannot requeue a message the next run already drained past.
    private readonly HashSet<DysonAgentTurn> _unstartedKickOffTurns = [];
    // Parent interrupts that arrived while this child was summarizing (guarded by _injectInterruptGate).
    // Released when the next non-summary turn starts, or when the run ends with nothing to start.
    private readonly List<DysonAgentTurn> _heldInterrupts = [];
    private readonly Stack<DysonAgentTurn> _inFlightPromptStack = new();
    // One provider loop per session. KickOff and host/runtime prompt entry both take it.
    // ponytail: one semaphore per session; upgrade to a per-turn queue if prompt entry becomes hot.
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    // Completed when the current background run detaches; host drains retry a deferred turn then.
    private readonly ConcurrentQueue<TaskCompletionSource> _backgroundIdleWaiters = new();
    private TaskCompletionSource<Result<string, string>>? _parentEventWaitTcs;
    private TaskCompletionSource<Result<string, string>>? _askQuestionTcs;
    private TaskCompletionSource<Result<string, string>>? _promptUserDialogTcs;
    private readonly object _askQuestionGate = new();
    // ponytail: shared UI+MCP claim set; upgrade to per-turn CancellationToken if hang recovery is needed
    private readonly ConcurrentDictionary<Guid, byte> _summarizingTurnIds = new();
    private readonly SemaphoreSlim _summarizeGate = new(1, 1);
    private int _transcriptGeneration;
    private int _cachedOutgoingContextTokens;
    private int _cachedOutgoingContextTokensGeneration = -1;
    private int _outgoingContextTokensRefreshInFlight;
    private int _liveContextTokens;
    private Guid _contextLimitTrippedTurnId;

    // 80% notice: 0 = armed, 1 = pending, 2 = delivered. In memory only.
    // ponytail: a restart re-arms, so a session still above 80% may get the notice once more; upgrade path is to
    // set 2 in RestoreFromPersisted when an in-context turn already has a HarnessNotice segment.
    private int _contextWarningState;
    private Guid _compactionRequestedTurnId;
    private Task _compactionMarkerWrites = Task.CompletedTask;
    // ponytail: one compaction summary per session behind a coarse lock; upgrade path is a per-session
    // state machine if more compaction kinds appear.
    private readonly object _summaryGate = new();
    private Task<VoidResult<string>>? _inFlightSummary;
    private bool _inFlightSummaryResume;
    private int _childReportRemindersSent;
    private bool _subagentReportAccepted;
    // Both guarded by _terminalGate. Set by an accepted report: automatic turns are purged, refused at
    // enqueue and refused at start until a deliberate reopen (a parent message or an explicit user turn).
    // The generation bumps on accept and on that reopen, so an automatic turn stamped before either is stale.
    private bool _reportBlocksAutomaticTurns;
    private int _reportGeneration;
    private string? _systemPromptSuffix;
    private string _voiceSidecarMemory = "";

    protected DysonAgentSession(
        string agentMode,
        DysonAgentSessionConfig config,
        DysonAgentProvider provider,
        string? systemPromptSuffix = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Provider = provider ?? throw new ArgumentNullException(nameof(provider));

        var prompt = DysonAgentSystemPrompts.ForMode(agentMode, config.CustomAgents);
        if (prompt.IsError)
            throw new ArgumentOutOfRangeException(nameof(agentMode), agentMode, prompt.Error);

        Mode = agentMode;
        _systemPromptSuffix = systemPromptSuffix;
        // Catalog first: the Meta Agent browser sentence is appended only when a browser tool survived it.
        // Do not gate as root here: Parent is always null in the ctor. Roots call
        // ConfigureRootInterAgentTools from Create/Load; children get gated in Register/Restore.
        McpPipeline = DysonSessionToolsetBuilder.BuildInitial(config, agentMode, ResolveModelSlugId());
        SystemPrompt = ComposeSystemPrompt(prompt.Value);
    }

    /// <summary>Root-only catalog gate (depth 0). Call from root Create/Load, never from child ctors.</summary>
    protected void ConfigureRootInterAgentTools()
    {
        McpPipeline.ConfigureInterAgentTools(0);
        DysonSessionToolsetBuilder.OmitSubmitSubagentReport(McpPipeline);
        DysonSessionToolsetBuilder.ReapplyDisabledTools(
            McpPipeline, Config, Mode, ResolveModelSlugId(), DiscoveredCustomMcpServerIds);
    }

    internal Guid? ResolveModelSlugId() =>
        Provider is OpenAiCompatibleAgentProvider oai ? oai.SlugId : null;

    // Per-session (children share the parent's Config, so this cannot live there): runtime only, never persisted.
    // _pending holds this round's DiscoverCustomMcp calls; they join _discovered at the next provider-request
    // boundary so the request's tools[] and the executor gate (both read McpPipeline) can never disagree mid-round.
    private readonly object _customMcpDiscoveryGate = new();
    private readonly HashSet<string> _discoveredCustomMcps = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingCustomMcps = new(StringComparer.Ordinal);

    /// <summary>Active-only snapshot of custom MCP server ids this session discovered (pending ones excluded).</summary>
    public IReadOnlySet<string> DiscoveredCustomMcpServerIds
    {
        get
        {
            lock (_customMcpDiscoveryGate)
                return new HashSet<string>(_discoveredCustomMcps, StringComparer.Ordinal);
        }
    }

    /// <summary>True when the id is active or queued for the next request boundary (what <c>ListCustomMcps</c> reports).</summary>
    internal bool IsCustomMcpDiscovered(string serverId)
    {
        lock (_customMcpDiscoveryGate)
            return _discoveredCustomMcps.Contains(serverId) || _pendingCustomMcps.Contains(serverId);
    }

    /// <summary>Queues a discovery for the next request boundary. True only when the id was in neither set.</summary>
    internal bool RequestCustomMcpDiscovery(string serverId)
    {
        lock (_customMcpDiscoveryGate)
            return !_discoveredCustomMcps.Contains(serverId) && _pendingCustomMcps.Add(serverId);
    }

    /// <summary>
    /// Provider-request boundary: promotes queued discoveries and rebuilds this session's custom catalog once.
    /// True when anything was promoted.
    /// </summary>
    protected internal bool ApplyPendingCustomMcpDiscovery()
    {
        lock (_customMcpDiscoveryGate)
        {
            if (_pendingCustomMcps.Count == 0)
                return false;

            _discoveredCustomMcps.UnionWith(_pendingCustomMcps);
            _pendingCustomMcps.Clear();
        }

        Config.CustomMcpHost?.ReapplyTo(this);
        return true;
    }

    /// <summary>0 = root, 1 = direct child of root, 2+ = deeper.</summary>
    public int ComputeDepth()
    {
        var depth = 0;
        for (var p = Parent; p is not null; p = p.Parent)
            depth++;
        return depth;
    }

    /// <summary>True while this session is blocked inside <see cref="WaitForSubagentAsync"/> on any child.</summary>
    public bool IsWaitingOnAnySubagent
    {
        get
        {
            lock (_waitingOnGate)
                return _waitingOnSubagentIds.Count > 0;
        }
    }

    /// <summary>Subagent ids currently waited on by <see cref="WaitForSubagentAsync"/>.</summary>
    public IReadOnlyList<int> WaitingOnSubagentIds
    {
        get
        {
            lock (_waitingOnGate)
                return _waitingOnSubagentIds.OrderBy(id => id).ToArray();
        }
    }

    /// <summary>
    /// True after a successful <see cref="WaitForSubagentAsync"/> consumed this child's
    /// Completed/Failed/Stopped cycle (timeout/cancel do not set this).
    /// </summary>
    public bool HasWaitConsumedCompletion(int subagentId)
    {
        lock (_waitingOnGate)
            return _waitConsumedCompletionSubagentIds.Contains(subagentId);
    }

    /// <summary>
    /// Host skip for SubagentReportProcessing auto-turns: currently waiting on this id,
    /// or a successful Wait already consumed this completion cycle.
    /// </summary>
    public bool ShouldSuppressWaitedCompletionAutoTurn(int subagentId)
    {
        lock (_waitingOnGate)
        {
            return _waitingOnSubagentIds.Contains(subagentId)
                || _waitConsumedCompletionSubagentIds.Contains(subagentId);
        }
    }

    internal void MarkWaitConsumedCompletion(int subagentId)
    {
        lock (_waitingOnGate)
        {
            _waitConsumedCompletionSubagentIds.Add(subagentId);
            _undeliveredChildReportIds.Remove(subagentId);
        }
    }

    /// <summary>True while a child report waits for its SubagentReportProcessing turn on this live session.</summary>
    internal bool HasUndeliveredChildReport
    {
        get
        {
            if (IsTerminal)
                return false;
            lock (_waitingOnGate)
                return _undeliveredChildReportIds.Count > 0;
        }
    }

    /// <summary>
    /// Child-report watch hold: a descendant is still Active, or a child report has not been delivered
    /// as a turn yet. Either wakes this session later, so it must not be reminded or failed now.
    /// </summary>
    internal bool IsAwaitingDescendants =>
        DysonTaskLifecycleFlow.HasActiveDescendant(this) || HasUndeliveredChildReport;

    /// <summary>The SubagentReportProcessing turn for this child's report has started.</summary>
    internal void MarkChildReportDelivered(int subagentId)
    {
        lock (_waitingOnGate)
            _undeliveredChildReportIds.Remove(subagentId);
    }

    private void TrackUndeliveredChildReport(int subagentId)
    {
        lock (_waitingOnGate)
        {
            if (!_waitingOnSubagentIds.Contains(subagentId)
                && !_waitConsumedCompletionSubagentIds.Contains(subagentId))
            {
                _undeliveredChildReportIds.Add(subagentId);
            }
        }
    }

    internal void ClearWaitConsumedCompletion(int subagentId)
    {
        lock (_waitingOnGate)
            _waitConsumedCompletionSubagentIds.Remove(subagentId);
    }

    /// <summary>True while this child is blocked in <see cref="TriggerParentEventAsync"/> awaiting a reply.</summary>
    public bool HasPendingParentEventWait =>
        _parentEventWaitTcs is { Task.IsCompleted: false };

    /// <summary>Root AskQuestion pending questions (null when idle).</summary>
    public IReadOnlyList<DysonAskQuestionItem>? PendingAskQuestions { get; private set; }

    /// <summary>Root PromptUserDialog pending request (null when idle).</summary>
    public DysonPromptUserDialogRequest? PendingUserDialog { get; private set; }

    /// <summary>Pending + recently addressed inbound parent events (host Subagent-event UI).</summary>
    public IReadOnlyList<DysonParentEvent> PendingOrRecentParentEvents =>
        _pendingParentEvents.Values
            .OrderByDescending(e => e.Timestamp)
            .Take(20)
            .ToArray();

    /// <summary>Session identity. Root sessions are 0; subagents are allocated from 1.</summary>
    public int Id { get; protected set; }

    /// <summary>Durable SQLite session id (distinct from runtime <see cref="Id"/>).</summary>
    public Guid PersistenceId { get; protected set; }

    /// <summary>UI/list title mirrored from persisted <c>sessions.Title</c>.</summary>
    public string? DisplayTitle { get; protected set; }

    /// <summary>Live parent when this session was spawned via <see cref="RegisterSubagent"/>.</summary>
    public DysonAgentSession? Parent { get; private set; }

    /// <summary>
    /// <see cref="PersistenceId"/> of the top of the <see cref="Parent"/> chain (walk capped at 8 levels);
    /// falls back to this session's id when the root is unpersisted.
    /// </summary>
    internal Guid RootPersistenceId
    {
        get
        {
            var current = this;
            for (var depth = 0; current.Parent is not null && depth < RosterMaxDepth; depth++)
                current = current.Parent;
            return current.PersistenceId == Guid.Empty ? PersistenceId : current.PersistenceId;
        }
    }

    /// <summary>Harness-created voice sidecar of a root Meta session. Not a registered child.</summary>
    public DysonAgentSession? VoiceSidecar { get; internal set; }

    /// <summary>Root Meta session that owns this voice sidecar. Null on every other mode.</summary>
    public DysonAgentSession? VoiceSidecarOwner { get; internal set; }

    /// <summary>True when <see cref="Mode"/> is the voice sidecar mode.</summary>
    public bool IsVoiceSidecar => DysonSessionPolicy.IsVoiceSidecar(Mode);

    /// <summary>
    /// Mirrored from persisted session status (Active until report/stop/fail/interrupt).
    /// Completed/Failed can return to Active after parent <c>TriggerSubagentEvent</c>.
    /// </summary>
    public DysonSessionStatus Status { get; private set; } = DysonSessionStatus.Active;

    /// <summary>Last SubmitSubagentReport / stop / fail summary when terminal.</summary>
    public string? LastReportSummary { get; private set; }

    /// <summary>
    /// Child-report reminder count for this process. Not persisted: restart recovery
    /// synthesizes immediately for Interrupted descendants.
    /// </summary>
    public int ChildReportRemindersSent => _childReportRemindersSent;

    /// <summary>
    /// Serializes <c>useWorktree: true</c> Meta Agent Drone spawns from this session so the
    /// <see cref="DysonMetaAgentTools.MaxRunningWorktreeDrones"/> check and the spawn are atomic
    /// (same-stage tool calls run concurrently, and executors are per call batch).
    /// </summary>
    internal SemaphoreSlim WorktreeDroneSpawnGate { get; } = new(1, 1);

    public bool IsTerminal =>
        Status is DysonSessionStatus.Completed
            or DysonSessionStatus.Stopped
            or DysonSessionStatus.Failed
            or DysonSessionStatus.Blocked
            or DysonSessionStatus.Interrupted;

    /// <summary>True while any turn is mid turn summarization (UI /summarize worker).</summary>
    public bool HasAnySummarizingTurn => !_summarizingTurnIds.IsEmpty;

    /// <summary>True while this turn id is claimed for summarization.</summary>
    public bool IsSummarizingTurn(Guid turnId) =>
        turnId != Guid.Empty && _summarizingTurnIds.ContainsKey(turnId);

    /// <summary>
    /// Claims <paramref name="turnId"/> for summarization. False if empty or already claimed.
    /// </summary>
    public bool TryBeginSummarizeTurn(Guid turnId) =>
        turnId != Guid.Empty && _summarizingTurnIds.TryAdd(turnId, 0);

    /// <summary>
    /// Releases a summarization claim (no-op if not claimed) and bumps <see cref="TranscriptGeneration"/>
    /// when a claim was actually held — an attempted summarize may have changed a turn's context summary.
    /// </summary>
    public void EndSummarizeTurn(Guid turnId)
    {
        if (_summarizingTurnIds.TryRemove(turnId, out _))
            BumpTranscriptGeneration();
    }

    /// <summary>Single-flight gate for host/MCP summarize pipelines on this session.</summary>
    public Task EnterSummarizeGateAsync(CancellationToken cancellationToken = default) =>
        _summarizeGate.WaitAsync(cancellationToken);

    /// <summary>Releases <see cref="EnterSummarizeGateAsync"/>.</summary>
    public void ExitSummarizeGate() => _summarizeGate.Release();

    public DysonAgentSessionConfig Config { get; }

    public string Mode { get; private set; }

    public string SystemPrompt { get; private set; }

    /// <summary>Composer worktree checkbox. Live; persisted via session meta.</summary>
    public bool WorktreeEnabled { get; set; }

    /// <summary>Absolute path of the session git worktree; null until created.</summary>
    public string? WorktreeAbsolutePath { get; set; }

    /// <summary>Worktree branch name (e.g. <c>dyson/{8-hex}</c>); null until created.</summary>
    public string? WorktreeBranch { get; set; }

    /// <summary>
    /// Registered work-directory checkout (not a session worktree). Git ensure/merge anchor.
    /// </summary>
    public string? RegisteredWorkDirectoryAbsolutePath { get; set; }

    /// <summary>Rebinds native workspace root (registered checkout vs session worktree).</summary>
    public virtual void RebindWorkDirectoryPath(string absolutePath) =>
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);

    /// <summary>
    /// Forks this session onto its own git worktree keyed by <see cref="PersistenceId"/>.
    /// Meta Agent Drone spawn calls this instead of copying the parent worktree.
    /// </summary>
    public async Task<VoidResult<string>> BindOwnWorktreeAsync(
        string registeredWorkDirectoryAbsolutePath,
        CancellationToken cancellationToken = default)
    {
        if (PersistenceId == Guid.Empty)
            return new VoidResult<string>("Session must be persisted before creating a worktree.");

        if (string.IsNullOrWhiteSpace(registeredWorkDirectoryAbsolutePath))
            return new VoidResult<string>("Registered work directory is required.");

        var ensured = await DysonSessionWorktree.EnsureAsync(
                registeredWorkDirectoryAbsolutePath, PersistenceId, cancellationToken)
            .ConfigureAwait(false);
        if (ensured.IsError)
            return new VoidResult<string>(ensured.Error);

        WorktreeEnabled = true;
        WorktreeAbsolutePath = ensured.Value.AbsolutePath;
        WorktreeBranch = ensured.Value.Branch;
        RegisteredWorkDirectoryAbsolutePath = Path.GetFullPath(registeredWorkDirectoryAbsolutePath);
        RebindWorkDirectoryPath(ensured.Value.AbsolutePath);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Set by <c>StartAsyncMetaAgentDrone</c> for the duration of that spawn.
    /// Null (direct <see cref="CreateChildAsync"/>) keeps the historical always-fork.
    /// </summary>
    internal static readonly AsyncLocal<bool?> MetaAgentDroneUseWorktree = new();

    /// <summary>
    /// Sibling of <see cref="MetaAgentDroneUseWorktree"/>. Set only when that flag is false
    /// and <c>existingWorktreePath</c> is non-empty. Does not change <see cref="CreateChildAsync"/>.
    /// </summary>
    internal static readonly AsyncLocal<string?> MetaAgentDroneExistingWorktreePath = new();

    /// <summary>
    /// <c>Isolate</c> forks via <see cref="BindOwnWorktreeAsync"/>. <c>Suppress</c> stays on the
    /// registered checkout: no branch, and completion does not merge.
    /// </summary>
    protected static (bool Isolate, bool Suppress) ResolveMetaAgentDroneWorktree(string agentMode)
    {
        if (!string.Equals(agentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
            return (false, false);

        // null or true → fork. Only an explicit false stays on the parent checkout.
        var suppress = MetaAgentDroneUseWorktree.Value == false;
        return (!suppress, suppress);
    }

    /// <summary>
    /// Suppress-path work directory: rebound checkout when set, otherwise <paramref name="registeredPath"/>.
    /// </summary>
    protected static string ResolveMetaAgentDroneSuppressWorkDirectory(string registeredPath)
    {
        var rebound = MetaAgentDroneExistingWorktreePath.Value;
        return string.IsNullOrWhiteSpace(rebound) ? registeredPath : rebound.Trim();
    }

    /// <summary>Suppress-path system suffix. Shared checkout unless a rebound path is set.</summary>
    protected static string MetaAgentDroneSuppressPromptBlock()
    {
        var rebound = MetaAgentDroneExistingWorktreePath.Value;
        return string.IsNullOrWhiteSpace(rebound)
            ? DysonAgentSystemPrompts.MetaAgentDroneSharedCheckoutPromptBlock
            : DysonAgentSystemPrompts.BuildMetaAgentDroneReboundCheckoutPrompt(rebound.Trim());
    }

    /// <summary>
    /// Bumped by <see cref="ApplyAgentMode"/> so OpenAI <c>prompt_cache_key</c> invalidates
    /// after a mid-session system-prompt rebuild (cache loss is intentional).
    /// </summary>
    public int SystemPromptGeneration { get; private set; }

    /// <summary>
    /// Bumps the prompt-cache generation (e.g. after custom MCP catalog merge/strip).
    /// </summary>
    public void BumpSystemPromptGeneration() => SystemPromptGeneration++;

    public DysonMcpPipeline McpPipeline { get; private set; }

    /// <summary>
    /// Rebuilds <see cref="Mode"/> / <see cref="SystemPrompt"/> and the MCP catalog for a
    /// mid-session mode switch (full rebuild so re-enabled tools return).
    /// No-op (no generation bump) when <paramref name="agentMode"/> matches current mode.
    /// Refuses per <see cref="DysonSessionPolicy.ValidateAgentModeChange"/>: a Meta Agent session keeps its mode,
    /// and no session switches into Meta Agent.
    /// </summary>
    public VoidResult<string> ApplyAgentMode(string agentMode, string? systemPromptSuffix = null)
    {
        if (string.IsNullOrWhiteSpace(agentMode))
            return new VoidResult<string>("Agent mode is required.");

        var allowed = DysonSessionPolicy.ValidateAgentModeChange(Mode, agentMode);
        if (allowed.IsError)
            return allowed;

        return ApplyAgentModeUnguarded(agentMode, systemPromptSuffix);
    }

    /// <summary>
    /// <see cref="ApplyAgentMode"/> without the Meta Agent lock. Harness-owned teardown only (the demo sandbox
    /// demotes its Meta root to Work so the normal delete path can remove it). Never a user-facing path.
    /// </summary>
    internal VoidResult<string> ApplyAgentModeUnguarded(string agentMode, string? systemPromptSuffix = null)
    {
        if (string.IsNullOrWhiteSpace(agentMode))
            return new VoidResult<string>("Agent mode is required.");

        var trimmed = agentMode.Trim();
        if (string.Equals(Mode, trimmed, StringComparison.OrdinalIgnoreCase))
            return VoidResult<string>.Success;

        var prompt = DysonAgentSystemPrompts.ForMode(trimmed, Config.CustomAgents);
        if (prompt.IsError)
            return new VoidResult<string>(prompt.Error);

        Mode = trimmed;
        _systemPromptSuffix = systemPromptSuffix;

        if (Config.ToolPolicy is not null)
        {
            Config.DisabledTools = DysonToolPolicyResolver.Resolve(
                Config.ToolPolicy, Mode, ResolveModelSlugId());
        }

        McpPipeline = DysonSessionToolsetBuilder.Build(
            Config,
            Mode,
            interAgentDepth: ComputeDepth(),
            omitRootTaskCompletionTools: Parent is not null,
            modelSlugId: ResolveModelSlugId(),
            discoveredCustomMcps: DiscoveredCustomMcpServerIds);
        SystemPrompt = ComposeSystemPrompt(prompt.Value);
        SystemPromptGeneration++;
        AppendLog($"mode → {Mode} (system prompt + toolset rebuilt)");
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Rebuilds <see cref="SystemPrompt"/> from current <see cref="Mode"/> + suffix + plugin
    /// block without changing mode or the tool catalog. Bumps <see cref="SystemPromptGeneration"/>.
    /// </summary>
    public VoidResult<string> ReplaceSystemPromptSuffix(string? systemPromptSuffix)
    {
        var prompt = DysonAgentSystemPrompts.ForMode(Mode, Config.CustomAgents);
        if (prompt.IsError)
            return new VoidResult<string>(prompt.Error);

        _systemPromptSuffix = systemPromptSuffix;
        SystemPrompt = ComposeSystemPrompt(prompt.Value);
        SystemPromptGeneration++;
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Root Meta Agent or its voice sidecar. Non-null turns voice mode on.
    /// Rebuilds the prompt and replaces the tool catalog. No-op when <paramref name="voice"/> is already set.
    /// On a Meta session, also calls <see cref="VoiceSidecar"/>.<see cref="SetVoiceMode"/>.
    /// Not persisted.
    /// </summary>
    public VoidResult<string> SetVoiceMode(DysonVoiceMode? voice)
    {
        var sidecar = DysonSessionPolicy.IsVoiceSidecar(Mode);
        if (!sidecar && (Parent is not null || !DysonSessionPolicy.IsMetaAgent(Mode)))
            return new VoidResult<string>("Voice mode is only for the root Meta Agent session.");

        if (ReferenceEquals(Config.Voice, voice))
        {
            if (!sidecar)
                VoiceSidecar?.SetVoiceMode(voice);
            return VoidResult<string>.Success;
        }

        var prompt = DysonAgentSystemPrompts.ForMode(Mode, Config.CustomAgents);
        if (prompt.IsError)
            return new VoidResult<string>(prompt.Error);

        Config.Voice = voice;
        McpPipeline = DysonSessionToolsetBuilder.Build(
            Config,
            Mode,
            interAgentDepth: ComputeDepth(),
            omitRootTaskCompletionTools: Parent is not null,
            modelSlugId: ResolveModelSlugId(),
            discoveredCustomMcps: DiscoveredCustomMcpServerIds);
        SystemPrompt = ComposeSystemPrompt(prompt.Value);
        SystemPromptGeneration++;
        AppendLog(voice is null ? "voice mode off" : "voice mode on");
        if (!sidecar)
            VoiceSidecar?.SetVoiceMode(voice);
        return VoidResult<string>.Success;
    }

    /// <summary>Cached sidecar memory text (empty when none). Injected by <see cref="ComposeSystemPrompt"/>.</summary>
    public string VoiceSidecarMemory => _voiceSidecarMemory;

    /// <summary>
    /// Stores sidecar memory and rebuilds the system prompt the same way <see cref="SetVoiceMode"/> does.
    /// </summary>
    public void SetVoiceSidecarMemory(string? content)
    {
        _voiceSidecarMemory = content ?? "";
        var prompt = DysonAgentSystemPrompts.ForMode(Mode, Config.CustomAgents);
        if (prompt.IsError)
            return;

        SystemPrompt = ComposeSystemPrompt(prompt.Value);
        SystemPromptGeneration++;
    }

    private string ComposeSystemPrompt(string directive) =>
        DysonAgentSystemPrompts.WithVoiceSidecarMemory(
            DysonAgentSystemPrompts.JoinSystemPromptSuffix(
                DysonAgentSystemPrompts.WithBrowser(
                    DysonAgentSystemPrompts.WithVoice(directive, Mode, Config.Voice is not null),
                    Mode,
                    CatalogHasBrowserTool()),
                _systemPromptSuffix,
                DysonAgentSystemPrompts.BuildA2uiSkillBlock(
                    Mode, McpPipeline.Tools.ContainsKey("RenderA2ui"), _systemPromptSuffix),
                DysonAgentSystemPrompts.BuildPluginInstructionBlock(Config))!,
            Mode,
            _voiceSidecarMemory);

    private bool CatalogHasBrowserTool()
    {
        foreach (var tool in DysonMcpPipeline.CreateBrowserTools())
        {
            if (McpPipeline.Tools.ContainsKey(tool.Name))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Stores the current presentation snapshot and rewrites <c>RenderHtmlVisualization</c>
    /// when that tool is in the catalog. Does not bump <see cref="SystemPromptGeneration"/>.
    /// </summary>
    public void ApplyUiTheme(DysonUiThemeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Config.UiTheme = snapshot;
        McpPipeline.ApplyVisualizationTheme(snapshot);
    }

    public DysonAgentProvider Provider
    {
        get => field;
        set => field = value ?? throw new ArgumentNullException(nameof(value));
    }

    private readonly object _modelGate = new();
    private (DysonAgentProvider Provider, int? SlugDefaultMaxTargetContextTokens)? _pendingModel;

    /// <summary>
    /// The user's current model selection: a switch picked mid-turn that the next provider request has not
    /// applied yet, else <see cref="Provider"/>. UI pickers read this so a mid-turn pick shows at once.
    /// </summary>
    public DysonAgentProvider SelectedProvider
    {
        get
        {
            lock (_modelGate)
                return _pendingModel?.Provider ?? Provider;
        }
    }

    /// <summary>
    /// Switches the session model. Safe from any thread. Idle: swaps <see cref="Provider"/> and
    /// <see cref="SlugDefaultMaxTargetContextTokens"/> now. While a prompt is in flight the running request is
    /// left alone; the switch lands at the next provider request of the same turn (<see cref="ApplyPendingModel"/>)
    /// or when the prompt ends, whichever comes first. A later pick replaces an unapplied one.
    /// </summary>
    public VoidResult<string> SetModel(DysonAgentProvider provider, int? slugDefaultMaxTargetContextTokens)
    {
        ArgumentNullException.ThrowIfNull(provider);
        // Same provider kind only (as between turns): the session type owns the wire client.
        if (provider.GetType() != Provider.GetType())
            return new VoidResult<string>("Start a new session to switch provider kind");

        lock (_modelGate)
        {
            _pendingModel = (provider, slugDefaultMaxTargetContextTokens);
            if (_inFlightPromptStack.Count == 0)
                ApplyPendingModelLocked();
        }

        ModelChanged?.Invoke(this, EventArgs.Empty);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Raised outside the model gate after <see cref="SetModel"/> and after a pending pick is applied, so labels
    /// that read <see cref="SelectedProvider"/> / <see cref="Provider"/> can refresh.
    /// </summary>
    public event EventHandler? ModelChanged;

    /// <summary>
    /// Request boundary: applies a pending <see cref="SetModel"/> pick so the next request resolves model, client,
    /// endpoint, effort and context limit from one provider. True when the provider changed.
    /// </summary>
    protected internal bool ApplyPendingModel()
    {
        bool applied;
        lock (_modelGate)
            applied = ApplyPendingModelLocked();
        if (applied)
            ModelChanged?.Invoke(this, EventArgs.Empty);
        return applied;
    }

    /// <summary>
    /// <c>ChangeSubagentAIModel</c>: switches a direct child's model and/or effort through <see cref="SetModel"/>
    /// (a fresh provider, so slug and effort land together). Idle or terminal child: applied now. Busy child: lands
    /// at its next provider request; the in-flight request is never cancelled. Stopped children are refused.
    /// Persists the child row's slug and effort at once.
    /// </summary>
    public async Task<Result<DysonChangeSubagentModelOutcome, string>> ChangeSubagentModelAsync(
        int subagentId,
        string? modelSlug,
        string? reasoningEffort,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSubagent(subagentId, out var child))
            return Result<DysonChangeSubagentModelOutcome, string>.AsError($"Unknown subagentId {subagentId}.");

        if (child.Status == DysonSessionStatus.Stopped)
        {
            return Result<DysonChangeSubagentModelOutcome, string>.AsError(
                $"Subagent #{subagentId} is stopped; model change has no effect.");
        }

        var slug = string.IsNullOrWhiteSpace(modelSlug) ? null : modelSlug.Trim();
        var effort = OpenAiCompatibleAgentProvider.NormalizeReasoningEffort(reasoningEffort);
        if (slug is null && effort is null)
        {
            return Result<DysonChangeSubagentModelOutcome, string>.AsError(
                "ChangeSubagentAIModel: modelSlug or reasoningEffort is required.");
        }

        if (child.SelectedProvider is not OpenAiCompatibleAgentProvider current)
        {
            return Result<DysonChangeSubagentModelOutcome, string>.AsError(
                "ChangeSubagentAIModel is not supported for this provider kind.");
        }

        var resolved = await ResolveSwitchProviderAsync(current, slug, effort, cancellationToken)
            .ConfigureAwait(false);
        if (resolved.IsError)
            return Result<DysonChangeSubagentModelOutcome, string>.AsError(resolved.Error);

        var next = resolved.Value;
        if (next.SlugId == current.SlugId
            && string.Equals(next.Slug, current.Slug, StringComparison.Ordinal)
            && string.Equals(next.ReasoningEffort, current.ReasoningEffort, StringComparison.Ordinal))
        {
            return Result<DysonChangeSubagentModelOutcome, string>.AsValue(ChangeOutcome(child, current, "unchanged"));
        }

        var appliedResult = await child.ApplyProviderAsync(next, cancellationToken).ConfigureAwait(false);
        if (appliedResult.IsError)
            return Result<DysonChangeSubagentModelOutcome, string>.AsError(appliedResult.Error);

        var applied = ReferenceEquals(child.Provider, next) ? "now" : "nextToolRound";
        AppendLog($"changed subagent {child.Id} model to {FormatSubagentModelLabel(next)} (effort {next.ReasoningEffort ?? "default"}, {applied})");
        return Result<DysonChangeSubagentModelOutcome, string>.AsValue(ChangeOutcome(child, next, applied));
    }

    /// <summary>
    /// <see cref="SetModel"/> plus persist slug/effort. Extracted from <see cref="ChangeSubagentModelAsync"/>.
    /// </summary>
    internal async Task<VoidResult<string>> ApplyProviderAsync(DysonAgentProvider provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var set = SetModel(provider, provider is OpenAiCompatibleAgentProvider oai
            ? oai.DefaultMaxTargetContextTokens
            : SlugDefaultMaxTargetContextTokens);
        if (set.IsError)
            return set;

        // ponytail: the persist is a separate await from SetModel; a racing UI pick can leave the row one pick
        // behind memory until the next pick or reload. Upgrade path: one per-session async gate around both.
        if ((SessionStore ?? Parent?.SessionStore) is { } store && PersistenceId != Guid.Empty
            && provider is OpenAiCompatibleAgentProvider next)
        {
            var persist = await store.UpdateSessionMetaAsync(
                    new DysonSessionMetaUpdate
                    {
                        SessionId = PersistenceId,
                        ModelSlugId = next.SlugId,
                        ClearModelSlug = next.SlugId is null,
                        UpdateReasoningEffort = true,
                        ReasoningEffort = next.ReasoningEffort,
                    },
                    ct)
                .ConfigureAwait(false);
            if (persist.IsError)
                return persist;
        }

        return VoidResult<string>.Success;
    }

    private static DysonChangeSubagentModelOutcome ChangeOutcome(
        DysonAgentSession child,
        OpenAiCompatibleAgentProvider provider,
        string applied) =>
        new(
            child.Id,
            child.PersistenceId,
            provider.Slug,
            provider.ReasoningEffort,
            FormatSubagentModelLabel(provider),
            applied);

    /// <summary>
    /// Fresh provider for <see cref="ChangeSubagentModelAsync"/>: a non-null <paramref name="modelSlug"/> resolves
    /// that slug (null effort = slug default); else <paramref name="current"/> copied with the new effort.
    /// The base supports no provider kind; OpenAI-compatible sessions override.
    /// </summary>
    internal virtual Task<Result<OpenAiCompatibleAgentProvider, string>> ResolveSwitchProviderAsync(
        OpenAiCompatibleAgentProvider current,
        string? modelSlug,
        string? reasoningEffort,
        CancellationToken cancellationToken) =>
        Task.FromResult(modelSlug is null
            ? Result<OpenAiCompatibleAgentProvider, string>.AsValue(current.WithReasoningEffort(reasoningEffort))
            : Result<OpenAiCompatibleAgentProvider, string>.AsError(
                "ChangeSubagentAIModel is not supported for this provider kind."));

    /// <summary>
    /// Agent Behavior default provider for this session's own mode, read live from settings when the
    /// session has a model store (null = unset or unsupported). Used to push the Meta Sidecar setting onto live sidecars.
    /// </summary>
    internal virtual Task<DysonAgentProvider?> ResolveOwnModeDefaultProviderAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Config.TryGetSubagentDefaultProvider(Mode));

    private bool ApplyPendingModelLocked()
    {
        if (_pendingModel is not { } pending)
            return false;

        _pendingModel = null;
        if (ReferenceEquals(pending.Provider, Provider))
            return false;

        Provider = pending.Provider;
        SlugDefaultMaxTargetContextTokens = pending.SlugDefaultMaxTargetContextTokens;
        if (_inFlightPromptStack.Count > 0)
            AppendLog($"model: switched mid-turn to {FormatSubagentModelLabel(pending.Provider) ?? pending.Provider.GetType().Name}");
        return true;
    }

    /// <summary>
    /// Direct children. Each read copies the list so UI enumeration cannot race unregister.
    /// </summary>
    // ponytail: per-read array; cache the snapshot if drone counts make this alloc hot
    public IReadOnlyList<DysonAgentSession> SubSessions
    {
        get
        {
            lock (_subSessionsGate)
                return _subSessions.ToArray();
        }
    }

    /// <summary>Parent lookup for Wait/Inspect/Stop. Keyed by subagent Id.</summary>
    protected Dictionary<int, DysonAgentSession> SubagentsById { get; } = new();

    protected int AllocateSubagentId() => Interlocked.Increment(ref _nextSubagentId);

    /// <summary>
    /// Assigns a unique subagent Id (≥ 1), sets <see cref="Parent"/>, then registers the child in
    /// <see cref="SubSessions"/> and <see cref="SubagentsById"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Child is already registered.</exception>
    protected void RegisterSubagent(DysonAgentSession child)
    {
        ArgumentNullException.ThrowIfNull(child);

        lock (_subSessionsGate)
        {
            if (child.Id != 0 || SubagentsById.ContainsValue(child) || _subSessions.Contains(child))
                throw new InvalidOperationException("Subagent is already registered.");

            var id = AllocateSubagentId();
            child.Id = id;
            child.Parent = this;
            ApplyChildStructuralGates(child);
            SubagentsById[id] = child;
            _subSessions.Add(child);
        }

        SubagentSpawned?.Invoke(this, child);
    }

    /// <summary>
    /// Re-links a previously persisted child into <see cref="SubSessions"/> / <see cref="SubagentsById"/>
    /// using the child's existing runtime <see cref="Id"/> (from DB <c>RuntimeId</c>).
    /// Does not raise <see cref="SubagentSpawned"/> — hosts register explicitly after load.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Child id &lt; 1, or id/instance already registered to a different session.
    /// </exception>
    public void RestoreRegisteredSubagent(DysonAgentSession child)
    {
        ArgumentNullException.ThrowIfNull(child);

        if (child.IsVoiceSidecar)
            return;

        if (child.Id < 1)
            throw new InvalidOperationException("Restored subagent must already have RuntimeId ≥ 1.");

        lock (_subSessionsGate)
        {
            if (SubagentsById.TryGetValue(child.Id, out var existingById))
            {
                if (!ReferenceEquals(existingById, child))
                {
                    throw new InvalidOperationException(
                        $"Subagent id {child.Id} is already registered to a different session.");
                }

                child.Parent = this;
                ApplyChildStructuralGates(child);
                BumpNextSubagentId(child.Id);
                return;
            }

            if (SubagentsById.ContainsValue(child) || _subSessions.Contains(child))
                throw new InvalidOperationException("Subagent is already registered under a different id.");

            child.Parent = this;
            ApplyChildStructuralGates(child);
            SubagentsById[child.Id] = child;
            _subSessions.Add(child);
            BumpNextSubagentId(child.Id);
        }
    }

    /// <summary>
    /// Rebuilds <see cref="SubSessions"/> / <see cref="SubagentsById"/> from persisted child rows, recursively
    /// (depth cap <see cref="RosterMaxDepth"/>). The next subagent id is always bumped past the largest persisted
    /// <c>RuntimeId</c>, even when a child fails to load. Already registered children are reused, so a repeat call is
    /// a no-op. <paramref name="loadChild"/> loads one child by persistence id (the host's load path, without
    /// re-entering a non-reentrant gate); <paramref name="onRestored"/> lets the host register it. Per-child failures
    /// are skipped and returned as one joined error. A row whose <c>RuntimeId</c> is already taken by a different session
    /// (duplicate ids written before the next-id bump existed) is skipped without loading and logged. When
    /// <paramref name="runReportWatch"/> is true (hosts that consume <see cref="InterruptEnqueued"/>), the restore-time
    /// report watch runs per child only while this session is Active, so restoring an Interrupted drone does not wake it
    /// with its workers' restart reports. The watch is idempotent (an accepted synthetic report is not re-sent).
    /// </summary>
    /// <remarks>ponytail: eager whole-tree load (one host load per descendant); lazy per-node load is the upgrade if big trees open slowly.</remarks>
    public Task<VoidResult<string>> HydratePersistedChildrenAsync(
        Func<Guid, CancellationToken, Task<Result<DysonAgentSession, string>>> loadChild,
        Action<DysonAgentSession>? onRestored,
        bool runReportWatch = true,
        CancellationToken cancellationToken = default) =>
        HydratePersistedChildrenAsync(loadChild, onRestored, runReportWatch, depth: 0, cancellationToken);

    private async Task<VoidResult<string>> HydratePersistedChildrenAsync(
        Func<Guid, CancellationToken, Task<Result<DysonAgentSession, string>>> loadChild,
        Action<DysonAgentSession>? onRestored,
        bool runReportWatch,
        int depth,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(loadChild);
        if (SessionStore is null || PersistenceId == Guid.Empty || depth >= RosterMaxDepth)
            return VoidResult<string>.Success;

        var listed = await SessionStore.ListChildSessionsAsync(PersistenceId, cancellationToken)
            .ConfigureAwait(false);
        if (listed.IsError)
            return VoidResult<string>.AsError(listed.Error);

        var rows = listed.Value
            .Where(r => r.RuntimeId >= 1 && !DysonSessionPolicy.IsVoiceSidecar(r.AgentMode))
            .ToArray();
        if (rows.Length > 0)
            BumpNextSubagentId(rows.Max(r => r.RuntimeId));

        var errors = new List<string>();
        foreach (var row in rows)
        {
            try
            {
                DysonAgentSession child;
                var alreadyRegistered = TryGetSubagent(row.RuntimeId, out var registered);
                if (alreadyRegistered)
                {
                    if (registered.PersistenceId != row.Id)
                    {
                        AppendLog($"restore: skipped subagent '{row.Title ?? row.Id.ToString()}' ({row.Id}): id {row.RuntimeId} is already taken by {registered.PersistenceId}");
                        continue;
                    }

                    child = registered;
                }
                else
                {
                    var loaded = await loadChild(row.Id, cancellationToken).ConfigureAwait(false);
                    if (loaded.IsError)
                    {
                        errors.Add($"Failed to restore subagent '{row.Title ?? row.Id.ToString()}': {loaded.Error}");
                        continue;
                    }

                    child = loaded.Value;
                }

                RestoreRegisteredSubagent(child);
                onRestored?.Invoke(child);

                // Grandchildren first: the watch's IsAwaitingDescendants must see the real subtree.
                var nested = await child
                    .HydratePersistedChildrenAsync(loadChild, onRestored, runReportWatch, depth + 1, cancellationToken)
                    .ConfigureAwait(false);
                if (nested.IsError)
                    errors.Add(nested.Error);

                // Only under an Active parent: an Interrupted drone is not woken on every restart by its workers'
                // restart reports (they stay Interrupted and resumable; the drone sees them via ListSubagents /
                // WaitForSubagent once messaged).
                // An already linked live child is re-checked only when terminal (the synthetic report is idempotent),
                // so a runtime-only first load is still reported once and an idle Active child is not re-reminded.
                if (runReportWatch && Status == DysonSessionStatus.Active && (!alreadyRegistered || child.IsTerminal))
                    await child.ApplyChildReportWatchAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // RestoreRegisteredSubagent throws only on invariant breaks (id clash); skip that child.
                errors.Add($"Failed to restore subagent '{row.Title ?? row.Id.ToString()}': {ex.Message}");
            }
        }

        return errors.Count == 0
            ? VoidResult<string>.Success
            : VoidResult<string>.AsError(string.Join("; ", errors));
    }

    /// <summary>
    /// Ensures the next <see cref="AllocateSubagentId"/> is strictly greater than <paramref name="seenId"/>.
    /// </summary>
    private void BumpNextSubagentId(int seenId)
    {
        int snapshot;
        do
        {
            snapshot = Volatile.Read(ref _nextSubagentId);
            if (snapshot >= seenId)
                return;
        } while (Interlocked.CompareExchange(ref _nextSubagentId, seenId, snapshot) != snapshot);
    }

    /// <summary>
    /// Subagents finish via <c>SubmitSubagentReport</c>; hide root CompleteTask flow tools from their catalog.
    /// Re-applies mode denylist after structural Ensure* so policy stays authoritative.
    /// </summary>
    private static void ApplyChildStructuralGates(DysonAgentSession child)
    {
        DysonSessionToolsetBuilder.OmitRootTaskCompletionTools(child.McpPipeline);
        child.McpPipeline.ConfigureInterAgentTools(child.ComputeDepth());
        DysonSessionToolsetBuilder.ReapplyDisabledTools(
            child.McpPipeline, child.Config, child.Mode, child.ResolveModelSlugId(),
            child.DiscoveredCustomMcpServerIds);
        child.Config.CustomMcpHost?.AttachSession(child);
        child.Config.PluginMcpHost?.AttachSession(child);
    }

    public bool TryGetSubagent(int subagentId, out DysonAgentSession child)
    {
        lock (_subSessionsGate)
            return SubagentsById.TryGetValue(subagentId, out child!);
    }

    /// <summary>
    /// Drops a direct child from <see cref="SubagentsById"/> / <see cref="SubSessions"/>
    /// after <c>DeleteMetaAgent</c> (or equivalent) removed its row.
    /// </summary>
    public bool UnregisterSubagent(int subagentId)
    {
        lock (_subSessionsGate)
        {
            if (!SubagentsById.Remove(subagentId, out var child))
                return false;

            _subSessions.Remove(child);
            child.Parent = null;
            return true;
        }
    }

    /// <summary>
    /// Drops a child <see cref="CreateChildAsync"/> already registered when a later step fails.
    /// A worktree this child owns is removed and its columns cleared so delete is not refused.
    /// An inherited parent worktree is not removed. Cleanup errors are ignored.
    /// </summary>
    protected async Task AbandonRegisteredChildAsync(
        DysonAgentSession child,
        CancellationToken cancellationToken)
    {
        var persisted = child.PersistenceId;
        var worktreePath = child.WorktreeAbsolutePath;
        var ownsWorktree = persisted != Guid.Empty
            && !string.IsNullOrWhiteSpace(worktreePath)
            && string.Equals(
                child.WorktreeBranch,
                DysonSessionWorktree.FormatBranch(persisted),
                StringComparison.Ordinal);

        UnregisterSubagent(child.Id);

        if (ownsWorktree)
        {
            var anchor = child.RegisteredWorkDirectoryAbsolutePath;
            if (string.IsNullOrWhiteSpace(anchor))
                anchor = RegisteredWorkDirectoryAbsolutePath;
            if (!string.IsNullOrWhiteSpace(anchor))
                await DysonSessionWorktree.RemoveAsync(anchor, worktreePath!, force: true, cancellationToken)
                    .ConfigureAwait(false);
        }

        if (SessionStore is null || persisted == Guid.Empty)
            return;

        if (!string.IsNullOrWhiteSpace(worktreePath))
        {
            await SessionStore.UpdateSessionMetaAsync(
                    new DysonSessionMetaUpdate
                    {
                        SessionId = persisted,
                        UpdateWorktreeEnabled = true,
                        WorktreeEnabled = false,
                        UpdateWorktreeLocation = true,
                        WorktreeAbsolutePath = null,
                        WorktreeBranch = null,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await SessionStore.DeleteSessionAsync(persisted, cancellationToken).ConfigureAwait(false);
    }

    // ponytail: depth guard so a ParentSessionId cycle in bad data cannot recurse forever; raise if real trees go deeper.
    private const int RosterMaxDepth = 8;

    // ponytail: descendant lastReport is a one-line preview so the pre-dispatch roster stays cheap; full text is in that agent's log.
    internal const int RosterDescendantReportChars = 200;

    /// <summary>
    /// JSON array of direct children for the <c>ListSubagents</c> MCP tool
    /// (<c>subagentId</c>, <c>persistenceId</c>, <c>agentMode</c>, <c>title</c>, <c>status</c>, optional <c>modelLabel</c>,
    /// <c>children</c> — the same shape, recursively, for the whole descendant tree).
    /// </summary>
    public Task<string> FormatListSubagentsJsonAsync(CancellationToken cancellationToken = default) =>
        FormatChildRosterJsonAsync(includeReports: false, cancellationToken);

    /// <summary>
    /// JSON roster for <c>ListSubagents</c> / <c>ListMetaAgentDrones</c>, mapped from <see cref="GetChildRosterAsync"/>
    /// (persisted reports loaded when <paramref name="includeReports"/>). When <paramref name="includeReports"/> is false the
    /// shape matches <see cref="FormatListSubagentsJsonAsync"/>. When true, adds <c>kind</c>, <c>worktreeBranch</c>,
    /// <c>lastReport</c> (descendants: one-line preview), and <c>finishedAt</c> (plain, stable — no notices).
    /// The live-only <see cref="DysonRosterNode.LatestStep"/> and todo counts are not part of this JSON.
    /// </summary>
    public async Task<string> FormatChildRosterJsonAsync(
        bool includeReports,
        CancellationToken cancellationToken = default)
    {
        var roster = await GetChildRosterAsync(includeReports, loadPersistedReports: true, cancellationToken)
            .ConfigureAwait(false);
        return JsonSerializer.Serialize(roster.Select(n => ProjectRosterNode(n, includeReports, 0)).ToList());
    }

    /// <summary>
    /// Typed child roster. Top level is the live <see cref="SubSessions"/> ordered by subagent id. Each node nests its
    /// descendants under <see cref="DysonRosterNode.Children"/>: loaded agents report live state (incl. latest step title and
    /// todo counts), unloaded ones (e.g. after restart) their persisted row; deleted rows and voice sidecars are gone;
    /// depth is capped at <see cref="RosterMaxDepth"/>. Persisted nodes load the full session (branch, last report, finish time)
    /// only when <paramref name="includeReports"/> and <paramref name="loadPersistedReports"/> are both true.
    /// </summary>
    // ponytail: the remote (mobile) path passes loadPersistedReports: false, so persisted nodes carry no report/activity there;
    // upgrade path: a slim repository projection instead of GetFullSessionAsync.
    public async Task<IReadOnlyList<DysonRosterNode>> GetChildRosterAsync(
        bool includeReports,
        bool loadPersistedReports,
        CancellationToken cancellationToken = default)
    {
        var loadPersisted = includeReports && loadPersistedReports;
        var items = new List<DysonRosterNode>();
        foreach (var c in SubSessions.OrderBy(c => c.Id))
            items.Add(await ProjectLiveRosterNodeAsync(c, loadPersisted, 0, cancellationToken).ConfigureAwait(false));

        return items;
    }

    private async Task<DysonRosterNode> ProjectLiveRosterNodeAsync(
        DysonAgentSession c,
        bool loadPersisted,
        int depth,
        CancellationToken cancellationToken)
    {
        var children = await ProjectRosterDescendantsAsync(
                c.SubSessions, c.PersistenceId, loadPersisted, depth + 1, cancellationToken)
            .ConfigureAwait(false);
        var todos = c.Todos;
        var turns = c.Turns;
        return new DysonRosterNode(
            c.Id,
            c.PersistenceId,
            c.Mode,
            c.DisplayTitle,
            c.Status,
            RosterModelLabel(c),
            c.WorktreeBranch,
            c.LastReportSummary,
            c.IsTerminal ? RosterFinishedAt(c) : null,
            DysonReasoningHistoryUi.TryGetLatestStepTitle(LastTurnOrNull(turns)),
            todos.Count(t => t.Status == DysonSessionTodoStatus.Complete),
            todos.Count,
            children);
    }

    /// <summary>Own model label, else the nearest ancestor's (a child inherits its parent's model when it has no label of its own).</summary>
    private static string? RosterModelLabel(DysonAgentSession c)
    {
        for (var s = c; s is not null; s = s.Parent)
        {
            if (FormatSubagentModelLabel(s.SelectedProvider) is { } label)
                return label;
        }

        return null;
    }

    /// <summary>Last turn of a live list another thread may be trimming (RemoveAll): a lost race reads as no turn.</summary>
    private static DysonAgentTurn? LastTurnOrNull(IReadOnlyList<DysonAgentTurn> turns)
    {
        try
        {
            return turns.Count > 0 ? turns[^1] : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private async Task<DysonRosterNode> ProjectPersistedRosterNodeAsync(
        DysonSessionSummary row,
        bool loadPersisted,
        int depth,
        CancellationToken cancellationToken)
    {
        string? branch = null;
        string? report = null;
        DateTime? finishedAt = null;
        if (loadPersisted && SessionStore is not null)
        {
            // ponytail: full aggregate load per unloaded descendant; add a slim repository projection if rosters get slow.
            var full = await SessionStore.GetFullSessionAsync(row.Id, cancellationToken).ConfigureAwait(false);
            if (full.IsSuccess)
            {
                branch = full.Value.Session.WorktreeBranch;
                report = LastStatusReason(full.Value.Logs, stoppedOnly: false);
                if (row.Status is DysonSessionStatus.Completed or DysonSessionStatus.Stopped
                    or DysonSessionStatus.Failed or DysonSessionStatus.Blocked or DysonSessionStatus.Interrupted)
                    finishedAt = full.Value.Turns.Max(t => t.CompletedUtc);
            }
        }

        var children = await ProjectRosterDescendantsAsync([], row.Id, loadPersisted, depth + 1, cancellationToken)
            .ConfigureAwait(false);
        return new DysonRosterNode(
            row.RuntimeId, row.Id, row.AgentMode, row.Title, row.Status, null, branch, report, finishedAt, null, 0, 0, children);
    }

    /// <summary>
    /// Children of one roster node: live instances where loaded, persisted rows otherwise, ordered by subagent id.
    /// </summary>
    private async Task<List<DysonRosterNode>> ProjectRosterDescendantsAsync(
        IReadOnlyList<DysonAgentSession> live,
        Guid parentPersistenceId,
        bool loadPersisted,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth >= RosterMaxDepth)
            return [];

        IReadOnlyList<DysonSessionSummary>? rows = null;
        if (SessionStore is not null && parentPersistenceId != Guid.Empty)
        {
            var listed = await SessionStore.ListChildSessionsAsync(parentPersistenceId, cancellationToken)
                .ConfigureAwait(false);
            if (listed.IsSuccess)
                rows = listed.Value;
        }

        var nodes = new List<(int Id, DysonRosterNode Node)>();
        foreach (var c in live)
        {
            if (c.IsVoiceSidecar)
                continue;

            // A deleted row is gone from the store; a still-spawning child has no row yet.
            if (rows is null || c.PersistenceId == Guid.Empty || rows.Any(r => r.Id == c.PersistenceId))
                nodes.Add((c.Id, await ProjectLiveRosterNodeAsync(c, loadPersisted, depth, cancellationToken).ConfigureAwait(false)));
        }

        if (rows is not null)
        {
            foreach (var row in rows)
            {
                if (row.RuntimeId < 1
                    || DysonSessionPolicy.IsVoiceSidecar(row.AgentMode)
                    || live.Any(c => c.PersistenceId == row.Id))
                    continue;

                nodes.Add((row.RuntimeId, await ProjectPersistedRosterNodeAsync(row, loadPersisted, depth, cancellationToken).ConfigureAwait(false)));
            }
        }

        return nodes.OrderBy(n => n.Id).Select(n => n.Node).ToList();
    }

    /// <summary>Maps a typed node back to the anonymous JSON shape of <see cref="FormatChildRosterJsonAsync"/> (property order is part of the contract).</summary>
    private static object ProjectRosterNode(DysonRosterNode f, bool includeReports, int depth)
    {
        var children = f.Children.Select(c => ProjectRosterNode(c, includeReports, depth + 1)).ToList();
        var status = f.Status.ToString();
        if (!includeReports)
        {
            return new
            {
                subagentId = f.SubagentId,
                persistenceId = f.PersistenceId,
                agentMode = f.AgentMode,
                title = f.Title,
                status,
                modelLabel = f.ModelLabel,
                children,
            };
        }

        return new
        {
            subagentId = f.SubagentId,
            persistenceId = f.PersistenceId,
            agentMode = f.AgentMode,
            title = f.Title,
            status,
            modelLabel = f.ModelLabel,
            kind = RosterKind(f.AgentMode),
            worktreeBranch = string.Equals(f.AgentMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase)
                ? null
                : f.WorktreeBranch,
            lastReport = depth == 0 ? f.LastReport : RosterReportPreview(f.LastReport),
            finishedAt = f.FinishedAt,
            children,
        };
    }

    /// <summary>Whitespace collapsed to one line, cut at <see cref="RosterDescendantReportChars"/> with an ellipsis.</summary>
    internal static string? RosterReportPreview(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;

        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= RosterDescendantReportChars
            ? line
            : line[..RosterDescendantReportChars].TrimEnd() + "…";
    }

    private static string RosterKind(string mode)
    {
        if (string.Equals(mode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
            return "drone";
        if (string.Equals(mode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
            return "explore";
        return "other";
    }

    private static DateTime? RosterFinishedAt(DysonAgentSession child)
    {
        DateTime? latest = null;
        foreach (var turn in child.Turns)
        {
            if (turn.CompletedUtc is { } completed && (latest is null || completed > latest))
                latest = completed;
        }

        return latest;
    }

    private static string? FormatSubagentModelLabel(DysonAgentProvider? provider) =>
        provider switch
        {
            OpenAiCompatibleAgentProvider oai =>
                $"{oai.DisplayAlias} · {oai.ProviderDisplayName} / {oai.Slug}",
            _ => null,
        };

    public void EnqueueInterrupt(DysonAgentInterrupt interrupt)
    {
        ArgumentNullException.ThrowIfNull(interrupt);
        _interrupts.Enqueue(interrupt);
        _interruptSignal.Release();
        InterruptEnqueued?.Invoke(this, interrupt);
    }

    /// <summary>Raised after each <see cref="EnqueueInterrupt"/> (host auto-turn / cards).</summary>
    public event EventHandler<DysonAgentInterrupt>? InterruptEnqueued;

    /// <summary>Raised after <see cref="RegisterSubagent"/> (host session registry).</summary>
    public event EventHandler<DysonAgentSession>? SubagentSpawned;

    /// <summary>
    /// Raised once when <see cref="PersistenceId"/> changes from <see cref="Guid.Empty"/> to a real id.
    /// </summary>
    public event EventHandler? PersistenceIdAssigned;

    /// <summary>Raised when <see cref="Status"/> actually changes (outside <c>_terminalGate</c>).</summary>
    public event EventHandler<DysonSessionStatusChangedEventArgs>? StatusChanged;

    /// <summary>Raised when inbound parent events or root AskQuestion / PromptUserDialog pending state changes (UI).</summary>
    public event EventHandler? ParentEventsChanged;

    public bool TryDequeueInterrupt(out DysonAgentInterrupt interrupt)
    {
        if (!_interrupts.TryDequeue(out interrupt!))
            return false;

        // Keep signal count aligned when draining without WaitForInterruptAsync.
        _ = _interruptSignal.Wait(0);
        return true;
    }

    /// <summary>
    /// Waits for the next interrupt on this session's queue.
    /// Concrete <see cref="WaitForNotifyAsync"/> implementations should prefer draining this
    /// queue (e.g. map to a <c>DysonSubagentInterruptEvent</c>) so Work sees completions
    /// without busy-polling.
    /// </summary>
    public async Task<Result<DysonAgentInterrupt, string>> WaitForInterruptAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _interruptSignal.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Result<DysonAgentInterrupt, string>.AsError("Wait for interrupt was cancelled.");
        }

        if (_interrupts.TryDequeue(out var interrupt))
            return Result<DysonAgentInterrupt, string>.AsValue(interrupt);

        return Result<DysonAgentInterrupt, string>.AsError(
            "Interrupt signal received but queue was empty.");
    }

    protected void NotifySubagentCompleted(int subagentId, string? summary, Guid? persistenceId = null) =>
        NotifySubagentTerminal(DysonAgentInterruptKind.SubagentCompleted, subagentId, summary, persistenceId);

    protected void NotifySubagentStopped(int subagentId, string? summary, Guid? persistenceId = null) =>
        NotifySubagentTerminal(DysonAgentInterruptKind.SubagentStopped, subagentId, summary, persistenceId);

    protected void NotifySubagentFailed(int subagentId, string? summary, Guid? persistenceId = null) =>
        NotifySubagentTerminal(DysonAgentInterruptKind.SubagentFailed, subagentId, summary, persistenceId);

    protected void NotifySubagentBlocked(int subagentId, string? summary, Guid? persistenceId = null) =>
        NotifySubagentTerminal(DysonAgentInterruptKind.SubagentBlocked, subagentId, summary, persistenceId);

    // Tracked before the enqueue: the host may start the report turn (and mark it delivered) synchronously.
    private void NotifySubagentTerminal(
        DysonAgentInterruptKind kind,
        int subagentId,
        string? summary,
        Guid? persistenceId)
    {
        TrackUndeliveredChildReport(subagentId);
        EnqueueInterrupt(new DysonAgentInterrupt
        {
            Kind = kind,
            SubagentId = subagentId,
            PersistenceId = persistenceId,
            Summary = summary,
        });
    }

    /// <summary>
    /// Soft spawn policy: Plan banned; Explore never spawns; Drone may spawn Explore only
    /// (Drone→Drone rejected). Meta Agent may spawn Meta Agent Drone, Explore, Bug Review,
    /// or Security Review. Meta Agent Drone may spawn Explore, classic Drone, Bug Review,
    /// or Security Review (no nested Meta Agent Drone).
    /// Child mode must resolve via <see cref="DysonAgentSystemPrompts.ForMode"/>.
    /// </summary>
    public static VoidResult<string> ValidateSubagentSpawn(
        string parentMode,
        string childMode,
        IReadOnlyDictionary<string, string>? customAgents = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentMode);
        ArgumentException.ThrowIfNullOrWhiteSpace(childMode);

        if (string.Equals(parentMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
            return new VoidResult<string>("Explore cannot spawn subagents.");

        if (string.Equals(childMode, DysonAgentModes.Plan, StringComparison.OrdinalIgnoreCase))
            return new VoidResult<string>("Plan cannot be used as a subagent mode (top-level only).");

        if (string.Equals(childMode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase))
            return new VoidResult<string>("Meta Agent cannot be used as a subagent mode (page-launched only).");

        if (DysonSessionPolicy.IsVoiceSidecar(childMode))
            return new VoidResult<string>("Voice Mode Meta Sidecar is harness-created only.");

        if (string.Equals(parentMode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase))
        {
            var allowed = string.Equals(childMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase)
                || string.Equals(childMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase)
                || string.Equals(childMode, DysonAgentModes.BugReview, StringComparison.OrdinalIgnoreCase)
                || string.Equals(childMode, DysonAgentModes.SecurityReview, StringComparison.OrdinalIgnoreCase);
            if (!allowed)
                return new VoidResult<string>("Meta Agent may only spawn Meta Agent Drone, Explore, Bug Review, or Security Review subagents.");
        }
        else if (string.Equals(parentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(childMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
                return new VoidResult<string>("No multi-layer Meta Agent Drones; spawn a Drone or Explore.");

            var allowed = string.Equals(childMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase)
                || string.Equals(childMode, DysonAgentModes.Drone, StringComparison.OrdinalIgnoreCase)
                || string.Equals(childMode, DysonAgentModes.BugReview, StringComparison.OrdinalIgnoreCase)
                || string.Equals(childMode, DysonAgentModes.SecurityReview, StringComparison.OrdinalIgnoreCase);
            if (!allowed)
                return new VoidResult<string>("Meta Agent Drone may only spawn Explore, Drone, Bug Review, or Security Review subagents.");
        }
        else if (string.Equals(childMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
        {
            return new VoidResult<string>("Meta Agent Drone may only be spawned by a Meta Agent session.");
        }
        else if (string.Equals(parentMode, DysonAgentModes.Drone, StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(childMode, DysonAgentModes.Drone, StringComparison.OrdinalIgnoreCase))
                return new VoidResult<string>("Drone cannot spawn another Drone by default; spawn Explore instead.");

            if (!string.Equals(childMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
                return new VoidResult<string>("Drone may only spawn Explore subagents.");
        }

        var resolved = DysonAgentSystemPrompts.ForMode(childMode, customAgents);
        if (resolved.IsError)
            return new VoidResult<string>(resolved.Error);

        return VoidResult<string>.Success;
    }

    /// <summary>Spawn a child session (non-blocking background prompt). Concrete providers implement persist + clone.</summary>
    /// <param name="initialTodos">Optional seed for the child’s own todo list (applied after the child row is persisted).</param>
    /// <param name="modelSlug">Optional model slug/alias; omit to inherit the parent’s current provider.</param>
    /// <param name="reasoningEffort">Optional effort override; null/omit → slug default when resolving a slug, else keep parent’s current effort.</param>
    /// <param name="contextFiles">Optional work-relative paths preloaded onto the child’s first turn as File context.</param>
    public abstract Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
        string agentMode,
        string task,
        string? context = null,
        IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
        string? modelSlug = null,
        string? reasoningEffort = null,
        IReadOnlyList<string>? contextFiles = null,
        CancellationToken cancellationToken = default);

    /// <summary>Default WaitForSubagent timeout when the tool omits <c>timeoutMs</c> (5 minutes).</summary>
    public const int DefaultWaitForSubagentTimeoutMs = 300_000;

    public async Task<Result<string, string>> WaitForSubagentAsync(
        int subagentId,
        int? timeoutMs = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSubagent(subagentId, out var child))
            return Result<string, string>.AsError($"Unknown subagentId {subagentId}.");

        var effectiveTimeoutMs = timeoutMs ?? DefaultWaitForSubagentTimeoutMs;

        lock (_waitingOnGate)
            _waitingOnSubagentIds.Add(subagentId);

        try
        {
            (DysonSessionStatus Status, string? Summary) terminal;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (effectiveTimeoutMs >= 0)
                timeoutCts.CancelAfter(effectiveTimeoutMs);

            try
            {
                terminal = await child.WaitForTerminalAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Result<string, string>.AsValue(JsonSerializer.Serialize(new
                {
                    subagentId,
                    persistenceId = child.PersistenceId,
                    status = "timeout",
                    childStatus = child.Status.ToString(),
                    summary = child.LastReportSummary,
                }));
            }

            if (terminal.Status is DysonSessionStatus.Completed
                or DysonSessionStatus.Failed
                or DysonSessionStatus.Blocked
                or DysonSessionStatus.Stopped)
            {
                MarkWaitConsumedCompletion(subagentId);
            }

            return Result<string, string>.AsValue(JsonSerializer.Serialize(new
            {
                subagentId,
                persistenceId = child.PersistenceId,
                status = terminal.Status.ToString(),
                summary = terminal.Summary,
            }));
        }
        catch (OperationCanceledException)
        {
            return Result<string, string>.AsError("WaitForSubagent was cancelled.");
        }
        finally
        {
            lock (_waitingOnGate)
                _waitingOnSubagentIds.Remove(subagentId);
        }
    }

    public Result<string, string> InspectSubagentLog(int subagentId, int? maxLines = null)
    {
        if (!TryGetSubagent(subagentId, out var child))
            return Result<string, string>.AsError($"Unknown subagentId {subagentId}.");

        var lines = child.SnapshotLog(maxLines);
        return Result<string, string>.AsValue(JsonSerializer.Serialize(new
        {
            subagentId,
            persistenceId = child.PersistenceId,
            status = child.Status.ToString(),
            lines,
        }));
    }

    public Task<Result<string, string>> StopSubagentAsync(
        int subagentId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => StopSubagentAsync(subagentId, reason, recursive: false, cancellationToken);

    /// <summary>
    /// Stops a direct child. <paramref name="recursive"/> true also stops that child's
    /// descendants first (deepest first) through this same method. Already-stopped
    /// descendants are skipped. A descendant stop that returns an error fails the call.
    /// </summary>
    public async Task<Result<string, string>> StopSubagentAsync(
        int subagentId,
        string? reason,
        bool recursive,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryGetSubagent(subagentId, out var child))
            return Result<string, string>.AsError($"Unknown subagentId {subagentId}.");

        if (recursive)
        {
            // Descendants first so a parent stop cannot race a child that is still running.
            foreach (var descendant in child.SubSessions.ToArray())
            {
                if (descendant.Id < 1)
                    continue;

                var nested = await child.StopSubagentAsync(
                        descendant.Id, reason, recursive: true, cancellationToken)
                    .ConfigureAwait(false);
                if (nested.IsError)
                    return nested;
            }
        }

        // Terminal-first: mark Stopped before cancelling so KickOffChildPrompt cannot
        // drain a pending turn onto a new CTS (restart race).
        child.ClearPendingTurns();
        var summary = string.IsNullOrWhiteSpace(reason) ? "Stopped by parent." : reason.Trim();
        var marked = child.TryMarkTerminal(DysonSessionStatus.Stopped, summary);
        child.CancelBackgroundRun();
        if (marked)
        {
            await child.SubmitSyntheticReportAsync(summary, cancellationToken).ConfigureAwait(false);
        }

        return Result<string, string>.AsValue(JsonSerializer.Serialize(new
        {
            subagentId,
            persistenceId = child.PersistenceId,
            status = child.Status.ToString(),
            summary = child.LastReportSummary,
        }));
    }

    /// <summary>
    /// Child → parent: queue an event and block until <see cref="RespondToSubagentEvent"/>.
    /// Fails immediately if the parent is inside <see cref="WaitForSubagentAsync"/> for any child.
    /// </summary>
    public async Task<Result<string, string>> TriggerParentEventAsync(
        string kind,
        string payload,
        CancellationToken cancellationToken = default)
    {
        if (Parent is null)
            return Result<string, string>.AsError("TriggerParentEvent: session has no parent.");

        if (string.IsNullOrWhiteSpace(kind))
            return Result<string, string>.AsError("TriggerParentEvent: kind is required.");

        payload ??= "";

        if (Parent.IsWaitingOnAnySubagent)
        {
            var ids = string.Join(", ", Parent.WaitingOnSubagentIds);
            return Result<string, string>.AsError(
                "TriggerParentEvent: parent is waiting on subagent id(s) [" + ids +
                "] and cannot address new events (deadlock guard).");
        }

        var trimmedKind = kind.Trim();
        if (ComputeDepth() > 1
            && (string.Equals(trimmedKind, DysonAskQuestion.AskQuestionKind, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    trimmedKind,
                    DysonPromptUserDialog.PromptUserDialogKind,
                    StringComparison.OrdinalIgnoreCase)))
        {
            return Result<string, string>.AsError(
                "TriggerParentEvent: kind askQuestion and promptUserDialog are L1 only. Use kind message.");
        }

        var evt = new DysonParentEvent
        {
            EventId = Guid.NewGuid(),
            SubagentId = Id,
            PersistenceId = PersistenceId == Guid.Empty ? null : PersistenceId,
            Kind = trimmedKind,
            Payload = payload,
        };

        if (!Parent._pendingParentEvents.TryAdd(evt.EventId, evt))
            return Result<string, string>.AsError("TriggerParentEvent: failed to register event.");

        var waitTcs = new TaskCompletionSource<Result<string, string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _parentEventWaitTcs = waitTcs;

        Parent.EnqueueInterrupt(new DysonAgentInterrupt
        {
            Kind = DysonAgentInterruptKind.SubagentEvent,
            SubagentId = Id,
            PersistenceId = evt.PersistenceId,
            Summary = evt.Kind,
            EventId = evt.EventId,
            EventKind = evt.Kind,
            Payload = evt.Payload,
        });
        Parent.RaiseParentEventsChanged();

        try
        {
            using var reg = cancellationToken.Register(() =>
            {
                waitTcs.TrySetResult(Result<string, string>.AsError("TriggerParentEvent was cancelled."));
                if (Parent._pendingParentEvents.TryGetValue(evt.EventId, out var pending)
                    && pending.Status == DysonParentEventStatus.Pending)
                {
                    pending.Status = DysonParentEventStatus.Cancelled;
                    pending.ReplyTcs.TrySetResult(
                        Result<string, string>.AsError("TriggerParentEvent was cancelled."));
                    Parent.RaiseParentEventsChanged();
                }
            });

            var replyTask = evt.ReplyTcs.Task;
            var cancelTask = waitTcs.Task;
            var completed = await Task.WhenAny(replyTask, cancelTask).ConfigureAwait(false);
            var result = await completed.ConfigureAwait(false);

            if (!ReferenceEquals(completed, replyTask)
                && pendingStillOpen())
            {
                evt.Status = DysonParentEventStatus.Cancelled;
                evt.ReplyTcs.TrySetResult(result);
                Parent.RaiseParentEventsChanged();
            }

            return result;

            bool pendingStillOpen() =>
                Parent._pendingParentEvents.TryGetValue(evt.EventId, out var p)
                && p.Status == DysonParentEventStatus.Pending;
        }
        finally
        {
            if (ReferenceEquals(_parentEventWaitTcs, waitTcs))
                _parentEventWaitTcs = null;
        }
    }

    /// <summary>
    /// Completes a pending inbound event. Not wait-gated — succeeds even mid-<see cref="WaitForSubagentAsync"/>.
    /// </summary>
    public Result<string, string> RespondToSubagentEvent(int subagentId, Guid eventId, string reply)
    {
        if (eventId == Guid.Empty)
            return Result<string, string>.AsError("RespondToSubagentEvent: eventId is required.");

        if (!_pendingParentEvents.TryGetValue(eventId, out var evt))
            return Result<string, string>.AsError($"RespondToSubagentEvent: unknown eventId {eventId:D}.");

        if (evt.SubagentId != subagentId)
        {
            return Result<string, string>.AsError(
                $"RespondToSubagentEvent: eventId {eventId:D} belongs to subagent {evt.SubagentId}, not {subagentId}.");
        }

        if (evt.Status != DysonParentEventStatus.Pending)
        {
            return Result<string, string>.AsError(
                $"RespondToSubagentEvent: eventId {eventId:D} is already {evt.Status}.");
        }

        reply ??= "";
        evt.Status = DysonParentEventStatus.Addressed;
        evt.ReplyTcs.TrySetResult(Result<string, string>.AsValue(reply));
        RaiseParentEventsChanged();

        evt.AwaitingUserAnswer = false;
        return Result<string, string>.AsValue(JsonSerializer.Serialize(new
        {
            eventId = evt.EventId,
            subagentId = evt.SubagentId,
            status = "addressed",
        }));
    }

    /// <summary>
    /// Unblocks a still-pending child event with an error. Not a tool.
    /// Already-finished events return <see cref="Result{TValue,TError}.AsError"/> and are not completed again.
    /// </summary>
    public Result<string, string> FailPendingParentEvent(Guid eventId, string error)
    {
        if (eventId == Guid.Empty)
            return Result<string, string>.AsError("FailPendingParentEvent: eventId is required.");

        if (!_pendingParentEvents.TryGetValue(eventId, out var evt))
            return Result<string, string>.AsError($"FailPendingParentEvent: unknown eventId {eventId:D}.");

        if (evt.Status != DysonParentEventStatus.Pending)
        {
            return Result<string, string>.AsError(
                $"FailPendingParentEvent: eventId {eventId:D} is already {evt.Status}.");
        }

        error ??= "";
        evt.Status = DysonParentEventStatus.Cancelled;
        evt.AwaitingUserAnswer = false;
        evt.ReplyTcs.TrySetResult(Result<string, string>.AsError(error));
        RaiseParentEventsChanged();
        return Result<string, string>.AsValue(error);
    }

    /// <summary>Upper bound for <c>timeoutSeconds</c> on parent → child inject.</summary>
    public const int MaxInjectWaitSeconds = 20;

    /// <summary>Omitted means 0 (interrupt now); values above <see cref="MaxInjectWaitSeconds"/> clamp.</summary>
    public static int ClampInjectWaitSeconds(int? timeoutSeconds) =>
        Math.Clamp(timeoutSeconds ?? 0, 0, MaxInjectWaitSeconds);

    /// <summary>
    /// Parent → child inject (<c>TriggerSubagentEvent</c> / <c>MessageMetaAgentDrone</c>).
    /// <paramref name="timeoutSeconds"/> omitted or 0 cancels the in-flight turn (and any parent-event wait)
    /// and runs the payload now. 1–20 waits for the child to start this injection at its next turn boundary,
    /// then interrupts. A positive timeout fails fast while the child awaits a parent-event reply.
    /// An idle child starts the injection immediately (<c>delivered</c>).
    /// </summary>
    public Task<Result<string, string>> TriggerSubagentEventAsync(
        int subagentId,
        string payload,
        int? timeoutSeconds = null,
        CancellationToken cancellationToken = default) =>
        InjectSubagentEventAsync(subagentId, payload, timeoutSeconds, queueOnly: false, cancellationToken);

    /// <summary>
    /// BeginBuildPlan reuse: queue for the child's next turn and return <c>queued</c> without waiting or
    /// interrupting. Not reachable from either tool schema.
    /// </summary>
    internal Task<Result<string, string>> QueueSubagentEventAsync(
        int subagentId,
        string payload,
        CancellationToken cancellationToken = default) =>
        InjectSubagentEventAsync(subagentId, payload, timeoutSeconds: null, queueOnly: true, cancellationToken);

    private async Task<Result<string, string>> InjectSubagentEventAsync(
        int subagentId,
        string payload,
        int? timeoutSeconds,
        bool queueOnly,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryGetSubagent(subagentId, out var child))
            return Result<string, string>.AsError($"Unknown subagentId {subagentId}.");

        if (string.IsNullOrWhiteSpace(payload))
            return Result<string, string>.AsError("TriggerSubagentEvent: payload is required.");

        if (timeoutSeconds < 0)
            return Result<string, string>.AsError("TriggerSubagentEvent: timeoutSeconds must be 0 or greater.");

        var trimmed = payload.Trim();
        var waitSeconds = ClampInjectWaitSeconds(timeoutSeconds);

        if (child.HasPendingParentEventWait && (queueOnly || waitSeconds > 0))
        {
            return Result<string, string>.AsError(
                "TriggerSubagentEvent: child is awaiting a parent-event reply; a wait cannot be consumed at a turn boundary. "
                + "Omit timeoutSeconds (or pass 0) to cancel that wait and inject.");
        }

        var reopened = child.TryReopenForNewParentTask();
        if (reopened)
            await child.PersistReopenAsync("parent TriggerSubagentEvent").ConfigureAwait(false);

        // Full text (the prompt: line is truncated); persisted as a LogLine and shown by InspectSubagentLog.
        child.AppendLog($"PARENT MESSAGE: {trimmed}");

        var turn = CreateInjectedSubagentTurn(trimmed, reportReenabled: reopened);
        string Json(string status, long waitedMs) => JsonSerializer.Serialize(new
        {
            subagentId,
            persistenceId = child.PersistenceId,
            status,
            waitedMs,
            reopened,
        });

        var busy = child.HasActiveBackgroundRun || child.HasPendingParentEventWait;
        if (!queueOnly && waitSeconds == 0 && busy)
            return Result<string, string>.AsValue(Json(InterruptChildWith(child, turn) ? "interrupted" : "held", 0));

        TaskCompletionSource? started = null;
        if (!queueOnly && busy)
        {
            started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            child._injectWaiters[turn.Id] = started;
        }

        child.EnqueuePendingTurn(turn);
        if (!child.HasActiveBackgroundRun)
            StartNextPendingTurn(child);

        if (started is null)
            return Result<string, string>.AsValue(Json(queueOnly ? "queued" : "delivered", 0));

        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
            return Result<string, string>.AsValue(Json("delivered", clock.ElapsedMilliseconds));
        }
        catch (TimeoutException)
        {
            // Pull this payload back out of the queue. If a drain already took it, the drain wins.
            lock (child._injectInterruptGate)
            {
                if (!started.Task.IsCompleted && child.TryRemovePendingTurn(turn))
                {
                    child._injectWaiters.TryRemove(turn.Id, out _);
                    var status = InterruptChildWith(child, turn) ? "interrupted" : "held";
                    return Result<string, string>.AsValue(Json(status, clock.ElapsedMilliseconds));
                }
            }

            // A drain dequeued it and is about to start it. Grace-wait so a Stop/clear that dropped it
            // instead cannot hang the parent.
            try
            {
                await started.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
                return Result<string, string>.AsValue(Json("delivered", clock.ElapsedMilliseconds));
            }
            catch (TimeoutException)
            {
                child._injectWaiters.TryRemove(turn.Id, out _);
                return Result<string, string>.AsError(
                    "TriggerSubagentEvent: the injection left the child's queue without starting (child stopped or queue cleared).");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The parent gave up waiting: leave the payload queued and do not interrupt the child.
            child._injectWaiters.TryRemove(turn.Id, out _);
            throw;
        }
    }

    /// <summary>
    /// Attaches a run and kicks the next pending turn. When a concurrent drain already took it, detach
    /// again: a disposed CTS reports not-cancelled, so leaving it attached keeps HasActiveBackgroundRun true forever.
    /// </summary>
    internal static void StartNextPendingTurn(DysonAgentSession child)
    {
        var runCts = new CancellationTokenSource();
        child.AttachBackgroundRun(runCts);
        if (child.TryDequeuePendingTurn(out var next))
        {
            KickOffChildPrompt(child, next, runCts);
            return;
        }

        child.DetachBackgroundRun(runCts);
        runCts.Dispose();
    }

    /// <summary>
    /// Cancel the child's in-flight turn and parent-event wait, drop queued harness follow-ups while keeping
    /// earlier parent messages FIFO, then start <paramref name="turn"/> now. A KickOff that has not entered
    /// its prompt yet is claimed here (not left for its cancelled task to requeue after this run drains).
    /// While the child is summarizing (<see cref="IsSummarizingForInterrupt"/>) nothing is cancelled: a
    /// cancelled summary is thrown away, so <paramref name="turn"/> is held and delivered as an interrupt when
    /// the next turn starts (<see cref="ReleaseHeldInterrupts"/>). Returns false when held.
    /// </summary>
    private static bool InterruptChildWith(DysonAgentSession child, DysonAgentTurn turn)
    {
        lock (child._injectInterruptGate)
        {
            if (!child.IsSummarizingForInterrupt)
            {
                // Messages held by an earlier summary queue ahead of this one (FIFO, each once).
                foreach (var held in child._heldInterrupts)
                    child.EnqueuePendingTurn(held);
                child._heldInterrupts.Clear();
                InterruptChildWithLocked(child, turn);
                return true;
            }

            child._heldInterrupts.Add(turn);
        }

        child.AppendLog("parent message held: summary in progress");
        return false;
    }

    /// <summary>Caller holds <see cref="_injectInterruptGate"/>.</summary>
    private static void InterruptChildWithLocked(DysonAgentSession child, DysonAgentTurn turn)
    {
        {
            child.CancelPendingParentEventWait("cancelled by parent TriggerSubagentEvent");
            child.CancelBackgroundRun();
            var queuedParentMessages = new List<DysonAgentTurn>();
            foreach (var unstarted in child._unstartedKickOffTurns)
            {
                if (!ReferenceEquals(unstarted, turn) && IsParentMessageTurn(unstarted))
                    queuedParentMessages.Add(unstarted);
            }

            child._unstartedKickOffTurns.Clear();
            while (child.TryDequeuePendingTurn(out var queued))
            {
                if (!ReferenceEquals(queued, turn) && IsParentMessageTurn(queued))
                    queuedParentMessages.Add(queued);
            }

            foreach (var queued in queuedParentMessages)
                child.EnqueuePendingTurn(queued);
            var runCts = new CancellationTokenSource();
            child.AttachBackgroundRun(runCts);
            KickOffChildPrompt(child, turn, runCts);
        }
    }

    private static bool IsParentMessageTurn(DysonAgentTurn turn) =>
        turn.Instruction?.StartsWith(
            DysonQueuedTurnAfterSummary.InjectedSubagentPromptPrefix,
            StringComparison.Ordinal) == true;

    /// <summary>Removes <paramref name="turn"/> from the pending queue, keeping the order of the rest.</summary>
    private bool TryRemovePendingTurn(DysonAgentTurn turn)
    {
        var rest = new List<DysonAgentTurn>();
        var found = false;
        while (_pendingTurns.TryDequeue(out var queued))
        {
            if (ReferenceEquals(queued, turn))
                found = true;
            else
                rest.Add(queued);
        }

        foreach (var queued in rest)
            _pendingTurns.Enqueue(queued);
        return found;
    }

    /// <summary>Root-only: block until the host UI answers (composer Ask popover).</summary>
    public async Task<Result<string, string>> AskQuestionAsync(
        string questionsJson,
        CancellationToken cancellationToken = default)
    {
        if (Parent is not null)
            return Result<string, string>.AsError("AskQuestion: root sessions only.");

        var parsed = DysonAskQuestion.ParseQuestionsJson(questionsJson);
        if (parsed.IsError)
            return Result<string, string>.AsError(parsed.Error);

        TaskCompletionSource<Result<string, string>> tcs;
        lock (_askQuestionGate)
        {
            if (_askQuestionTcs is { Task.IsCompleted: false })
                return Result<string, string>.AsError("AskQuestion: another question set is already pending.");

            if (_promptUserDialogTcs is { Task.IsCompleted: false })
                return Result<string, string>.AsError("AskQuestion: a PromptUserDialog is already pending.");

            tcs = new TaskCompletionSource<Result<string, string>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _askQuestionTcs = tcs;
            PendingAskQuestions = parsed.Value;
        }

        RaiseParentEventsChanged();

        try
        {
            using var reg = cancellationToken.Register(() =>
                tcs.TrySetResult(Result<string, string>.AsError("AskQuestion was cancelled.")));

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_askQuestionGate)
            {
                if (ReferenceEquals(_askQuestionTcs, tcs))
                {
                    _askQuestionTcs = null;
                    PendingAskQuestions = null;
                }
            }

            RaiseParentEventsChanged();
        }
    }

    /// <summary>Completes a pending root <see cref="AskQuestionAsync"/> with a pre-formatted answer block.</summary>
    public Result<string, string> RespondToAskQuestion(string formattedAnswers)
    {
        lock (_askQuestionGate)
        {
            if (_askQuestionTcs is null || _askQuestionTcs.Task.IsCompleted)
                return Result<string, string>.AsError("RespondToAskQuestion: no pending AskQuestion.");

            var body = formattedAnswers ?? "";
            _askQuestionTcs.TrySetResult(Result<string, string>.AsValue(body));
            PendingAskQuestions = null;
            _askQuestionTcs = null;
        }

        RaiseParentEventsChanged();
        return Result<string, string>.AsValue("ok");
    }

    /// <summary>L1 wrapper: <see cref="TriggerParentEventAsync"/> with kind askQuestion.</summary>
    public Task<Result<string, string>> AskQuestionFromParentAsync(
        string questionsJson,
        CancellationToken cancellationToken = default)
    {
        var parsed = DysonAskQuestion.ParseQuestionsJson(questionsJson);
        if (parsed.IsError)
            return Task.FromResult(Result<string, string>.AsError(parsed.Error));

        // Re-serialize normalized questions array as payload.
        var payload = JsonSerializer.Serialize(parsed.Value.Select(q => new
        {
            prompt = q.Prompt,
            options = q.Options,
            allowMultiple = q.AllowMultiple,
        }));

        return TriggerParentEventAsync(DysonAskQuestion.AskQuestionKind, payload, cancellationToken);
    }

    /// <summary>Root-only: block until the host UI picks a modal action (or Skip).</summary>
    public async Task<Result<string, string>> PromptUserDialogAsync(
        string dialogJson,
        CancellationToken cancellationToken = default)
    {
        if (Parent is not null)
            return Result<string, string>.AsError("PromptUserDialog: root sessions only.");

        var parsed = DysonPromptUserDialog.ParseDialogJson(dialogJson);
        if (parsed.IsError)
            return Result<string, string>.AsError(parsed.Error);

        TaskCompletionSource<Result<string, string>> tcs;
        lock (_askQuestionGate)
        {
            if (_promptUserDialogTcs is { Task.IsCompleted: false })
                return Result<string, string>.AsError("PromptUserDialog: another dialog is already pending.");

            if (_askQuestionTcs is { Task.IsCompleted: false })
                return Result<string, string>.AsError("PromptUserDialog: an AskQuestion is already pending.");

            tcs = new TaskCompletionSource<Result<string, string>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _promptUserDialogTcs = tcs;
            PendingUserDialog = parsed.Value;
        }

        RaiseParentEventsChanged();

        try
        {
            using var reg = cancellationToken.Register(() =>
                tcs.TrySetResult(Result<string, string>.AsError("PromptUserDialog was cancelled.")));

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_askQuestionGate)
            {
                if (ReferenceEquals(_promptUserDialogTcs, tcs))
                {
                    _promptUserDialogTcs = null;
                    PendingUserDialog = null;
                }
            }

            RaiseParentEventsChanged();
        }
    }

    /// <summary>Completes a pending root <see cref="PromptUserDialogAsync"/> with a pre-formatted JSON result.</summary>
    public Result<string, string> RespondToPromptUserDialog(string formattedResult)
    {
        lock (_askQuestionGate)
        {
            if (_promptUserDialogTcs is null || _promptUserDialogTcs.Task.IsCompleted)
                return Result<string, string>.AsError("RespondToPromptUserDialog: no pending PromptUserDialog.");

            var body = formattedResult ?? "";
            _promptUserDialogTcs.TrySetResult(Result<string, string>.AsValue(body));
            PendingUserDialog = null;
            _promptUserDialogTcs = null;
        }

        RaiseParentEventsChanged();
        return Result<string, string>.AsValue("ok");
    }

    /// <summary>L1 wrapper: <see cref="TriggerParentEventAsync"/> with kind promptUserDialog.</summary>
    public Task<Result<string, string>> PromptUserDialogFromParentAsync(
        string dialogJson,
        CancellationToken cancellationToken = default)
    {
        var parsed = DysonPromptUserDialog.ParseDialogJson(dialogJson);
        if (parsed.IsError)
            return Task.FromResult(Result<string, string>.AsError(parsed.Error));

        var payload = DysonPromptUserDialog.SerializeRequest(parsed.Value);
        return TriggerParentEventAsync(DysonPromptUserDialog.PromptUserDialogKind, payload, cancellationToken);
    }

    internal void CancelPendingParentEventWait(string reason)
    {
        var tcs = _parentEventWaitTcs;
        tcs?.TrySetResult(Result<string, string>.AsError(reason));

        if (Parent is null)
            return;

        foreach (var evt in Parent._pendingParentEvents.Values)
        {
            if (evt.SubagentId != Id || evt.Status != DysonParentEventStatus.Pending)
                continue;

            evt.Status = DysonParentEventStatus.Cancelled;
            evt.ReplyTcs.TrySetResult(Result<string, string>.AsError(reason));
        }

        Parent.RaiseParentEventsChanged();
    }

    public bool HasActiveBackgroundRun
    {
        get
        {
            var cts = _runCts;
            return cts is not null && !cts.IsCancellationRequested;
        }
    }

    /// <summary>
    /// Queues a harness follow-up turn (completion confirm, report, inject, etc.). After an accepted
    /// <c>SubmitSubagentReport</c> an automatic turn (not <see cref="DysonQueuedTurnAfterSummary.KeepAfterReport"/>)
    /// is dropped and logged, and false is returned. Admission and the accept-time purge share
    /// <c>_terminalGate</c>, so an enqueue is either purged by the accept or refused after it.
    /// </summary>
    public bool EnqueuePendingTurn(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_terminalGate)
        {
            if (!_reportBlocksAutomaticTurns || DysonQueuedTurnAfterSummary.KeepAfterReport(turn))
            {
                // A re-queued turn keeps its first stamp, so a rebuild cannot refresh a stale one.
                turn.ReportGeneration ??= _reportGeneration;
                _pendingTurns.Enqueue(turn);
                return true;
            }
        }

        AppendLog($"report accepted: dropped late {turn.Kind} turn");
        return false;
    }

    /// <summary>
    /// Dequeues the next pending harness turn, if any. A stale automatic turn (see
    /// <see cref="ShouldRunAutomaticTurn"/>) is discarded on the way out.
    /// </summary>
    public bool TryDequeuePendingTurn(out DysonAgentTurn turn)
    {
        var stale = 0;
        var found = false;
        lock (_terminalGate)
        {
            while (_pendingTurns.TryDequeue(out turn!))
            {
                if (!IsStaleAutomaticTurnLocked(turn))
                {
                    found = true;
                    break;
                }

                stale++;
            }
        }

        if (stale > 0)
            AppendLog($"report accepted: dropped {stale} stale queued harness turn(s)");
        return found;
    }

    /// <summary>
    /// False for an automatic turn that must not run: a report was accepted and no deliberate reopen
    /// happened since, or the turn was stamped before the latest accept/reopen. Parent injections and
    /// explicit user turns (<see cref="DysonQueuedTurnAfterSummary.KeepAfterReport"/>) always run.
    /// Hosts ask this before draining a queued or interrupt-driven turn.
    /// </summary>
    public bool ShouldRunAutomaticTurn(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_terminalGate)
            return !IsStaleAutomaticTurnLocked(turn);
    }

    /// <summary>
    /// Start choke point (every provider prompt, before <see cref="BeginInFlightPrompt"/> can reopen):
    /// refuses a stale automatic turn, logging once. A kept turn starting while blocked is the deliberate
    /// reopen: it lifts the block and bumps the generation in the same section.
    /// </summary>
    internal bool TryAdmitTurnStart(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_terminalGate)
        {
            if (DysonQueuedTurnAfterSummary.KeepAfterReport(turn))
            {
                LiftReportBlockLocked();
                return true;
            }

            if (!IsStaleAutomaticTurnLocked(turn))
                return true;
        }

        AppendLog($"report accepted: refused to start stale {turn.Kind} turn");
        return false;
    }

    /// <summary>
    /// Interrupt-queue ParentEvent turn on a session whose report was accepted: the turn is not run, so the
    /// child's <c>TriggerParentEvent</c> wait is failed here instead of hanging. True when refused.
    /// </summary>
    public bool RefuseStaleParentEvent(DysonAgentTurn turn, Guid? eventId)
    {
        if (ShouldRunAutomaticTurn(turn))
            return false;

        if (eventId is Guid id && id != Guid.Empty)
            _ = FailPendingParentEvent(id, ParentReportedEventError);
        AppendLog("report accepted: parent event not run; child wait failed");
        return true;
    }

    /// <summary>Reply a child's pending event gets when this session already reported.</summary>
    public const string ParentReportedEventError =
        "TriggerParentEvent: the parent already submitted its report and is not taking events. Continue on your own judgment or SubmitSubagentReport.";

    /// <summary>
    /// Caller holds <see cref="_terminalGate"/>. A host-built FullSummarize (the user's Summarize action, never
    /// stamped by the session queue) is not stale: it never reopens (<see cref="BeginInFlightPrompt"/>) and is
    /// not a follow-up of the report. A queued one (stamped) is purged like any automatic turn.
    /// </summary>
    private bool IsStaleAutomaticTurnLocked(DysonAgentTurn turn) =>
        !DysonQueuedTurnAfterSummary.KeepAfterReport(turn)
        && !(turn.Kind == DysonAgentTurnKind.FullSummarize && turn.ReportGeneration is null)
        && (_reportBlocksAutomaticTurns
            || (turn.ReportGeneration is int stamped && stamped != _reportGeneration));

    /// <summary>
    /// Caller holds <see cref="_terminalGate"/>. Deliberate reopen after a report: lift the block and bump the
    /// generation, so an automatic turn stamped earlier (one a concurrent queue rebuild put back after the
    /// accept purge) stays refused and is dropped here. No-op unless a report set the block.
    /// </summary>
    private void LiftReportBlockLocked()
    {
        if (!_reportBlocksAutomaticTurns)
            return;

        _ = BlockAutomaticTurnsLocked();
        _reportBlocksAutomaticTurns = false;
    }

    /// <summary>
    /// Caller holds <see cref="_terminalGate"/>. Accepted report: block automatic turns, bump the generation
    /// and purge every queued automatic turn, keeping parent injections and user turns in order.
    /// Returns how many were dropped (the caller logs outside the gate).
    /// </summary>
    private int BlockAutomaticTurnsLocked()
    {
        _reportBlocksAutomaticTurns = true;
        _reportGeneration++;
        var kept = new List<DysonAgentTurn>();
        var dropped = 0;
        while (_pendingTurns.TryDequeue(out var queued))
        {
            if (DysonQueuedTurnAfterSummary.KeepAfterReport(queued))
                kept.Add(queued);
            else
                dropped++;
        }

        foreach (var queued in kept)
            _pendingTurns.Enqueue(queued);
        return dropped;
    }

    private void LogReportPurge(int dropped)
    {
        if (dropped > 0)
            AppendLog($"report accepted: dropped {dropped} queued harness turn(s)");
    }

    /// <summary>True when at least one harness follow-up turn is still queued on the session.</summary>
    public bool HasPendingTurn => !_pendingTurns.IsEmpty;

    /// <summary>True when a queued harness turn has <paramref name="kind"/> (e.g. a queued FullSummarize).</summary>
    internal bool HasPendingTurnOfKind(DysonAgentTurnKind kind) => _pendingTurns.Any(t => t.Kind == kind);

    /// <summary>True when the fresh Continuation a successful summary queues is already queued.</summary>
    internal bool HasPendingAfterSummaryResume => _pendingTurns.Any(t => t.AfterSummaryResume);

    /// <summary>A compaction summary (<see cref="DysonCompactionFlow.RunAsync"/>) is running on this session.</summary>
    internal bool IsSummaryInFlight
    {
        get
        {
            lock (_summaryGate)
                return _inFlightSummary is not null;
        }
    }

    /// <summary>
    /// Single-flight entry for <see cref="DysonCompactionFlow.RunAsync"/>. Records the pending marker for
    /// <paramref name="endedTurn"/>, then returns the running summary (and ORs <paramref name="resume"/> into
    /// it) when one is in flight; otherwise this caller owns the new summary through <paramref name="owner"/>
    /// and null is returned. Record and attach share the lock with <see cref="EndSummary"/>'s clear, so an
    /// attached trip never outlives the summary that covered it.
    /// </summary>
    internal Task<VoidResult<string>>? BeginOrAttachSummary(
        DysonAgentTurn? endedTurn,
        bool resume,
        out TaskCompletionSource<VoidResult<string>>? owner)
    {
        lock (_summaryGate)
        {
            if (endedTurn is not null)
                RecordCompactionPending(endedTurn.Id);

            if (_inFlightSummary is { } running)
            {
                _inFlightSummaryResume |= resume;
                owner = null;
                return running;
            }

            owner = new TaskCompletionSource<VoidResult<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightSummary = owner.Task;
            _inFlightSummaryResume = resume;
            return null;
        }
    }

    /// <summary>
    /// Owner side: clears the in-flight summary (and, on success, the pending marker) and returns whether
    /// the owner or any attached caller was paused. A later caller starts a new summary. No-op (false)
    /// once cleared.
    /// </summary>
    internal bool EndSummary(TaskCompletionSource<VoidResult<string>> owner, bool succeeded)
    {
        lock (_summaryGate)
        {
            if (!ReferenceEquals(_inFlightSummary, owner.Task))
                return false;

            if (succeeded)
                ClearCompactionPending();

            var resume = _inFlightSummaryResume;
            _inFlightSummary = null;
            _inFlightSummaryResume = false;
            return resume;
        }
    }

    /// <summary>
    /// True while a parent interrupt would throw away a summary: a compaction summary is running, or the
    /// in-flight turn is a FullSummarize / ReportSummary. Interrupts are held meanwhile (<see cref="InterruptChildWith"/>).
    /// </summary>
    internal bool IsSummarizingForInterrupt
    {
        get
        {
            if (IsSummaryInFlight)
                return true;

            lock (_modelGate)
            {
                return _inFlightPromptStack.Count > 0
                    && _inFlightPromptStack.Peek().Kind is DysonAgentTurnKind.FullSummarize or DysonAgentTurnKind.ReportSummary;
            }
        }
    }

    /// <summary>Parent interrupts held by a summary, not yet released.</summary>
    internal int HeldInterruptCount
    {
        get
        {
            lock (_injectInterruptGate)
                return _heldInterrupts.Count;
        }
    }

    /// <summary>
    /// Release A: <paramref name="started"/> is the first non-summary turn after a summary. A parent message
    /// is not cancelled (it would be lost before its first request); the held messages run next instead.
    /// Any other turn (normally the after-summary Continuation) is interrupted by the newest held message,
    /// and the older ones queue FIFO behind it.
    /// </summary>
    private void ReleaseHeldInterrupts(DysonAgentTurn started)
    {
        string log;
        lock (_injectInterruptGate)
        {
            if (_heldInterrupts.Count == 0 || IsSummarizingForInterrupt)
                return;

            if (IsParentMessageTurn(started))
            {
                var rest = new List<DysonAgentTurn>();
                while (_pendingTurns.TryDequeue(out var queued))
                    rest.Add(queued);
                foreach (var held in _heldInterrupts)
                    _pendingTurns.Enqueue(held);
                foreach (var queued in rest)
                    _pendingTurns.Enqueue(queued);
                _heldInterrupts.Clear();
                log = "parent messages released: queued after the running parent message";
            }
            else
            {
                // Not summarizing any more, so this interrupts (and queues the older held messages first).
                var newest = _heldInterrupts[^1];
                _heldInterrupts.RemoveAt(_heldInterrupts.Count - 1);
                InterruptChildWith(this, newest);
                log = "parent message released: interrupting the turn after the summary";
            }
        }

        AppendLog(log);
    }

    /// <summary>
    /// Release B: the run ended and no turn after the summary started. Caller holds
    /// <see cref="_injectInterruptGate"/> and the run is already detached. Stopped drops the held
    /// messages; a queued turn (the Continuation) starts first and releases them through
    /// <see cref="ReleaseHeldInterrupts"/>; otherwise they run as ordinary queued messages.
    /// </summary>
    private void ReleaseHeldInterruptsAfterRunLocked()
    {
        if (_heldInterrupts.Count == 0 || HasActiveBackgroundRun || IsSummarizingForInterrupt)
            return;

        if (Status == DysonSessionStatus.Stopped)
        {
            AppendLog($"parent messages dropped: {_heldInterrupts.Count} held by a summary, child stopped");
            _heldInterrupts.Clear();
            return;
        }

        if (!HasPendingTurn)
        {
            foreach (var held in _heldInterrupts)
                _pendingTurns.Enqueue(held);
            _heldInterrupts.Clear();
            AppendLog("parent messages released: run ended after the summary");
        }

        StartNextPendingTurn(this);
    }

    /// <summary>Drops all queued harness turns (e.g. on interrupt) and any parent message held by a summary.</summary>
    public void ClearPendingTurns()
    {
        while (_pendingTurns.TryDequeue(out _))
        {
        }

        int dropped;
        lock (_injectInterruptGate)
        {
            dropped = _heldInterrupts.Count;
            _heldInterrupts.Clear();
        }

        if (dropped > 0)
            AppendLog($"parent messages dropped: {dropped} held by a summary");
    }

    /// <summary>
    /// Turn currently inside <c>PromptWithTurnAsync</c> (nested via stack). Prefer over
    /// <see cref="TurnHistory"/>[^1] for phase guards — mid-prompt history appends (e.g.
    /// PlanResult) can displace the last history entry without ending the prompt.
    /// </summary>
    public DysonAgentTurn? InFlightPromptTurn =>
        _inFlightPromptStack.Count > 0 ? _inFlightPromptStack.Peek() : null;

    /// <summary>
    /// Snapshot of every turn on the in-flight prompt stack, newest first. Transcript building
    /// treats each as incomplete so an older loop's tool rounds are not emitted twice.
    /// </summary>
    public IReadOnlyList<DysonAgentTurn> InFlightPromptTurns
    {
        get
        {
            lock (_modelGate)
                return _inFlightPromptStack.ToArray();
        }
    }

    /// <summary>
    /// Queues a mid-turn user comment on an in-flight prompt (any nested stack entry,
    /// not only <see cref="InFlightPromptTurn"/>). Does not mutate <see cref="DysonAgentTurn.Instruction"/>.
    /// </summary>
    public VoidResult<string> InjectTurnComment(Guid turnId, string comment, string? marker = null)
    {
        foreach (var turn in _inFlightPromptStack)
        {
            if (turn.Id != turnId)
                continue;

            var queued = turn.EnqueueUserComment(comment, marker);
            // Full text, never truncated (the prompt: line is): rail Session log + InspectSubagentLog.
            if (queued.IsSuccess)
                AppendLog($"USER COMMENT (injected mid-turn, turn {turn.Id.ToString("N")[..8]}): {comment.Trim()}");
            return queued;
        }

        return VoidResult<string>.AsError("Turn is not currently running.");
    }

    /// <summary>
    /// True iff <paramref name="turnId"/> is on the in-flight prompt stack
    /// (any nested entry, not only Peek).
    /// </summary>
    public bool IsTurnInFlight(Guid turnId)
    {
        // Push/pop run under _modelGate; a host post-prompt check can race a concurrent prompt's push.
        lock (_modelGate)
        {
            foreach (var turn in _inFlightPromptStack)
            {
                if (turn.Id == turnId)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The turn a prompt that started with <paramref name="turnCountBefore"/> turns ran: the newest turn
    /// appended since then that is not in flight (a concurrent turn still running is skipped). When nothing
    /// was appended, the newest turn. False when there is no such turn.
    /// </summary>
    public bool TryGetTurnRanSince(int turnCountBefore, out DysonAgentTurn turn)
    {
        var turns = TurnHistory;
        var count = turns.Count;
        if (count > 0 && count <= turnCountBefore)
        {
            turn = turns[count - 1];
            return true;
        }

        for (var i = count - 1; i >= Math.Max(0, turnCountBefore); i--)
        {
            if (IsTurnInFlight(turns[i].Id))
                continue;

            turn = turns[i];
            return true;
        }

        turn = null!;
        return false;
    }

    /// <summary>
    /// Marks <paramref name="turn"/> as the in-flight prompt turn until disposed.
    /// Nestable (an inline harness turn inside another prompt). Call after <see cref="AddTurn"/>.
    /// A Completed/Failed/Interrupted root or child is reopened to <see cref="DysonSessionStatus.Active"/>
    /// at the start of a new in-flight prompt. Stopped stays locked. A <see cref="DysonAgentTurnKind.FullSummarize"/>
    /// turn never reopens: a summary is not a new parent task (plan 487).
    /// Also releases a parent inject waiter for <paramref name="turn"/> when the host (not KickOff) starts it.
    /// Pushes first so <c>DysonTaskLifecycleFlow.Evaluate</c> no-ops while this prompt is in flight
    /// (reopening to Active before push would leave a window where last turn is still ReportSummary/BugReview).
    /// </summary>
    public IDisposable BeginInFlightPrompt(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_modelGate)
            _inFlightPromptStack.Push(turn);
        // A summary is bookkeeping, not a new parent task: reopening here un-reports a child without persisting it.
        if (turn.Kind != DysonAgentTurnKind.FullSummarize)
            TryReopenForNewParentTask();
        if (_injectWaiters.TryRemove(turn.Id, out var injectStarted))
            injectStarted.TrySetResult();
        // After the push, so a summary turn starting here still reads as summarizing and keeps them held.
        ReleaseHeldInterrupts(turn);
        return new InFlightPromptScope(this);
    }

    /// <summary>
    /// True while the in-flight turn is <see cref="DysonAgentTurnKind.TaskCompletionConfirm"/>
    /// (ConfirmTaskComplete / ContinueWork phase guard).
    /// </summary>
    public bool IsInTaskCompletionConfirmPhase =>
        IsInPhase(DysonAgentTurnKind.TaskCompletionConfirm);

    /// <summary>
    /// True while the in-flight turn is <see cref="DysonAgentTurnKind.RethinkToolUsage"/>
    /// (ResumeCurrentTask phase guard).
    /// </summary>
    public bool IsInRethinkToolUsagePhase =>
        IsInPhase(DysonAgentTurnKind.RethinkToolUsage);

    /// <summary>
    /// True while the in-flight turn is <see cref="DysonAgentTurnKind.ExpandThoughtProcess"/>
    /// (blocks nested ExpandThoughtProcess).
    /// </summary>
    public bool IsInExpandThoughtProcessPhase =>
        IsInPhase(DysonAgentTurnKind.ExpandThoughtProcess);

    private bool IsInPhase(DysonAgentTurnKind kind)
    {
        var inFlight = InFlightPromptTurn;
        if (inFlight is not null)
            return inFlight.Kind == kind;

        // History fallback: CompletedUtc must still be null (turn finished = not in phase).
        if (TurnHistory.Count == 0)
            return false;
        var current = TurnHistory[^1];
        return current.Kind == kind && current.CompletedUtc is null;
    }

    private sealed class InFlightPromptScope(DysonAgentSession session) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            // Under the model gate so a SetModel racing the prompt end is either applied here or applied by SetModel.
            var applied = false;
            lock (session._modelGate)
            {
                session._inFlightPromptStack.Pop();
                if (session._inFlightPromptStack.Count == 0)
                    applied = session.ApplyPendingModelLocked();
            }

            if (applied)
                session.ModelChanged?.Invoke(session, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Session override for max target context tokens.
    /// Null = inherit slug / harness default; 0 = Off (no compaction).
    /// </summary>
    public int? MaxTargetContextTokens { get; set; }

    /// <summary>Current slug <c>DefaultMaxTargetContextTokens</c> (null = harness default).</summary>
    public int? SlugDefaultMaxTargetContextTokens { get; set; }

    /// <summary>
    /// Last provider-reported <c>prompt_tokens</c> / <c>input_tokens</c> from usage (optional UI secondary).
    /// </summary>
    public int? LastReportedPromptTokens { get; set; }

    /// <summary>
    /// Cascade: session override if set → slug default if set → harness 200K.
    /// 0 means Off / unlimited (no compaction). Meta Agent is pinned to
    /// <see cref="DysonMaxTargetContextTokens.MetaAgentFixed"/> and the voice sidecar to
    /// <see cref="DysonMaxTargetContextTokens.VoiceSidecarFixed"/>; both ignore the
    /// session/slug values (composer stepper cannot move them).
    /// </summary>
    public int ResolveEffectiveMaxTargetContextTokens() =>
        string.Equals(Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase)
            ? DysonMaxTargetContextTokens.MetaAgentFixed
            : DysonSessionPolicy.IsVoiceSidecar(Mode)
                ? DysonMaxTargetContextTokens.VoiceSidecarFixed
                : DysonMaxTargetContextTokens.Resolve(MaxTargetContextTokens, SlugDefaultMaxTargetContextTokens);

    /// <summary>
    /// Estimated tokens for the outbound Completions/Responses payload (idle: no in-flight rounds).
    /// Uncached, authoritative, synchronous — rebuilds the full provider payload every call. Callers on a
    /// UI render path must use <see cref="CachedOutgoingContextTokens"/> / <see cref="RefreshOutgoingContextTokensAsync"/>
    /// instead; this stays the ground truth used by tests.
    /// </summary>
    public int EstimateOutgoingContextTokens() =>
        DysonOutgoingContextTokens.Count(this, TokenCounter, PreserveReasoningTraces);

    /// <summary>
    /// Live context while a turn runs: the built request count before each send, then provider
    /// input + output tokens after each response. Idle (0) falls back to <see cref="CachedOutgoingContextTokens"/>.
    /// </summary>
    public int LiveContextTokens
    {
        get
        {
            var live = Volatile.Read(ref _liveContextTokens);
            return live > 0 ? live : CachedOutgoingContextTokens;
        }
    }

    /// <summary>
    /// Sets <see cref="LiveContextTokens"/>, publishes <see cref="DysonSessionContextTokensChangedEvent"/>, and
    /// trips compaction once per turn when the count passes a non-Off limit: records the pending flag and DB marker
    /// (<see cref="RecordCompactionPending"/>), then publishes <see cref="DysonSessionContextLimitReachedEvent"/>.
    /// </summary>
    internal void ReportLiveContextTokens(DysonAgentTurn turn, int tokens)
    {
        ArgumentNullException.ThrowIfNull(turn);

        var limit = ResolveEffectiveMaxTargetContextTokens();
        var bus = PersistenceId == Guid.Empty ? null : Config.Bus;
        var scope = DysonBusScopes.Session(PersistenceId);
        var previous = Interlocked.Exchange(ref _liveContextTokens, tokens);
        if (previous != tokens)
            bus?.Publish(scope, new DysonSessionContextTokensChangedEvent(PersistenceId, tokens, limit));

        // Same tokens and limit as the trip below. A report that trips compaction never arms (the notice would be stale).
        if (limit > 0
            && tokens * 100L >= limit * (long)DysonCompactionFlow.ContextWarningPercent
            && WarnsBeforeCompaction(turn)
            && (tokens <= limit || !DysonCompactionFlow.CanCompact(this, turn))
            && Interlocked.CompareExchange(ref _contextWarningState, 1, 0) == 0)
        {
            AppendLog($"context: {DysonCompactionFlow.ContextWarningPercent}% of limit reached (live={tokens} max={limit}); notice queued for the next round");
        }

        if (limit <= 0 || tokens <= limit || _contextLimitTrippedTurnId == turn.Id)
            return;

        if (!DysonCompactionFlow.CanCompact(this, turn))
        {
            if (previous <= limit && DysonCompactionFlow.IsCompactionContinuation(turn))
                AppendLog($"compaction: continuation is over the limit before its first tool round (live={tokens} max={limit}); sending without compacting");
            return;
        }

        _contextLimitTrippedTurnId = turn.Id;
        AppendLog($"compaction: context limit reached (live={tokens} max={limit})");
        RecordCompactionPending(turn.Id);
        bus?.Publish(scope, new DysonSessionContextLimitReachedEvent(PersistenceId, turn.Id, tokens, limit));
    }

    /// <summary>Explore never compacts and the voice sidecar has nothing to act on; FullSummarize is the compaction.</summary>
    private bool WarnsBeforeCompaction(DysonAgentTurn turn) =>
        turn.CanTriggerSummarize
        && turn.Kind != DysonAgentTurnKind.FullSummarize
        && !string.Equals(Mode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase)
        && !DysonSessionPolicy.IsVoiceSidecar(Mode);

    /// <summary>
    /// Round start: appends the pending 80% notice to <paramref name="turn"/> as a
    /// <see cref="DysonReasoningSegmentKind.HarnessNotice"/> segment. True when delivered (the caller drops
    /// Responses chaining so the full rebuild carries it). A limit switched to Off meanwhile re-arms instead.
    /// </summary>
    internal bool TryDeliverContextWarning(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (Volatile.Read(ref _contextWarningState) != 1 || turn.Kind == DysonAgentTurnKind.FullSummarize)
            return false;

        var limit = ResolveEffectiveMaxTargetContextTokens();
        if (limit <= 0)
        {
            Interlocked.CompareExchange(ref _contextWarningState, 0, 1);
            return false;
        }

        if (Interlocked.CompareExchange(ref _contextWarningState, 2, 1) != 1)
            return false;

        turn.AppendHarnessNotice(DysonCompactionFlow.ContextWarningMarker, DysonCompactionFlow.FormatContextWarning(limit));
        AppendLog($"context: {DysonCompactionFlow.ContextWarningPercent}% notice delivered (after {turn.ToolCalls.Count} tool calls)");
        return true;
    }

    /// <summary>Re-arms the 80% notice (and drops an undelivered one); called when compaction excludes turns.</summary>
    internal void ResetContextWarning() => Volatile.Write(ref _contextWarningState, 0);

    /// <summary>
    /// Subscribes this session to its own <see cref="DysonSessionContextLimitReachedEvent"/> for one prompt turn
    /// (fast path; <see cref="ReportLiveContextTokens"/> also sets the flag directly). Null when there is no bus
    /// or no persistence id.
    /// </summary>
    internal IDisposable? WatchContextLimit()
    {
        if (Config.Bus is not { } bus || PersistenceId == Guid.Empty)
            return null;

        var sub = bus.Subscribe<DysonSessionContextLimitReachedEvent>(
            DysonBusScopes.Session(PersistenceId),
            evt => _compactionRequestedTurnId = evt.TurnId);
        return sub.IsSuccess ? sub.Value : null;
    }

    /// <summary>True when the live counter tripped compaction for <paramref name="turn"/>; the tool loop stops at the next safe point.</summary>
    internal bool IsCompactionRequested(DysonAgentTurn turn) =>
        turn.CanTriggerSummarize && turn.Id != Guid.Empty && _compactionRequestedTurnId == turn.Id;

    /// <summary>
    /// A recorded trip has not been compacted yet: this process, or the
    /// <see cref="DysonSessionEntity.CompactionPendingTurnId"/> marker loaded on activate or at prompt start.
    /// </summary>
    internal bool IsCompactionPending => _compactionRequestedTurnId != Guid.Empty;

    /// <summary>Ordered background writes of the pending-compaction marker (awaited by tests).</summary>
    internal Task CompactionMarkerWrites => _compactionMarkerWrites;

    /// <summary>Sets the in-memory flag and persists the marker so a restart or a missed bus event still compacts.</summary>
    internal void RecordCompactionPending(Guid turnId)
    {
        if (_compactionRequestedTurnId == turnId)
            return;

        _compactionRequestedTurnId = turnId;
        QueueCompactionMarkerWrite(turnId);
    }

    /// <summary>Compaction succeeded: clears the flag and the persisted marker.</summary>
    internal void ClearCompactionPending()
    {
        if (!IsCompactionPending)
            return;

        _compactionRequestedTurnId = Guid.Empty;
        QueueCompactionMarkerWrite(null);
    }

    /// <summary>
    /// Prompt start: when nothing is pending in memory, reads the DB marker (another host, a failed earlier write,
    /// or a restart). A failed read keeps the in-memory state.
    /// </summary>
    internal async Task<bool> RefreshCompactionPendingAsync(CancellationToken cancellationToken)
    {
        if (IsCompactionPending || SessionStore is not { } store || PersistenceId == Guid.Empty)
            return IsCompactionPending;

        var read = await store.GetCompactionPendingTurnIdAsync(PersistenceId, cancellationToken).ConfigureAwait(false);
        if (read.IsError)
            AppendLog($"compaction: pending marker read failed: {read.Error}");
        else if (read.Value is { } turnId && turnId != Guid.Empty)
            _compactionRequestedTurnId = turnId;

        return IsCompactionPending;
    }

    private void QueueCompactionMarkerWrite(Guid? turnId)
    {
        if (SessionStore is not { } store || PersistenceId == Guid.Empty)
            return;

        var sessionId = PersistenceId;
        var previous = _compactionMarkerWrites;
        _compactionMarkerWrites = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try
            {
                var write = await store.UpdateSessionMetaAsync(
                        new DysonSessionMetaUpdate
                        {
                            SessionId = sessionId,
                            UpdateCompactionPending = true,
                            CompactionPendingTurnId = turnId,
                        })
                    .ConfigureAwait(false);
                if (write.IsError)
                    AppendLog($"compaction: pending marker write failed: {write.Error}");
            }
            catch (Exception ex)
            {
                // Background write: a throw would also break every later write in the chain.
                AppendLog($"compaction: pending marker write failed: {ex.Message}");
            }
        });
    }

    /// <summary>Turn ended: <see cref="LiveContextTokens"/> falls back to the idle estimate.</summary>
    internal void EndLiveContextTokens() => Volatile.Write(ref _liveContextTokens, 0);

    /// <summary>
    /// Recomputes <see cref="CachedOutgoingContextTokens"/> and publishes <see cref="LiveContextTokens"/> as
    /// <see cref="DysonSessionContextTokensChangedEvent"/>. After a summary excludes turns, an idle chip would
    /// otherwise show the pre-compaction cache until the next request.
    /// </summary>
    internal async Task PublishContextTokensAfterExclusionAsync()
    {
        await RefreshOutgoingContextTokensAsync().ConfigureAwait(false);
        if (Config.Bus is { } bus && PersistenceId != Guid.Empty)
        {
            bus.Publish(
                DysonBusScopes.Session(PersistenceId),
                new DysonSessionContextTokensChangedEvent(
                    PersistenceId,
                    LiveContextTokens,
                    ResolveEffectiveMaxTargetContextTokens()));
        }
    }

    /// <summary>
    /// Whether finished turns replay their stored reasoning items in a full Responses rebuild.
    /// Set once per prompt turn by <see cref="RefreshPreserveReasoningTracesAsync"/> and held for the
    /// turn so the prefix stays stable mid-loop. Default true (missing setting).
    /// </summary>
    public bool PreserveReasoningTraces { get; internal set; } = true;

    /// <summary>
    /// Reads <see cref="DysonAppSettingKeys.PreserveReasoningTraces"/> into <see cref="PreserveReasoningTraces"/>.
    /// Meta Agent skips the read and is always true; no settings port or a failed read is true.
    /// </summary>
    internal async Task<bool> RefreshPreserveReasoningTracesAsync(CancellationToken cancellationToken)
    {
        var preserve = true;
        if (!string.Equals(Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase)
            && Config.AppSettings is { } settings)
        {
            var setting = await settings
                .GetSettingAsync(DysonAppSettingKeys.PreserveReasoningTraces, cancellationToken)
                .ConfigureAwait(false);
            preserve = setting.IsError
                || !string.Equals(setting.Value?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
        }

        PreserveReasoningTraces = preserve;
        return preserve;
    }

    /// <summary>
    /// Monotonic counter bumped whenever the outgoing transcript materially changes: a turn is added,
    /// history is cleared/rebuilt (restore), a turn is summarized, or context is optimized. Streaming
    /// deltas never bump this — a streaming preview is not part of the outgoing provider payload, so
    /// bumping there would defeat <see cref="RefreshOutgoingContextTokensAsync"/>.
    /// </summary>
    public int TranscriptGeneration => Volatile.Read(ref _transcriptGeneration);

    /// <summary>
    /// Bumps <see cref="TranscriptGeneration"/>. Call after any mutation that changes the outgoing
    /// provider payload (turn add/clear/rebuild, drop/restore/summarize a turn, context-optimize).
    /// Public so other engine-owned mutation sites (e.g. drop/restore-context tool handling) can invalidate
    /// the cache; UI hosts must not call this directly.
    /// </summary>
    public void BumpTranscriptGeneration() => Interlocked.Increment(ref _transcriptGeneration);

    /// <summary>
    /// Last value computed by <see cref="RefreshOutgoingContextTokensAsync"/> (0 before the first compute).
    /// A plain field read — safe to call from a UI render path.
    /// </summary>
    public int CachedOutgoingContextTokens => Volatile.Read(ref _cachedOutgoingContextTokens);

    /// <summary>
    /// Recomputes <see cref="CachedOutgoingContextTokens"/> on the thread pool when <see cref="TranscriptGeneration"/>
    /// has moved since the last successful compute; a cheap no-op otherwise. Concurrent callers coalesce into a
    /// single computation via an <see cref="Interlocked"/> in-flight guard (losing callers return
    /// <see langword="false"/> immediately instead of piling up N full payload builds); if the generation moves
    /// again while a compute is already running, that compute loops to pick up the new generation so the cache is
    /// never left permanently stale. Returns <see langword="true"/> when the cached value changed — hosts can use
    /// that to decide whether a re-render is worth it instead of polling every frame.
    /// ponytail: on an estimator exception the last known value is kept and the exception is swallowed — an
    /// unobserved thread-pool exception must not crash the host, and a stale readout is a UI polish issue, not a
    /// correctness one. Ceiling: the readout is stale for at most one refresh hop and deliberately does not track
    /// streaming deltas (upgrade path: incremental per-turn accounting if a whole-transcript recompute ever
    /// becomes visible at turn boundaries).
    /// </summary>
    public async Task<bool> RefreshOutgoingContextTokensAsync()
    {
        if (TranscriptGeneration == Volatile.Read(ref _cachedOutgoingContextTokensGeneration))
            return false;

        if (Interlocked.CompareExchange(ref _outgoingContextTokensRefreshInFlight, 1, 0) != 0)
            return false;

        try
        {
            var changed = false;
            while (true)
            {
                var generationToCompute = TranscriptGeneration;
                int computed;
                try
                {
                    computed = await Task.Run(EstimateOutgoingContextTokens).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (computed != Volatile.Read(ref _cachedOutgoingContextTokens))
                {
                    Volatile.Write(ref _cachedOutgoingContextTokens, computed);
                    changed = true;
                }

                Volatile.Write(ref _cachedOutgoingContextTokensGeneration, generationToCompute);

                if (generationToCompute == TranscriptGeneration)
                    break;
            }

            return changed;
        }
        finally
        {
            Volatile.Write(ref _outgoingContextTokensRefreshInFlight, 0);
        }
    }

    private void RaiseParentEventsChanged() => ParentEventsChanged?.Invoke(this, EventArgs.Empty);

    private static string BuildInjectedSubagentPrompt(string payload, bool reportReenabled)
    {
        var body = payload.Trim();
        var prefix = DysonQueuedTurnAfterSummary.InjectedSubagentPromptPrefix;
        if (reportReenabled)
        {
            return
                prefix + " Follow them and continue your task.\n"
                + "SubmitSubagentReport is enabled again for this assignment and must be called when the new work is done or blocked.\n\n"
                + body;
        }

        return
            prefix + " Follow them and continue your task.\n\n"
            + body;
    }

    private static DysonAgentTurn CreateInjectedSubagentTurn(string payload, bool reportReenabled) =>
        new()
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = BuildInjectedSubagentPrompt(payload, reportReenabled),
            StartedUtc = DateTime.UtcNow,
        };

    /// <summary>Normal turn for host/user text or BeginBuildPlan continuation.</summary>
    public static DysonAgentTurn CreateNormalTurn(string instruction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instruction);
        return new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = instruction.Trim(),
            StartedUtc = DateTime.UtcNow,
        };
    }

    public const int MaxSubmitSubagentReportFailuresPerTurn = 2;

    public const string AutoSubmitSubagentReportHarnessNote =
        "\n\n[Harness: auto-submitted after 2 failed SubmitSubagentReport calls this turn.]";

    public Task<Result<string, string>> SubmitSubagentReportAsync(
        string summary,
        bool failed = false,
        CancellationToken cancellationToken = default,
        bool bypassIncompleteTodos = false,
        bool blocked = false) =>
        SubmitSubagentReportAsync(
            summary,
            failed,
            cancellationToken,
            bypassIncompleteTodos,
            allowStoppedOrInterrupted: false,
            blocked: blocked);

    private async Task<Result<string, string>> SubmitSubagentReportAsync(
        string summary,
        bool failed,
        CancellationToken cancellationToken,
        bool bypassIncompleteTodos,
        bool allowStoppedOrInterrupted,
        bool blocked = false)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(summary))
            return Result<string, string>.AsError("SubmitSubagentReport: summary is required.");

        var incomplete = Todos
            .Where(t => t.Status is DysonSessionTodoStatus.Pending or DysonSessionTodoStatus.Ongoing)
            .Select(t => $"{t.TaskCode} ({t.DisplayName})={t.Status}")
            .ToArray();

        // Failed and blocked reports may leave todos incomplete (blocker handoff). Successful reports require all Complete.
        if (incomplete.Length > 0 && !failed && !blocked && !bypassIncompleteTodos)
        {
            return Result<string, string>.AsError(
                "SubmitSubagentReport: incomplete todos: " + string.Join("; ", incomplete));
        }

        var trimmed = summary.Trim();
        var failedReport = failed;
        var deferMerge = false;
        if (!failedReport && !blocked)
        {
            // None + short gate wait: a cancelled tool call or a busy MergeGates must not
            // lose this report. A busy gate records it Completed with the merge pending.
            var mergeOutcome = await TryMergeMetaAgentDroneWorktreeAsync(
                    DysonSessionWorktree.DroneReportMergeGateWait)
                .ConfigureAwait(false);
            if (mergeOutcome is not null)
            {
                trimmed = trimmed + "\n\n" + mergeOutcome.Value.Note;
                if (mergeOutcome.Value.Note.StartsWith(MergePendingNotePrefix, StringComparison.Ordinal))
                    deferMerge = true;
                else if (!mergeOutcome.Value.Succeeded)
                    failedReport = true;
            }
        }

        var status = blocked
            ? DysonSessionStatus.Blocked
            : failedReport ? DysonSessionStatus.Failed : DysonSessionStatus.Completed;

        // Terminal handoff already accepted: reject retries (Failed→Completed supersede still allowed).
        // allowStoppedOrInterrupted is the harness synthetic path only: the Stopped/Interrupted
        // rejection exists to stop the agent retrying after a stop, not to stop the harness
        // closing the loop. Completed / Failed-already-failed still reject (idempotency).
        if (Status == DysonSessionStatus.Completed
            || Status == DysonSessionStatus.Blocked
            || (Status == DysonSessionStatus.Failed && failedReport)
            || (Status == DysonSessionStatus.Stopped && !allowStoppedOrInterrupted)
            || (Status == DysonSessionStatus.Interrupted && !allowStoppedOrInterrupted))
        {
            return Result<string, string>.AsError(
                Status is DysonSessionStatus.Stopped or DysonSessionStatus.Interrupted
                    ? $"SubmitSubagentReport: session already {Status}. {TerminalReportRejectHint}"
                    : $"SubmitSubagentReport: already submitted. {TerminalReportRejectHint}");
        }

        if (!TryAcceptSubagentReport(status, trimmed, allowStoppedOrInterrupted))
        {
            // Race: another thread accepted between the check and TryAccept.
            return Result<string, string>.AsError(
                Status is DysonSessionStatus.Completed or DysonSessionStatus.Failed or DysonSessionStatus.Blocked
                    ? $"SubmitSubagentReport: already submitted. {TerminalReportRejectHint}"
                    : $"SubmitSubagentReport: session already {Status}. {TerminalReportRejectHint}");
        }

        if (Parent is not null)
        {
            if (blocked)
                Parent.NotifySubagentBlocked(Id, trimmed, PersistenceId == Guid.Empty ? null : PersistenceId);
            else if (failedReport)
                Parent.NotifySubagentFailed(Id, trimmed, PersistenceId == Guid.Empty ? null : PersistenceId);
            else
                Parent.NotifySubagentCompleted(Id, trimmed, PersistenceId == Guid.Empty ? null : PersistenceId);
        }

        if (deferMerge)
        {
            var retryCts = new CancellationTokenSource();
            lock (_terminalGate)
                _deferredMergeCts = retryCts;
            _ = Task.Run(() => RetryDeferredWorktreeMergeAsync(retryCts));
        }

        var acceptedJson = JsonSerializer.Serialize(new
        {
            subagentId = Id,
            persistenceId = PersistenceId,
            status = Status.ToString(),
            summary = trimmed,
        });
        return Result<string, string>.AsValue(
            acceptedJson + "\n\n" + AcceptedReportEndTurnHint);
    }

    /// <summary>
    /// Meta Agent Drone completed-report merge. Null when this session is not a drone with a worktree
    /// (failed/Stopped reports never merge). Success clears columns; conflict leaves the worktree.
    /// </summary>
    private async Task<(bool Succeeded, string Note)?> TryMergeMetaAgentDroneWorktreeAsync(
        TimeSpan gateWait,
        CancellationToken gateWaitCancellation = default)
    {
        // None: the report is (or is about to be) accepted; a run cancel must not abandon the merge.
        var cancellationToken = CancellationToken.None;
        if (!string.Equals(Mode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.IsNullOrWhiteSpace(WorktreeAbsolutePath))
            return null;

        var path = WorktreeAbsolutePath;
        var branch = WorktreeBranch;
        var anchor = RegisteredWorkDirectoryAbsolutePath;
        if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(anchor))
        {
            return (false,
                $"Worktree merge failed: missing branch or registered work directory. Worktree left at {path}.");
        }

        var merge = await DysonSessionWorktree.MergeAsync(
                anchor, path, branch, forceRemoveIfDirty: false, abortConflict: true, cancellationToken, gateWait,
                gateWaitCancellation)
            .ConfigureAwait(false);
        if (merge.IsError)
        {
            if (merge.Error is "Worktree merge timed out waiting for another merge.")
            {
                return (true, MergePendingNote);
            }

            if (merge.Error.StartsWith(DysonSessionWorktree.MergeConflictAbortedPrefix, StringComparison.Ordinal))
            {
                return (false, await BuildMergeConflictAbortedNoteAsync(
                        path, branch, anchor, merge.Error, cancellationToken)
                    .ConfigureAwait(false));
            }

            return (false, $"Worktree merge failed for {branch} at {path}:\n{merge.Error}");
        }

        await ClearWorktreeColumnsOnSelfAndDescendantsAsync(cancellationToken).ConfigureAwait(false);
        return (true, $"Worktree {branch} merged.");
    }

    private const string MergePendingNotePrefix = "Worktree merge pending";

    private const string MergePendingNote =
        MergePendingNotePrefix + ": another merge holds the gate. The report is recorded; the merge retries when the gate frees.";

    /// <summary>
    /// Second attempt after a gate-busy merge. The report is already accepted, so this never
    /// calls <see cref="SubmitSubagentReportAsync"/>. A real failure flips the accepted
    /// Completed to Failed and tells the parent; success replaces the pending note.
    /// </summary>
    private async Task RetryDeferredWorktreeMergeAsync(CancellationTokenSource retryCts)
    {
        (bool Succeeded, string Note)? outcome;
        try
        {
            // No timeout: merge as soon as the holder releases the gate. A reopen cancels only
            // the wait; the worktree stays bound so the next completed report merges it.
            outcome = await TryMergeMetaAgentDroneWorktreeAsync(Timeout.InfiniteTimeSpan, retryCts.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            outcome = (false, $"Worktree merge failed for {WorktreeBranch} at {WorktreeAbsolutePath}:\n{ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            if (outcome is null || retryCts.IsCancellationRequested)
                return;

            if (!outcome.Value.Succeeded)
            {
                if (TrySupersedeAcceptedReportWithMergeFailure(outcome.Value.Note, retryCts))
                {
                    Parent?.NotifySubagentFailed(
                        Id, outcome.Value.Note, PersistenceId == Guid.Empty ? null : PersistenceId);
                    await PersistTerminalChildStatusAsync(this, DysonSessionStatus.Failed, outcome.Value.Note)
                        .ConfigureAwait(false);
                }

                return;
            }

            string? updated = null;
            lock (_terminalGate)
            {
                if (IsCurrentDeferredMerge(retryCts)
                    && LastReportSummary is { } current
                    && current.Contains(MergePendingNote, StringComparison.Ordinal))
                {
                    updated = LastReportSummary = current.Replace(
                        MergePendingNote, outcome.Value.Note, StringComparison.Ordinal);
                }
            }

            if (updated is not null && SessionStore is { } store && PersistenceId != Guid.Empty)
            {
                await store.AppendLogAsync(DysonSessionLogPayload.CreateEntry(
                        PersistenceId,
                        DysonSessionLogKind.SessionStatusChanged,
                        new DysonSessionLogSessionStatusChanged(DysonSessionStatus.Completed, updated)))
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Merge outcome already applied in memory; only persistence failed.
            AppendLog($"deferred worktree merge: persist failed: {ex.Message}");
        }
    }

    /// <summary>Set when a busy-gate merge is retried; reopen cancels it. Guarded by <see cref="_terminalGate"/>.</summary>
    private CancellationTokenSource? _deferredMergeCts;

    /// <summary>Caller holds <see cref="_terminalGate"/>. True while the report that deferred this merge still stands.</summary>
    private bool IsCurrentDeferredMerge(CancellationTokenSource retryCts) =>
        Status == DysonSessionStatus.Completed
        && ReferenceEquals(_deferredMergeCts, retryCts)
        && !retryCts.IsCancellationRequested;

    /// <summary>
    /// One-way Completed to Failed after a merge that was deferred past accept.
    /// Anything other than an accepted Completed report is left alone.
    /// </summary>
    private bool TrySupersedeAcceptedReportWithMergeFailure(string note, CancellationTokenSource retryCts)
    {
        DysonSessionStatus previous = default;
        var changed = false;
        lock (_terminalGate)
        {
            if (!IsCurrentDeferredMerge(retryCts))
                return false;

            previous = Status;
            Status = DysonSessionStatus.Failed;
            LastReportSummary = note;
            changed = true;
        }

        if (changed)
        {
            StatusChanged?.Invoke(this, new DysonSessionStatusChangedEventArgs
            {
                PreviousStatus = previous,
                Status = DysonSessionStatus.Failed,
                Summary = note,
            });
        }

        return changed;
    }

    private async Task<string> BuildMergeConflictAbortedNoteAsync(
        string worktreePath,
        string worktreeBranch,
        string registeredCheckout,
        string mergeError,
        CancellationToken cancellationToken)
    {
        var paths = mergeError[DysonSessionWorktree.MergeConflictAbortedPrefix.Length..]
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var listed = await DysonGitInfo.TryListWorktreesAsync(registeredCheckout, cancellationToken)
            .ConfigureAwait(false);
        var registeredHead = HeadForListedPath(listed, registeredCheckout);
        var worktreeHead = HeadForListedPath(listed, worktreePath);
        var branchRead = await DysonGitInfo.TryGetBranchAsync(registeredCheckout, cancellationToken)
            .ConfigureAwait(false);
        var registeredBranch = branchRead.IsError || string.IsNullOrWhiteSpace(branchRead.Value)
            ? "unknown"
            : branchRead.Value.Trim();
        var pathBullets = paths.Length == 0 ? "  - unknown" : string.Join("\n", paths.Select(p => "  - " + p));
        var pathLines = paths.Length == 0 ? "unknown" : string.Join("\n", paths);

        return $"""
            Merge conflict. The harness merge of {worktreeBranch} into {registeredBranch} ({registeredCheckout}) conflicted and was aborted, so that checkout is usable again at {registeredHead}. This worktree was not removed and was not force-pushed. You cannot edit files. Do not resolve this conflict yourself.

            - agentId: {Id}
            - persistenceId: {PersistenceId:D}
            - worktreePath: {worktreePath}
            - worktreeBranch: {worktreeBranch}
            - worktreeHead: {worktreeHead}
            - registeredCheckout: {registeredCheckout}
            - registeredBranch: {registeredBranch}
            - registeredHead: {registeredHead}
            - conflictingPaths:
            {pathBullets}

            Spawn a new Meta Agent Drone to resolve it. Call StartAsyncMetaAgentDrone with purpose build, useWorktree false, and existingWorktreePath set to {worktreePath}. Do not omit useWorktree. Do not pass useWorktree true. A second isolated worktree cannot see this checkout. Pass todos with at least one item, for example one per conflicted path.

            Task text for that drone, with the facts above filled in:

            Resolve this merge inside the existing worktree only. Your tools are already rooted at {worktreePath} on branch {worktreeBranch} (HEAD {worktreeHead}). Do not create a branch. Do not add a worktree. Do not touch the registered checkout at {registeredCheckout}. Merge {registeredBranch} (HEAD {registeredHead}) into the current branch, fix only these paths:
            {pathLines}
            Commit on {worktreeBranch}. Do not remove the worktree. Do not force-push. Then SubmitSubagentReport completed.

            Do not StopMetaAgentDrone agentId {Id}. Do not pass discardWorktree. Do not force-push. Leave that drone’s worktree in place until the resolver has committed.

            When the resolver reports completed, MessageMetaAgentDrone agentId {Id} with exactly: Do not edit files. SubmitSubagentReport completed so the harness merge of {worktreeBranch} runs again. That report is the retry. If it conflicts again, this same note is the result.
            """;

        static string HeadForListedPath(
            Result<IReadOnlyList<DysonGitWorktreeEntry>, string> listed,
            string path)
        {
            if (listed.IsError)
                return "unknown";

            foreach (var entry in listed.Value)
            {
                if (!SameGitPath(entry.Path, path))
                    continue;

                return string.IsNullOrWhiteSpace(entry.Head) ? "unknown" : entry.Head.Trim();
            }

            return "unknown";
        }

        static bool SameGitPath(string a, string b)
        {
            try
            {
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), comparison);
            }
            catch
            {
                return false;
            }
        }
    }

    private async Task ClearWorktreeColumnsOnSelfAndDescendantsAsync(CancellationToken cancellationToken)
    {
        ClearWorktreeColumns(this);
        await PersistWorktreeClearAsync(this, cancellationToken).ConfigureAwait(false);

        var pending = new Queue<DysonAgentSession>(SubSessions);
        while (pending.Count > 0)
        {
            var child = pending.Dequeue();
            ClearWorktreeColumns(child);
            await PersistWorktreeClearAsync(child, cancellationToken).ConfigureAwait(false);
            foreach (var grandchild in child.SubSessions)
                pending.Enqueue(grandchild);
        }

        if (SessionStore is null || PersistenceId == Guid.Empty)
            return;

        var ids = new Queue<Guid>();
        ids.Enqueue(PersistenceId);
        while (ids.Count > 0)
        {
            var parentId = ids.Dequeue();
            var children = await SessionStore.ListChildSessionsAsync(parentId, cancellationToken)
                .ConfigureAwait(false);
            if (children.IsError)
                continue;

            foreach (var row in children.Value)
            {
                ids.Enqueue(row.Id);
                if (row.Id == PersistenceId)
                    continue;

                await SessionStore.UpdateSessionMetaAsync(
                        new DysonSessionMetaUpdate
                        {
                            SessionId = row.Id,
                            UpdateWorktreeEnabled = true,
                            WorktreeEnabled = false,
                            UpdateWorktreeLocation = true,
                            WorktreeAbsolutePath = null,
                            WorktreeBranch = null,
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private static void ClearWorktreeColumns(DysonAgentSession session)
    {
        session.WorktreeEnabled = false;
        session.WorktreeAbsolutePath = null;
        session.WorktreeBranch = null;
    }

    private static async Task PersistWorktreeClearAsync(
        DysonAgentSession session,
        CancellationToken cancellationToken)
    {
        var store = session.SessionStore;
        if (store is null || session.PersistenceId == Guid.Empty)
            return;

        await store.UpdateSessionMetaAsync(
                new DysonSessionMetaUpdate
                {
                    SessionId = session.PersistenceId,
                    UpdateWorktreeEnabled = true,
                    WorktreeEnabled = false,
                    UpdateWorktreeLocation = true,
                    WorktreeAbsolutePath = null,
                    WorktreeBranch = null,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Harness-generated failed report when a child went terminal or idle-without-report
    /// after reminders. Skips the <see cref="DysonSessionStatus.Stopped"/> (and Interrupted)
    /// rejection in <see cref="SubmitSubagentReportAsync"/> because that guard exists to stop
    /// the agent retrying after a stop, not to stop the harness closing the loop. Does not skip
    /// Completed / already-Failed rejection — that guard is the idempotency bookkeeping.
    /// Bypasses incomplete-todo checks. Reuses TryAccept → NotifySubagentFailed → EnqueueInterrupt.
    /// </summary>
    internal async Task<Result<string, string>> SubmitSyntheticReportAsync(
        string reason,
        CancellationToken cancellationToken = default)
    {
        var summary = string.IsNullOrWhiteSpace(reason)
            ? DysonChildReportWatch.IdleWithoutReportReason
            : reason.Trim();

        var submitted = await SubmitSubagentReportAsync(
                summary,
                failed: true,
                cancellationToken,
                bypassIncompleteTodos: true,
                allowStoppedOrInterrupted: true)
            .ConfigureAwait(false);

        if (!submitted.IsError)
        {
            await PersistTerminalChildStatusAsync(
                    this,
                    Status,
                    LastReportSummary ?? summary)
                .ConfigureAwait(false);
        }

        return submitted;
    }

    /// <summary>
    /// After a child turn completes with nothing queued: one task-end reflection when todos are open,
    /// then remind (max 2), then synthesize a failed report. Every host path (KickOff, runtime, UI host)
    /// calls this, so the reflection covers them all. No-op for roots, already-reported children, or
    /// sessions with pending work.
    /// </summary>
    public async Task ApplyChildReportWatchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var action = DysonChildReportWatch.Evaluate(
            isChild: Parent is not null,
            status: Status,
            hasReported: Status is DysonSessionStatus.Completed or DysonSessionStatus.Failed or DysonSessionStatus.Blocked
                || _subagentReportAccepted,
            // A held parent message starts when this run detaches; do not remind or synthesize first.
            hasPendingWork: HasPendingTurn || InFlightPromptTurn is not null || HeldInterruptCount > 0,
            remindersSent: _childReportRemindersSent,
            hasActiveDescendant: IsAwaitingDescendants);

        switch (action)
        {
            case DysonChildReportAction.Wait:
                // A worker report (or parent event) wakes this session; the reminder count is left alone.
                AppendLog("child report watch: holding — descendant active or child report undelivered");
                break;
            case DysonChildReportAction.Remind
                when DysonTaskEndReflectFlow.TryCreateForChild(this, out var reflection) && reflection is not null:
                // Open todos: the model chooses (continue, subagent, report). Not counted as a reminder.
                EnqueuePendingTurn(reflection);
                AppendLog("child report watch: open todos, task-end reflection queued");
                break;
            case DysonChildReportAction.Remind:
                EnqueuePendingTurn(DysonChildReportWatch.CreateReminderTurn());
                _childReportRemindersSent++;
                break;
            case DysonChildReportAction.Synthesize:
                await SubmitSyntheticReportAsync(
                        Status is DysonSessionStatus.Stopped or DysonSessionStatus.Interrupted
                            ? (LastReportSummary ?? DysonChildReportWatch.ApplicationRestartReason)
                            : DysonChildReportWatch.IdleWithoutReportReason,
                        cancellationToken)
                    .ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// After two failed <c>SubmitSubagentReport</c> results this turn, auto-accepts the last
    /// parseable report (bypassing incomplete todos) or marks Failed if none is parseable,
    /// then cancels the current background run. Never marks <see cref="DysonSessionStatus.Stopped"/>.
    /// </summary>
    public async Task<bool> TryAutoSubmitAfterRepeatedFailuresAsync(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);

        var failedCount = 0;
        var hasSuccessfulSubmit = false;
        foreach (var row in turn.ResponseLog.ToArray())
        {
            if (!string.Equals(row.ToolName, "SubmitSubagentReport", StringComparison.Ordinal))
                continue;

            if (row.IsError)
                failedCount++;
            else if (row.EndsCurrentTurn)
                hasSuccessfulSubmit = true;
        }

        if (failedCount < MaxSubmitSubagentReportFailuresPerTurn)
            return false;

        // Success on this turn wins over the strike (SoftClose already ended the loop).
        if (hasSuccessfulSubmit)
            return false;

        // The auto-submit reports for this turn: no turn-end summary may run for it (plan 487).
        turn.CanTriggerSummarize = false;

        string? parsedSummary = null;
        var parsedFailed = false;
        var parsedBlocked = false;
        for (var i = turn.ToolCalls.Count - 1; i >= 0; i--)
        {
            var call = turn.ToolCalls[i];
            if (!string.Equals(call.ToolName, "SubmitSubagentReport", StringComparison.Ordinal))
                continue;

            if (!TryParseSubmitSubagentReportArgs(call.ArgumentsJson, out var summary, out var failed, out var blocked))
                continue;

            parsedSummary = summary;
            parsedFailed = failed;
            parsedBlocked = blocked;
            break;
        }

        if (parsedSummary is not null)
        {
            var summaryWithNote = parsedSummary + AutoSubmitSubagentReportHarnessNote;
            var submitted = await SubmitSubagentReportAsync(
                    summaryWithNote,
                    parsedFailed,
                    CancellationToken.None,
                    bypassIncompleteTodos: true,
                    blocked: parsedBlocked)
                .ConfigureAwait(false);

            // Already-terminal reject: still cancel and return true; do not overwrite status.
            if (!submitted.IsError)
            {
                await PersistTerminalChildStatusAsync(
                        this,
                        Status,
                        LastReportSummary ?? summaryWithNote)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            const string failSummary =
                "Harness auto-failed after 2 failed SubmitSubagentReport calls this turn (no parseable summary).";
            if (TryMarkTerminal(DysonSessionStatus.Failed, failSummary))
            {
                // The harness report for this turn: same purge and block as an accepted report.
                int purged;
                lock (_terminalGate)
                    purged = BlockAutomaticTurnsLocked();
                LogReportPurge(purged);
                await PersistTerminalChildStatusAsync(
                        this,
                        DysonSessionStatus.Failed,
                        LastReportSummary ?? failSummary)
                    .ConfigureAwait(false);
                Parent?.NotifySubagentFailed(
                    Id,
                    LastReportSummary,
                    PersistenceId == Guid.Empty ? null : PersistenceId);
            }
        }

        CancelBackgroundRun();
        return true;
    }

    private static bool TryParseSubmitSubagentReportArgs(
        string? argumentsJson,
        out string summary,
        out bool failed,
        out bool blocked)
    {
        summary = "";
        failed = false;
        blocked = false;
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (!doc.RootElement.TryGetProperty("summary", out var summaryProp)
                || summaryProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var value = summaryProp.GetString();
            if (string.IsNullOrWhiteSpace(value))
                return false;

            summary = value.Trim();
            if (doc.RootElement.TryGetProperty("status", out var statusProp)
                && statusProp.ValueKind == JsonValueKind.String)
            {
                var status = statusProp.GetString();
                failed = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase);
                blocked = string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public Task<(DysonSessionStatus Status, string? Summary)> WaitForTerminalAsync(
        CancellationToken cancellationToken = default)
    {
        Task<(DysonSessionStatus Status, string? Summary)> wait;
        lock (_terminalGate)
        {
            if (IsTerminal)
                return Task.FromResult((Status, LastReportSummary));
            wait = _terminalTcs.Task;
        }

        return wait.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Reopens a Completed/Failed/Interrupted session so a new CompleteTask / SubmitSubagentReport cycle can run
    /// after parent <c>TriggerSubagentEvent</c> or when a new in-flight prompt begins.
    /// Interrupted (application restart) reopens so a resumed drone reads Active; Stopped stays locked.
    /// Sets <see cref="Status"/> to Active in memory; durable Active is written by the parent inject
    /// path or the prompt path (<see cref="PersistReopenAsync"/>).
    /// </summary>
    public bool TryReopenForNewParentTask()
    {
        DysonSessionStatus previous = default;
        DysonSessionStatus next = default;
        string? summary = null;
        var changed = false;
        CancellationTokenSource? deferredMerge = null;
        lock (_terminalGate)
        {
            if (Status is not (DysonSessionStatus.Completed
                or DysonSessionStatus.Failed
                or DysonSessionStatus.Blocked
                or DysonSessionStatus.Interrupted))
                return false;

            previous = Status;
            Status = DysonSessionStatus.Active;
            _subagentReportAccepted = false;
            LiftReportBlockLocked();
            deferredMerge = _deferredMergeCts;
            _deferredMergeCts = null;
            next = Status;
            summary = LastReportSummary;
            _terminalTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            changed = true;
        }

        // Outside the lock: cancel continuations may run inline. ponytail: the CTS is never disposed (no timer, GC frees it).
        deferredMerge?.Cancel();
        Parent?.ClearWaitConsumedCompletion(Id);
        if (changed)
        {
            StatusChanged?.Invoke(this, new DysonSessionStatusChangedEventArgs
            {
                PreviousStatus = previous,
                Status = next,
                Summary = summary,
            });
        }

        return true;
    }

    /// <summary>Marks terminal status once; returns false if already terminal.</summary>
    public bool TryMarkTerminal(DysonSessionStatus status, string? summary)
    {
        if (status is not (DysonSessionStatus.Completed
            or DysonSessionStatus.Stopped
            or DysonSessionStatus.Failed
            or DysonSessionStatus.Interrupted))
            throw new ArgumentOutOfRangeException(nameof(status), status, "Must be a terminal status.");

        DysonSessionStatus previous = default;
        DysonSessionStatus next = default;
        string? raisedSummary = null;
        var changed = false;
        lock (_terminalGate)
        {
            if (IsTerminal)
                return false;

            previous = Status;
            Status = status;
            LastReportSummary = summary;
            _terminalTcs.TrySetResult((status, summary));
            next = Status;
            raisedSummary = LastReportSummary;
            changed = true;
        }

        if (changed)
        {
            StatusChanged?.Invoke(this, new DysonSessionStatusChangedEventArgs
            {
                PreviousStatus = previous,
                Status = next,
                Summary = raisedSummary,
            });
        }

        return true;
    }

    /// <summary>
    /// Accepts a child <c>SubmitSubagentReport</c>: first terminal mark, or supersede
    /// <see cref="DysonSessionStatus.Failed"/> with <see cref="DysonSessionStatus.Completed"/> only.
    /// Completed stays locked; Failed→Failed is rejected. Stopped/Interrupted stay locked unless
    /// <paramref name="allowStoppedOrInterrupted"/> (harness synthetic path only), and even then
    /// they <em>keep</em> that status: a deliberate halt is not a failure. The synthetic report
    /// still lands (summary, terminal signal, parent notification) — it closes the parent's loop
    /// rather than relabelling why the child ended.
    /// </summary>
    public bool TryAcceptSubagentReport(
        DysonSessionStatus status,
        string? summary,
        bool allowStoppedOrInterrupted = false)
    {
        if (status is not (DysonSessionStatus.Completed or DysonSessionStatus.Failed or DysonSessionStatus.Blocked))
            throw new ArgumentOutOfRangeException(nameof(status), status, "Must be Completed, Failed or Blocked.");

        DysonSessionStatus previous = default;
        DysonSessionStatus next = default;
        string? raisedSummary = null;
        var changed = false;
        var purged = 0;
        lock (_terminalGate)
        {
            if (Status is DysonSessionStatus.Completed or DysonSessionStatus.Blocked)
                return false;

            if (Status is DysonSessionStatus.Stopped or DysonSessionStatus.Interrupted)
            {
                // One synthetic report only: StopSubagentAsync and the cancelled-run error path in
                // KickOffChildPrompt both reach here for the same stop, and the parent must not be
                // told twice.
                if (!allowStoppedOrInterrupted || status != DysonSessionStatus.Failed || _subagentReportAccepted)
                    return false;
            }
            else if (Status == DysonSessionStatus.Failed && status == DysonSessionStatus.Failed)
            {
                return false;
            }

            previous = Status;
            // A user/parent halt keeps Stopped (likewise Interrupted); only a child that was still
            // Active takes the reported status.
            Status = previous is DysonSessionStatus.Stopped or DysonSessionStatus.Interrupted
                ? previous
                : status;
            _subagentReportAccepted = true;
            // Same section as the status flip: an enqueue is either purged here or refused after it.
            purged = BlockAutomaticTurnsLocked();
            LastReportSummary = summary;
            _terminalTcs.TrySetResult((Status, summary));
            next = Status;
            raisedSummary = LastReportSummary;
            changed = true;
        }

        LogReportPurge(purged);
        if (changed)
        {
            StatusChanged?.Invoke(this, new DysonSessionStatusChangedEventArgs
            {
                PreviousStatus = previous,
                Status = next,
                Summary = raisedSummary,
            });
        }

        return true;
    }

    /// <summary>
    /// Takes this session's prompt gate so a KickOff / inject loop and a host report turn cannot
    /// both reach the provider. Callers that are about to cancel the run holding the gate must not
    /// wait here: cancel first, then enter (an interrupt waiting on the turn it cancels deadlocks).
    /// </summary>
    protected internal Task EnterPromptGateAsync(CancellationToken cancellationToken) =>
        _promptGate.WaitAsync(cancellationToken);

    /// <summary>Releases the gate taken by <see cref="EnterPromptGateAsync"/>.</summary>
    protected internal void ExitPromptGate() => _promptGate.Release();

    /// <summary>
    /// Test seam: every KickOff awaits this before the prompt gate. Lets a test hold one cancelled
    /// gate-wait past the canceller's detach.
    /// </summary>
    internal Func<DysonAgentTurn, Task>? BeforeKickOffGateForTest { get; set; }

    /// <summary>Stores the CTS used to cancel the background <see cref="PromptAsync"/> for StopSubagent.</summary>
    protected void AttachBackgroundRun(CancellationTokenSource runCts)
    {
        ArgumentNullException.ThrowIfNull(runCts);
        _runCts = runCts;
    }

    /// <summary>
    /// Completes when <see cref="HasActiveBackgroundRun"/> is false: immediately when already idle,
    /// else when the current run detaches. A caller retrying a deferred prompt may be deferred again
    /// if a newer run attached meanwhile; it then waits again.
    /// </summary>
    public Task WaitForBackgroundRunIdleAsync(CancellationToken cancellationToken)
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _backgroundIdleWaiters.Enqueue(idle);
        if (!HasActiveBackgroundRun)
            idle.TrySetResult();

        if (!cancellationToken.CanBeCanceled)
            return idle.Task;

        return idle.Task.WaitAsync(cancellationToken);
    }

    protected void CancelBackgroundRun()
    {
        try
        {
            _runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already disposed
        }
    }

    /// <summary>
    /// Clears the stored CTS when this background run ends so <see cref="HasActiveBackgroundRun"/> is false
    /// (a later parent inject can start a new KickOff). No-op if a newer run already replaced it.
    /// </summary>
    protected void DetachBackgroundRun(CancellationTokenSource runCts)
    {
        ArgumentNullException.ThrowIfNull(runCts);
        if (!ReferenceEquals(_runCts, runCts))
            return;

        _runCts = null;
        lock (_injectInterruptGate)
            ReleaseHeldInterruptsAfterRunLocked();
        ReleaseBackgroundIdleWaiters();
    }

    /// <summary>Completes every idle waiter (the current run just detached).</summary>
    private void ReleaseBackgroundIdleWaiters()
    {
        while (_backgroundIdleWaiters.TryDequeue(out var waiter))
            waiter.TrySetResult();
    }

    /// <summary>
    /// Builds the first-turn prompt for a spawned child. All modes get
    /// <see cref="DysonAgentSystemPrompts.SubagentReportRequiredMandate"/>; Explore/Drone/MetaAgentDrone get extras.
    /// A Drone whose <paramref name="parentMode"/> is MetaAgentDrone is a coordinated worker and also gets
    /// <see cref="DysonAgentSystemPrompts.MetaAgentDroneWorkerFirstTurnMandate"/>.
    /// </summary>
    protected internal static string BuildChildFirstPrompt(string parentMode, string agentMode, string task, string? context)
    {
        var sb = new StringBuilder();
        sb.AppendLine(DysonAgentSystemPrompts.SubagentReportRequiredMandate.Trim());
        sb.AppendLine();

        if (string.Equals(agentMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine(DysonAgentSystemPrompts.ExploreFirstTurnReportMandate.Trim());
            sb.AppendLine();
        }
        else if (string.Equals(agentMode, DysonAgentModes.Drone, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine(DysonAgentSystemPrompts.DroneFirstTurnContextMandate.Trim());
            sb.AppendLine();
            if (string.Equals(parentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine(DysonAgentSystemPrompts.MetaAgentDroneWorkerFirstTurnMandate.Trim());
                sb.AppendLine();
            }
        }
        else if (string.Equals(agentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
        {
            sb.AppendLine(DysonAgentSystemPrompts.MetaAgentDroneFirstTurnMandate.Trim());
            if (MetaAgentDroneUseWorktree.Value == false)
            {
                var rebound = MetaAgentDroneExistingWorktreePath.Value;
                sb.AppendLine(
                    string.IsNullOrWhiteSpace(rebound)
                        ? "useWorktree is false: work in the parent's checkout. Do not switch or move branches. Completion does not merge."
                        : $"useWorktree is false: tools are rooted at {rebound.Trim()}. This is not the registered checkout. Do not create a worktree. Completion does not merge or delete one.");
            }

            sb.AppendLine();
        }

        sb.AppendLine(task.Trim());
        if (!string.IsNullOrWhiteSpace(context))
        {
            sb.AppendLine();
            sb.AppendLine("## Context");
            sb.AppendLine(context.Trim());
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Preloads StartSubagent <paramref name="contextFiles"/> onto the child’s first turn as File context.
    /// Omitted or empty is a no-op. Fails before the caller persists the child.
    /// Workspace images attach as user images (same path as composer images); PDFs are rejected
    /// with ConvertImage advice; everything else loads as text via <see cref="DysonSkillLoader"/>.
    /// </summary>
    internal static async Task<VoidResult<string>> AttachContextFilesToChildTurnAsync(
        DysonAgentTurn turn,
        IReadOnlyList<string>? contextFiles,
        string? workDirectoryPath,
        DysonPluginContributionSet? pluginContributions,
        CancellationToken cancellationToken,
        string? parentMode = null)
    {
        ArgumentNullException.ThrowIfNull(turn);

        if (contextFiles is null || contextFiles.Count == 0)
            return VoidResult<string>.Success;

        if (string.IsNullOrWhiteSpace(workDirectoryPath))
            return VoidResult<string>.AsError("Work directory is required to attach context files.");

        var fsResult = await DysonWorkspaceFileSystems
            .CreateLocalAsync(workDirectoryPath, cancellationToken)
            .ConfigureAwait(false);
        if (fsResult.IsError)
            return VoidResult<string>.AsError(fsResult.Error);

        foreach (var raw in contextFiles)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return VoidResult<string>.AsError("contextFiles items must be non-empty paths.");

            var binary = await TryAttachBinaryContextFileAsync(turn, raw, fsResult.Value, parentMode, cancellationToken)
                .ConfigureAwait(false);
            if (binary.IsError)
                return VoidResult<string>.AsError(binary.Error);
            if (binary.Value)
                continue;

            var loaded = await DysonSkillLoader
                .ResolveAndLoadAsync(
                    raw,
                    loadIndexOnly: true,
                    fsResult.Value,
                    cancellationToken,
                    pluginContributions)
                .ConfigureAwait(false);
            if (loaded.IsError)
                return VoidResult<string>.AsError(loaded.Error);

            turn.AttachContextFile(loaded.Value, DysonContextFileKind.File);
        }

        return VoidResult<string>.Success;
    }

    /// <summary>
    /// True when <paramref name="raw"/> is a workspace image now on <see cref="DysonAgentTurn.UserImages"/>;
    /// false when it is not a workspace file or not binary (caller loads it as text); error for PDFs.
    /// </summary>
    private static async Task<Result<bool, string>> TryAttachBinaryContextFileAsync(
        DysonAgentTurn turn,
        string raw,
        IDysonWorkspaceFileSystem fs,
        string? parentMode,
        CancellationToken cancellationToken)
    {
        var exists = await fs.FileExistsAsync(raw, cancellationToken).ConfigureAwait(false);
        if (exists.IsError || !exists.Value)
            return Result<bool, string>.AsValue(false);

        var head = await fs.ReadFileHeadAsync(raw, DysonPdf.HeadBytes, cancellationToken).ConfigureAwait(false);
        if (head.IsError)
            return Result<bool, string>.AsError(head.Error);

        if (DysonPdf.IsPdf(raw, head.Value))
        {
            var hint = parentMode == DysonAgentModes.MetaAgent
                ? " (Meta Agent: ask a drone to run ConvertImage first.)"
                : "";
            return Result<bool, string>.AsError(
                $"contextFiles: \"{raw}\" is a PDF. PDFs can't be passed as context files. " +
                $"Convert the pages you need with ConvertImage (pages, dpi) and pass the resulting PNG path(s) instead.{hint}");
        }

        if (!DysonComposerUploads.LooksLikeImage(null, raw))
            return Result<bool, string>.AsValue(false);

        var length = await fs.GetFileLengthAsync(raw, cancellationToken).ConfigureAwait(false);
        if (length.IsError)
            return Result<bool, string>.AsError(length.Error);
        if (length.Value > DysonUserImageFactory.MaxRawBytes)
            return Result<bool, string>.AsError($"contextFiles: image \"{raw}\" is too large (max 25 MB).");

        var bytes = await fs.ReadAllBytesAsync(raw, cancellationToken).ConfigureAwait(false);
        if (bytes.IsError)
            return Result<bool, string>.AsError(bytes.Error);

        var image = DysonUserImageFactory.CreateFromBytes(Path.GetFileName(raw.Replace('\\', '/')), bytes.Value);
        if (image.IsError)
            return Result<bool, string>.AsError($"contextFiles: \"{raw}\": {image.Error}");

        turn.AddUserImage(image.Value);
        return Result<bool, string>.AsValue(true);
    }

    protected static string TitleFromTask(string task)
    {
        var t = task.Trim().Replace('\r', ' ').Replace('\n', ' ');
        while (t.Contains("  ", StringComparison.Ordinal))
            t = t.Replace("  ", " ", StringComparison.Ordinal);

        if (t.Length <= 80)
            return string.IsNullOrEmpty(t) ? "Subagent" : t;

        return t[..80] + "…";
    }

    /// <summary>
    /// Fire-and-forget child turn. Idle-without-report reminds twice then synthesizes;
    /// provider/exception failures synthesize immediately through <see cref="SubmitSyntheticReportAsync"/>.
    /// </summary>
    protected static void KickOffChildPrompt(
        DysonAgentSession child,
        DysonAgentTurn turn,
        CancellationTokenSource runCts)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(runCts);

        if (child._injectWaiters.TryRemove(turn.Id, out var injectStarted))
            injectStarted.TrySetResult();

        lock (child._injectInterruptGate)
            child._unstartedKickOffTurns.Add(turn);

        _ = Task.Run(async () =>
        {
            var gateHeld = false;
            var promptStarted = false;
            var stoppedAtStart = false;
            var requeuedHere = false;
            try
            {
                // One provider loop per session: an interrupt cancels the old run first, so this waits
                // only for that run to unwind (never on a caller thread or under _injectInterruptGate).
                var beforeGate = child.BeforeKickOffGateForTest;
                if (beforeGate is not null)
                    await beforeGate(turn).ConfigureAwait(false);

                await child.EnterPromptGateAsync(runCts.Token).ConfigureAwait(false);
                gateHeld = true;
                lock (child._injectInterruptGate)
                {
                    if (!child._unstartedKickOffTurns.Remove(turn))
                    {
                        // An interrupt already claimed this turn into the kept parent-message queue.
                        return;
                    }

                    if (runCts.IsCancellationRequested)
                    {
                        RequeueUnstartedParentMessage(child, turn);
                        requeuedHere = true;
                        return;
                    }
                }

                promptStarted = true;
                stoppedAtStart = child.Status == DysonSessionStatus.Stopped;
                var result = await child.PromptHarnessTurnAsync(turn, runCts.Token).ConfigureAwait(false);
                if (runCts.IsCancellationRequested)
                {
                    // Stop/interrupt owns follow-up. Do not drain — a pending turn on a new
                    // CTS is the restart race (Stop used to cancel before marking Stopped).
                    return;
                }

                if (child.IsTerminal)
                    return;

                if (TryDrainPendingTurn(child))
                    return;

                // A no-report finish falls through to the watch (hold, reflect, remind, then synthesize),
                // as on the runtime and UI-host paths. Provider and exception errors synthesize now.
                if (result.IsError && !DysonChildReportWatch.IsHarnessNoReportError(result.Error))
                {
                    await child.SubmitSyntheticReportAsync(
                            ResolveKickOffFailureSummary(child, result),
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }

                await child.ApplyChildReportWatchAsync(CancellationToken.None).ConfigureAwait(false);
                TryDrainPendingTurn(child);
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
                // Stop/interrupt owns follow-up; do not start a pending turn on a new CTS.
                // Claim under the same lock as InterruptChildWith so exactly one side requeues.
                if (!promptStarted)
                {
                    lock (child._injectInterruptGate)
                    {
                        if (child._unstartedKickOffTurns.Remove(turn))
                        {
                            RequeueUnstartedParentMessage(child, turn);
                            requeuedHere = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                await child.SubmitSyntheticReportAsync(
                        FormatKickOffExceptionSummary(ex),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                if (gateHeld)
                    child.ExitPromptGate();

                // Same lock as the late requeue's empty-run check: a message this task requeued while its
                // own run was still attached is started here instead of sitting on an idle session.
                // Any other cancel leaves the queue alone (Stop/interrupt owns follow-up).
                // A Stopped child still runs a parent message; when that turn paused for compaction, its
                // after-summary Continuation starts here (the drain above skips terminal sessions). A Stop
                // during this run cancelled runCts and cleared the queue, so it still wins.
                lock (child._injectInterruptGate)
                {
                    child.DetachBackgroundRun(runCts);
                    // Only a run that began Stopped: a Stop that lands mid-run marks Stopped before it cancels.
                    var resumeStopped = promptStarted
                        && stoppedAtStart
                        && !runCts.IsCancellationRequested
                        && child.Status == DysonSessionStatus.Stopped
                        && child._pendingTurns.TryPeek(out var head)
                        && head.AfterSummaryResume;
                    if ((requeuedHere || !promptStarted || resumeStopped)
                        && !child.HasActiveBackgroundRun
                        && child.HasPendingTurn
                        && (resumeStopped || !child.IsTerminal))
                    {
                        StartNextPendingTurn(child);
                    }
                }

                runCts.Dispose();
            }
        });
    }

    /// <summary>
    /// A newer interrupt cancelled this KickOff before its turn started (gate wait). The parent was already
    /// told "delivered", so a parent message goes back to the head of the queue. Caller holds
    /// <see cref="_injectInterruptGate"/> and has already claimed the turn out of
    /// <see cref="_unstartedKickOffTurns"/>, so exactly one side owns it. Stop (terminal) drops it.
    /// When the cancelling run already finished (late requeue), start the queue if nothing is running.
    /// </summary>
    private static void RequeueUnstartedParentMessage(DysonAgentSession child, DysonAgentTurn turn)
    {
        if (child.IsTerminal || !IsParentMessageTurn(turn))
            return;

        var rest = new List<DysonAgentTurn>();
        while (child._pendingTurns.TryDequeue(out var queued))
            rest.Add(queued);

        child._pendingTurns.Enqueue(turn);
        foreach (var queued in rest)
            child._pendingTurns.Enqueue(queued);

        // The canceller usually drains. A gate-wait cancellation that lands after that run has
        // detached would otherwise leave this message queued with nobody to start it.
        if (!child.HasActiveBackgroundRun)
            StartNextPendingTurn(child);
    }

    /// <summary>Starts the next queued pending turn when the child is still Active.</summary>
    private static bool TryDrainPendingTurn(DysonAgentSession child)
    {
        if (child.IsTerminal)
            return false;

        if (!child.TryDequeuePendingTurn(out var next))
            return false;

        var nextCts = new CancellationTokenSource();
        child.AttachBackgroundRun(nextCts);
        KickOffChildPrompt(child, next, nextCts);
        return true;
    }

    /// <summary>
    /// Non-empty failure reason for kickoff: PromptAsync error, else last turn snippet, else harness message.
    /// </summary>
    public static string ResolveKickOffFailureSummary(DysonAgentSession child, VoidResult<string> promptResult)
    {
        ArgumentNullException.ThrowIfNull(child);

        if (promptResult.IsError && !string.IsNullOrWhiteSpace(promptResult.Error))
            return promptResult.Error.Trim();

        var snippet = TryGetLastTurnFailureSnippet(child);
        if (!string.IsNullOrWhiteSpace(snippet))
            return snippet;

        return "Child finished without SubmitSubagentReport (no assistant output).";
    }

    /// <summary>Formats <c>{Type}: {Message}</c> (+ inner) for kickoff exception path.</summary>
    public static string FormatKickOffExceptionSummary(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        var summary = $"{ex.GetType().Name}: {ex.Message}";
        if (ex.InnerException is { } inner && !string.IsNullOrWhiteSpace(inner.Message))
            summary += $" ({inner.GetType().Name}: {inner.Message})";
        return string.IsNullOrWhiteSpace(summary)
            ? "Child prompt failed with an unexpected exception."
            : summary;
    }

    private static string? TryGetLastTurnFailureSnippet(DysonAgentSession child, int maxChars = 500)
    {
        if (child.TurnHistory.Count == 0)
            return null;

        var turn = child.TurnHistory[^1];
        var text = !string.IsNullOrWhiteSpace(turn.AssistantText)
            ? turn.AssistantText
            : turn.StreamingPreview;
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        if (trimmed.Length <= maxChars)
            return trimmed;

        return trimmed[..maxChars] + "…";
    }

    /// <summary>
    /// Persist Active after a Completed/Failed/Interrupted session was reopened (parent inject or new in-flight prompt).
    /// No-op when <see cref="SessionStore"/> is null or <see cref="PersistenceId"/> is empty.
    /// </summary>
    protected async Task PersistReopenAsync(string reason)
    {
        var store = SessionStore;
        if (store is null || PersistenceId == Guid.Empty)
            return;

        await store.UpdateSessionMetaAsync(
            new DysonSessionMetaUpdate
            {
                SessionId = PersistenceId,
                Status = DysonSessionStatus.Active,
            }).ConfigureAwait(false);

        var statusLog = DysonSessionLogPayload.CreateEntry(
            PersistenceId,
            DysonSessionLogKind.SessionStatusChanged,
            new DysonSessionLogSessionStatusChanged(
                DysonSessionStatus.Active,
                reason));
        await store.AppendLogAsync(statusLog).ConfigureAwait(false);
    }

    /// <summary>
    /// Persist child Completed/Failed status + parent interrupt log (mirrors SubmitSubagentReport executor path).
    /// </summary>
    private static async Task PersistTerminalChildStatusAsync(
        DysonAgentSession child,
        DysonSessionStatus status,
        string summary)
    {
        var store = child.SessionStore;
        if (store is null || child.PersistenceId == Guid.Empty)
            return;

        await store.UpdateSessionMetaAsync(
            new DysonSessionMetaUpdate
            {
                SessionId = child.PersistenceId,
                Status = status,
            }).ConfigureAwait(false);

        var statusLog = DysonSessionLogPayload.CreateEntry(
            child.PersistenceId,
            DysonSessionLogKind.SessionStatusChanged,
            new DysonSessionLogSessionStatusChanged(status, summary));
        await store.AppendLogAsync(statusLog).ConfigureAwait(false);

        var parent = child.Parent;
        if (parent is null || parent.PersistenceId == Guid.Empty)
            return;

        var interruptKind = status switch
        {
            DysonSessionStatus.Completed => DysonAgentInterruptKind.SubagentCompleted,
            DysonSessionStatus.Blocked => DysonAgentInterruptKind.SubagentBlocked,
            _ => DysonAgentInterruptKind.SubagentFailed,
        };
        var interruptLog = DysonSessionLogPayload.CreateEntry(
            parent.PersistenceId,
            DysonSessionLogKind.Interrupt,
            new DysonSessionLogInterrupt(
                interruptKind.ToString(),
                SubagentId: child.Id,
                Summary: summary,
                PersistenceId: child.PersistenceId));
        await store.AppendLogAsync(interruptLog).ConfigureAwait(false);
    }

    public void AppendLog(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        _logLines.Enqueue(line);
        LogAppended?.Invoke(this, line);
    }

    /// <summary>Raised after each <see cref="AppendLog"/> (hosts may persist a LogLine entry).</summary>
    public event EventHandler<string>? LogAppended;

    /// <summary>Raised after a successful <see cref="RenameAsync"/> (hosts should persist Title).</summary>
    public event EventHandler<DysonSessionRenamedEventArgs>? SessionRenamed;

    /// <summary>
    /// Raised by <see cref="EvaluateTaskLifecycle"/> when a root session is at a stable
    /// task-lifecycle boundary. Host should enqueue the matching harness turn or persist terminal.
    /// </summary>
    public event EventHandler<DysonTaskLifecycleEventArgs>? TaskLifecycle;

    /// <summary>Snapshot of append-only log lines. When <paramref name="maxLines"/> is set, returns the most recent lines.</summary>
    public IReadOnlyList<string> SnapshotLog(int? maxLines = null)
    {
        var lines = _logLines.ToArray();
        if (maxLines is null || maxLines.Value >= lines.Length)
            return lines;

        if (maxLines.Value <= 0)
            return [];

        return lines.AsSpan(lines.Length - maxLines.Value).ToArray();
    }

    /// <summary>Session transcript turns (oldest first). Used by context optimization and future chat loop.</summary>
    protected List<DysonAgentTurn> TurnHistory { get; } = [];

    /// <summary>Public read-only view of <see cref="TurnHistory"/> for UI binding.</summary>
    public IReadOnlyList<DysonAgentTurn> Turns => TurnHistory;

    /// <summary>In-memory session todo list (oldest/create-order first).</summary>
    public IReadOnlyList<DysonSessionTodo> Todos
    {
        get
        {
            lock (_todosGate)
                return _todos.ToArray();
        }
    }

    /// <summary>Raised after in-memory todos change (create/update/delete/restore/replace).</summary>
    public event EventHandler? TodosChanged;

    /// <summary>Optional store for durable todo mutations when <see cref="PersistenceId"/> is set.</summary>
    protected IDysonSessionRepository? SessionStore { get; set; }

    /// <summary>Raised after a turn is appended via <see cref="AddTurn"/> (hosts may UpsertTurn + TurnStarted log).</summary>
    public event EventHandler<DysonAgentTurn>? TurnAdded;

    /// <summary>
    /// Raised when an existing turn changes without being appended (question answer record or clear,
    /// sub-agent compaction exclusions). Hosts re-upsert the row. Do not append another TurnStarted log.
    /// </summary>
    public event EventHandler<DysonAgentTurn>? TurnUpdated;

    internal void RaiseTurnUpdated(DysonAgentTurn turn) => TurnUpdated?.Invoke(this, turn);

    /// <summary>
    /// Appends a turn to history and raises <see cref="TurnAdded"/>. A turn that has not completed is
    /// restamped <see cref="DysonAgentTurn.StartedUtc"/> = now: factories stamp it at creation, but queued /
    /// held turns start much later, and the transcript sorts by <c>StartedUtc</c> (execution order).
    /// Completed turns keep their stamp. Restore from persistence does not go through here.
    /// </summary>
    protected void AddTurn(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (turn.CompletedUtc is null)
            turn.StartedUtc = DateTime.UtcNow;
        TurnHistory.Add(turn);
        BumpTranscriptGeneration();
        TurnAdded?.Invoke(this, turn);
    }

    /// <summary>
    /// Hydrates this session from a full DB aggregate: sets <see cref="PersistenceId"/> /
    /// runtime <see cref="Id"/>, rebuilds turns (including tool state), restores LogLine text,
    /// and restores todos.
    /// Caller must construct the session with matching mode/provider/config first.
    /// </summary>
    protected void RestoreFromPersisted(DysonPersistedSession state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(state.Session);
        ArgumentNullException.ThrowIfNull(state.Turns);
        ArgumentNullException.ThrowIfNull(state.Logs);
        ArgumentNullException.ThrowIfNull(state.Todos);

        PersistenceId = state.Session.Id;
        Id = state.Session.RuntimeId;
        DisplayTitle = state.Session.Title;
        Status = state.Session.Status;
        MaxTargetContextTokens = state.Session.MaxTargetContextTokens;
        _compactionRequestedTurnId = state.Session.CompactionPendingTurnId ?? Guid.Empty;
        WorktreeEnabled = state.Session.WorktreeEnabled;
        WorktreeAbsolutePath = state.Session.WorktreeAbsolutePath;
        WorktreeBranch = state.Session.WorktreeBranch;
        if (Status == DysonSessionStatus.Stopped)
        {
            // Stop already reported to the parent at stop time. Restore that report so the restore-time
            // child-report watch does not re-synthesize it as "application restart".
            _subagentReportAccepted = true;
            LastReportSummary = LastStatusReason(state.Logs, stoppedOnly: true) ?? LastReportSummary;
        }
        else if (IsTerminal)
        {
            // Completed / Failed / Blocked / Interrupted: restore the last report so the roster and a
            // later WaitForSubagent see it. The report watch decides on its own whether to synthesize.
            var reason = LastStatusReason(state.Logs, stoppedOnly: false);
            // Recovery logs the interruption code; reports and the roster use the readable text.
            LastReportSummary = reason == DysonTurnInterruptionReasons.ApplicationRestart
                ? DysonChildReportWatch.ApplicationRestartReason
                : reason ?? LastReportSummary;
        }

        // A resumed reported child stays guarded: automatic turns wait for a deliberate reopen (plan 552).
        // Interrupted is an application restart, not a report, so it is left open for the resume path.
        if (state.Session.ParentSessionId is not null
            && Status is DysonSessionStatus.Completed or DysonSessionStatus.Failed
                or DysonSessionStatus.Blocked or DysonSessionStatus.Stopped)
        {
            _reportBlocksAutomaticTurns = true;
        }

        if (IsTerminal)
            _terminalTcs.TrySetResult((Status, LastReportSummary));

        TurnHistory.Clear();
        foreach (var row in state.Turns.OrderBy(t => t.Sequence))
        {
            var turn = new DysonAgentTurn
            {
                Id = row.Id,
                Kind = row.Kind,
                Instruction = row.Instruction,
                HiddenInstruction = row.HiddenInstruction,
                AgentTitle = row.AgentTitle,
                PlanRelativePath = row.PlanRelativePath,
                AssistantText = row.AssistantText,
                ToolHistoryOptimized = row.ToolHistoryOptimized,
                CompactToolHistory = row.CompactToolHistory,
                IsExcludedFromContext = row.IsExcludedFromContext,
                ContextSummary = row.ContextSummary,
                InterruptionReason = row.InterruptionReason,
                StartedUtc = row.CreatedUtc,
                CompletedUtc = row.CompletedUtc,
            };
            turn.RestoreReasoningLog(
                DysonReasoningLogSerializer.DeserializeOrSynthesize(row.ReasoningLogJson, row.ReasoningText));
            turn.RestoreContextFiles(DysonContextFilesSerializer.Deserialize(row.SkillsUsedJson));
            turn.RestoreUserImages(DysonUserImagesSerializer.Deserialize(row.UserImagesJson));
            turn.RestoreConversationActions(
                DysonConversationActionsSerializer.Deserialize(row.ConversationActionsJson));
            turn.VisualizationId = row.VisualizationId;
            turn.UserQuestion = DysonUserQuestionSerializer.Deserialize(row.UserQuestionJson);
            turn.SecureDataRequest = DysonSecureDataRequestSerializer.Deserialize(row.SecureDataRequestJson);
            turn.A2uiSurface = DysonA2uiSurfaceSerializer.Deserialize(row.A2uiSurfaceJson);
            DysonTurnToolStateSerializer.ApplyToTurn(turn, row.ToolStateJson);
            turn.FinalizeIncompleteTools(
                "Tool call did not complete (cancelled or interrupted).");
            TurnHistory.Add(turn);
        }

        TrimMetaChatHistory(state.Session);
        BumpTranscriptGeneration();

        while (_logLines.TryDequeue(out _))
        {
        }

        foreach (var log in state.Logs.OrderBy(l => l.Sequence))
        {
            if (!DysonSessionLogPayload.TryParseKind(log.Kind, out var kind)
                || kind != DysonSessionLogKind.LogLine)
            {
                continue;
            }

            var payload = DysonSessionLogPayload.Deserialize<DysonSessionLogLogLine>(log.PayloadJson);
            if (payload?.Line is not null)
                _logLines.Enqueue(payload.Line);
        }

        RestoreTodos(state.Todos);
    }

    /// <summary>Background DB delete started by the last load-time Meta chat trim. Tests await it.</summary>
    internal Task MetaChatTrimCompletion { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Root Meta Agent only: drops turns older than the <see cref="DysonMetaChatWindow"/> that the model
    /// context no longer needs, and hard-deletes them off the circuit thread. Idempotent across loads.
    /// </summary>
    private void TrimMetaChatHistory(DysonSessionEntity session)
    {
        if (!DysonMetaChatWindow.Applies(session.ParentSessionId, session.AgentMode))
            return;

        var ids = DysonMetaChatWindow.SelectTrimmable(TurnHistory);
        if (ids.Count == 0)
            return;

        var drop = ids.ToHashSet();
        TurnHistory.RemoveAll(t => drop.Contains(t.Id));

        var store = SessionStore;
        var sessionId = session.Id;
        if (store is null)
            return;

        MetaChatTrimCompletion = Task.Run(async () =>
        {
            try
            {
                var deleted = await store.DeleteTurnsAsync(sessionId, ids).ConfigureAwait(false);
                AppendLog(deleted.IsSuccess
                    ? $"meta chat: trimmed {ids.Count} turn(s) older than the last {DysonMetaChatWindow.MaxInteractions} interactions"
                    : $"meta chat: trim failed: {deleted.Error}");
            }
            catch (Exception ex)
            {
                // Rows stay; the next load retries the same idempotent trim.
                AppendLog($"meta chat: trim failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Reason of the last persisted SessionStatusChanged log with a reason: Stopped only, or any terminal status.
    /// </summary>
    private static string? LastStatusReason(IReadOnlyList<DysonSessionLogEntry> logs, bool stoppedOnly)
    {
        string? reason = null;
        foreach (var log in logs.OrderBy(l => l.Sequence))
        {
            if (!DysonSessionLogPayload.TryParseKind(log.Kind, out var kind)
                || kind != DysonSessionLogKind.SessionStatusChanged)
                continue;

            var payload = DysonSessionLogPayload.Deserialize<DysonSessionLogSessionStatusChanged>(log.PayloadJson);
            if (payload is null || string.IsNullOrWhiteSpace(payload.Reason))
                continue;

            if (stoppedOnly
                    ? payload.Status == DysonSessionStatus.Stopped
                    : payload.Status is DysonSessionStatus.Completed or DysonSessionStatus.Stopped
                        or DysonSessionStatus.Failed or DysonSessionStatus.Blocked or DysonSessionStatus.Interrupted)
                reason = payload.Reason;
        }

        return reason;
    }

    /// <summary>Replaces the in-memory todo list (e.g. after resume) and raises <see cref="TodosChanged"/>.</summary>
    public void RestoreTodos(IEnumerable<DysonSessionTodo> todos)
    {
        ArgumentNullException.ThrowIfNull(todos);
        lock (_todosGate)
        {
            _todos.Clear();
            _todos.AddRange(todos.OrderBy(t => t.Sequence));
        }

        TodosChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task<Result<IReadOnlyList<DysonSessionTodo>, string>> ListTodosAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Result<IReadOnlyList<DysonSessionTodo>, string>.AsValue(Todos));
    }

    public async Task<Result<DysonSessionTodo, string>> CreateTodoAsync(
        string taskCode,
        string displayName,
        DysonSessionTodoStatus status = DysonSessionTodoStatus.Pending,
        IReadOnlyList<string>? comments = null,
        CancellationToken cancellationToken = default)
    {
        if (PersistenceId != Guid.Empty)
        {
            if (SessionStore is null)
                return Result<DysonSessionTodo, string>.AsError("Session store is not available.");

            var persisted = await SessionStore.CreateTodoAsync(
                    new DysonSessionTodoCreateRequest
                    {
                        SessionId = PersistenceId,
                        TaskCode = taskCode,
                        DisplayName = displayName,
                        Status = status,
                        Comments = comments,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (persisted.IsError)
                return persisted;

            UpsertTodoInMemory(persisted.Value);
            return persisted;
        }

        if (string.IsNullOrWhiteSpace(taskCode))
            return Result<DysonSessionTodo, string>.AsError("TaskCode is required.");

        if (string.IsNullOrWhiteSpace(displayName))
            return Result<DysonSessionTodo, string>.AsError("DisplayName is required.");

        if (!Enum.IsDefined(status))
            return Result<DysonSessionTodo, string>.AsError($"Invalid status '{status}'.");

        var code = taskCode.Trim();
        lock (_todosGate)
        {
            if (_todos.Any(t => string.Equals(t.TaskCode, code, StringComparison.Ordinal)))
                return Result<DysonSessionTodo, string>.AsError($"Todo TaskCode '{code}' already exists.");

            if (_todos.Count >= DysonSessionTodoLimits.MaxPerSession)
                return Result<DysonSessionTodo, string>.AsError(DysonSessionTodoLimits.LimitMessage);
        }

        var now = DateTime.UtcNow;
        int sequence;
        lock (_todosGate)
            sequence = (_todos.Count == 0 ? 0 : _todos.Max(t => t.Sequence)) + 1;

        var todo = new DysonSessionTodo
        {
            Id = Guid.NewGuid(),
            SessionId = PersistenceId,
            TaskCode = code,
            DisplayName = displayName.Trim(),
            Status = status,
            Comments = comments?.ToArray() ?? [],
            Sequence = sequence,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        UpsertTodoInMemory(todo);
        return Result<DysonSessionTodo, string>.AsValue(todo);
    }

    public async Task<Result<DysonSessionTodo, string>> UpdateTodoAsync(
        string taskCode,
        string? displayName = null,
        DysonSessionTodoStatus? status = null,
        IReadOnlyList<string>? comments = null,
        string? appendComment = null,
        CancellationToken cancellationToken = default)
    {
        if (PersistenceId != Guid.Empty)
        {
            if (SessionStore is null)
                return Result<DysonSessionTodo, string>.AsError("Session store is not available.");

            var persisted = await SessionStore.UpdateTodoAsync(
                    new DysonSessionTodoUpdateRequest
                    {
                        SessionId = PersistenceId,
                        TaskCode = taskCode,
                        DisplayName = displayName,
                        Status = status,
                        Comments = comments,
                        AppendComment = appendComment,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (persisted.IsError)
                return persisted;

            UpsertTodoInMemory(persisted.Value);
            return persisted;
        }

        if (string.IsNullOrWhiteSpace(taskCode))
            return Result<DysonSessionTodo, string>.AsError("TaskCode is required.");

        if (status is { } s && !Enum.IsDefined(s))
            return Result<DysonSessionTodo, string>.AsError($"Invalid status '{s}'.");

        var code = taskCode.Trim();
        DysonSessionTodo updated;
        lock (_todosGate)
        {
            var idx = _todos.FindIndex(t => string.Equals(t.TaskCode, code, StringComparison.Ordinal));
            if (idx < 0)
                return Result<DysonSessionTodo, string>.AsError($"Todo '{code}' not found.");

            var current = _todos[idx];
            if (displayName is not null && string.IsNullOrWhiteSpace(displayName))
                return Result<DysonSessionTodo, string>.AsError("DisplayName cannot be empty.");

            var nextComments = comments?.ToArray() ?? current.Comments.ToArray();
            if (appendComment is not null)
                nextComments = [.. nextComments, appendComment];

            updated = new DysonSessionTodo
            {
                Id = current.Id,
                SessionId = current.SessionId,
                TaskCode = current.TaskCode,
                DisplayName = displayName?.Trim() ?? current.DisplayName,
                Status = status ?? current.Status,
                Comments = nextComments,
                Sequence = current.Sequence,
                CreatedUtc = current.CreatedUtc,
                UpdatedUtc = DateTime.UtcNow,
            };
            _todos[idx] = updated;
        }

        TodosChanged?.Invoke(this, EventArgs.Empty);
        return Result<DysonSessionTodo, string>.AsValue(updated);
    }

    public async Task<VoidResult<string>> DeleteTodoAsync(
        string taskCode,
        CancellationToken cancellationToken = default)
    {
        if (PersistenceId != Guid.Empty)
        {
            if (SessionStore is null)
                return new VoidResult<string>("Session store is not available.");

            var deleted = await SessionStore.DeleteTodoAsync(PersistenceId, taskCode, cancellationToken)
                .ConfigureAwait(false);

            if (deleted.IsError)
                return deleted;

            RemoveTodoInMemory(taskCode);
            return VoidResult<string>.Success;
        }

        if (string.IsNullOrWhiteSpace(taskCode))
            return new VoidResult<string>("TaskCode is required.");

        if (!RemoveTodoInMemory(taskCode))
            return new VoidResult<string>($"Todo '{taskCode.Trim()}' not found.");

        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Replaces the in-memory list; when persisted, also replaces rows via the store.
    /// </summary>
    public async Task<Result<IReadOnlyList<DysonSessionTodo>, string>> ReplaceTodosAsync(
        IReadOnlyList<DysonSessionTodoReplaceItem> items,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);

        if (PersistenceId != Guid.Empty)
        {
            if (SessionStore is null)
            {
                return Result<IReadOnlyList<DysonSessionTodo>, string>.AsError(
                    "Session store is not available.");
            }

            var replaced = await SessionStore.ReplaceTodosAsync(PersistenceId, items, cancellationToken)
                .ConfigureAwait(false);

            if (replaced.IsError)
                return replaced;

            RestoreTodos(replaced.Value);
            return replaced;
        }

        if (items.Count > DysonSessionTodoLimits.MaxPerSession)
        {
            return Result<IReadOnlyList<DysonSessionTodo>, string>.AsError(
                DysonSessionTodoLimits.LimitMessage);
        }

        var now = DateTime.UtcNow;
        var built = new List<DysonSessionTodo>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrWhiteSpace(item.TaskCode))
            {
                return Result<IReadOnlyList<DysonSessionTodo>, string>.AsError(
                    $"items[{i}].TaskCode is required.");
            }

            if (string.IsNullOrWhiteSpace(item.DisplayName))
            {
                return Result<IReadOnlyList<DysonSessionTodo>, string>.AsError(
                    $"items[{i}].DisplayName is required.");
            }

            if (!Enum.IsDefined(item.Status))
            {
                return Result<IReadOnlyList<DysonSessionTodo>, string>.AsError(
                    $"items[{i}].Status is invalid.");
            }

            var code = item.TaskCode.Trim();
            if (!seen.Add(code))
            {
                return Result<IReadOnlyList<DysonSessionTodo>, string>.AsError(
                    $"Duplicate TaskCode '{code}' in replace set.");
            }

            built.Add(new DysonSessionTodo
            {
                Id = Guid.NewGuid(),
                SessionId = PersistenceId,
                TaskCode = code,
                DisplayName = item.DisplayName.Trim(),
                Status = item.Status,
                Comments = item.Comments?.ToArray() ?? [],
                Sequence = i + 1,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        RestoreTodos(built);
        return Result<IReadOnlyList<DysonSessionTodo>, string>.AsValue(built);
    }

    private void UpsertTodoInMemory(DysonSessionTodo todo)
    {
        ArgumentNullException.ThrowIfNull(todo);
        lock (_todosGate)
        {
            var idx = _todos.FindIndex(
                t => string.Equals(t.TaskCode, todo.TaskCode, StringComparison.Ordinal));
            if (idx >= 0)
                _todos[idx] = todo;
            else
                _todos.Add(todo);

            _todos.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        }

        TodosChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool RemoveTodoInMemory(string taskCode)
    {
        var code = taskCode.Trim();
        lock (_todosGate)
        {
            var idx = _todos.FindIndex(t => string.Equals(t.TaskCode, code, StringComparison.Ordinal));
            if (idx < 0)
                return false;

            _todos.RemoveAt(idx);
        }

        TodosChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Assigns <see cref="PersistenceId"/> after <see cref="IDysonSessionRepository.CreateSessionAsync"/>.</summary>
    protected void SetPersistenceId(Guid persistenceId)
    {
        var raise = PersistenceId == Guid.Empty && persistenceId != Guid.Empty;
        PersistenceId = persistenceId;
        if (raise)
            PersistenceIdAssigned?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Sets <see cref="DisplayTitle"/> after create (mirrors persisted Title).</summary>
    protected void SetDisplayTitle(string? title) => DisplayTitle = title;

    public const int MaxDisplayTitleLength = 120;

    /// <summary>
    /// Renames the session for UI/list display. Validates, sets <see cref="DisplayTitle"/>,
    /// raises <see cref="SessionRenamed"/>. Caller/host should persist <c>sessions.Title</c>.
    /// </summary>
    public Task<VoidResult<string>> RenameAsync(
        string title,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(title))
            return Task.FromResult(new VoidResult<string>("Title is required."));

        var trimmed = title.Trim();
        if (trimmed.Length > MaxDisplayTitleLength)
            return Task.FromResult(new VoidResult<string>(
                $"Title must be at most {MaxDisplayTitleLength} characters."));

        DisplayTitle = trimmed;
        SessionRenamed?.Invoke(this, new DysonSessionRenamedEventArgs
        {
            PersistenceId = PersistenceId,
            Title = trimmed,
        });

        return Task.FromResult(VoidResult<string>.Success);
    }

    /// <summary>Compacts older tool history when turn-count or token thresholds fire.</summary>
    protected DysonContextOptimizer ContextOptimizer { get; set; } = new();

    /// <summary>Token counter for <see cref="OptimizeContextIfNeeded"/> thresholds.</summary>
    protected IDysonTokenCounter TokenCounter { get; set; } = new DysonTiktokenTokenCounter();

    /// <summary>
    /// Creates an ExpandThoughtProcess turn (reformulate before continuing heavy work).
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreateExpandThoughtProcessTurn(string? focus = null) =>
        DysonExpandThoughtProcess.CreateTurn(focus);

    /// <summary>
    /// Creates a FullSummarize turn (one session summary that replaces earlier turns).
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreateFullSummarizeTurn() =>
        DysonFullSummarizeFlow.CreateTurn();

    /// <summary>
    /// Creates a TaskCompletionConfirm turn after CompleteTask.
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreateCompletionConfirmTurn(string? completeTaskSummary = null) =>
        DysonTaskCompletionFlow.CreateCompletionConfirmTurn(completeTaskSummary);

    /// <summary>
    /// Creates a Continuation turn after ContinueWork.
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreateContinuationTurn(string? reason = null, string? remainingWork = null) =>
        DysonTaskCompletionFlow.CreateContinuationTurn(reason, remainingWork);

    /// <summary>
    /// Creates a ReportSummary turn after ConfirmTaskComplete (final handoff turn).
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreateReportSummaryTurn(string? confirmRationale = null) =>
        DysonTaskCompletionFlow.CreateReportSummaryTurn(confirmRationale);

    /// <summary>
    /// Creates a TaskEndReflect turn (incomplete todos after a substantive root turn).
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreateTaskEndReflectTurn() =>
        DysonTaskEndReflectFlow.CreateTurn(Todos);

    /// <summary>
    /// Creates a BugReview orchestration turn for a runnable review level (Low/Medium).
    /// Does not append to <see cref="TurnHistory"/>. Host must call
    /// <see cref="DysonTaskLifecycleFlow.IsReviewRunnable"/> first.
    /// </summary>
    public DysonAgentTurn CreateBugReviewTurn(DysonAutomaticCodeReviewLevel level) =>
        DysonTaskLifecycleFlow.CreateBugReviewTurn(level);

    /// <summary>Creates action-aware automatic review orchestration with its initial worktree scope.</summary>
    public DysonAgentTurn CreateBugReviewTurn(
        DysonAutomaticCodeReviewLevel level,
        DysonAutomaticCodeReviewAction action,
        string? worktreeScope) =>
        DysonTaskLifecycleFlow.CreateBugReviewTurn(level, action, worktreeScope);

    /// <summary>
    /// Evaluates root task-lifecycle after a completed turn (or on restore / last-child-done).
    /// Pass host-side <c>DysonSubagentHostLogic.HasActiveDescendant(session)</c> for the
    /// active-descendant gate (the engine also walks <see cref="SubSessions"/>).
    /// Pass <paramref name="hasQueuedFollowUp"/> when the host/runtime already has a
    /// follow-up prompt queued. Raises <see cref="TaskLifecycle"/> when an action is required.
    /// </summary>
    public DysonTaskLifecycleDecision EvaluateTaskLifecycle(
        bool hasActiveDescendant,
        bool hasQueuedFollowUp = false)
    {
        var decision = DysonTaskLifecycleFlow.Evaluate(this, hasActiveDescendant, hasQueuedFollowUp);
        if (decision.Kind is { } kind)
            TaskLifecycle?.Invoke(this, new DysonTaskLifecycleEventArgs { Kind = kind });
        return decision;
    }

    /// <summary>
    /// Creates a PlanResult turn after SubmitPlan (no auto LLM).
    /// Does not append to <see cref="TurnHistory"/>.
    /// </summary>
    public DysonAgentTurn CreatePlanResultTurn(string planRelativePath, string title) =>
        DysonPlanResultFlow.CreateTurn(planRelativePath, title);

    /// <summary>
    /// Appends a completed PlanResult turn and raises <see cref="TurnAdded"/> for host persistence.
    /// </summary>
    public DysonAgentTurn AppendPlanResultTurn(string planRelativePath, string title)
    {
        var turn = CreatePlanResultTurn(planRelativePath, title);
        AddTurn(turn);
        return turn;
    }

    /// <summary>
    /// Appends a completed UI-only <see cref="DysonAgentTurnKind.DisplayInfo"/> turn
    /// (message in <see cref="DysonAgentTurn.AssistantText"/>). No inference.
    /// </summary>
    public DysonAgentTurn AppendDisplayInfoTurn(
        string message,
        IReadOnlyList<DysonConversationAction>? actions = null,
        Guid? visualizationId = null,
        DysonUserQuestion? userQuestion = null,
        DysonSecureDataRequest? secureDataRequest = null,
        DysonA2uiSurface? a2uiSurface = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        var text = message.Trim();
        // Only the HUD surface may carry the HUD marker; any other post with that exact text is escaped
        // (same rendered text) so it can never be hidden, kept forever, or shadow the real HUD turn.
        if (text == DysonMetaHud.TurnText && a2uiSurface?.SurfaceId != DysonMetaHud.SurfaceId)
            text = "\\" + text;
        var now = DateTime.UtcNow;
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = text,
            StartedUtc = now,
            CompletedUtc = now,
            VisualizationId = visualizationId,
            UserQuestion = userQuestion,
            SecureDataRequest = secureDataRequest,
            A2uiSurface = a2uiSurface,
        };
        if (actions is { Count: > 0 })
            turn.RestoreConversationActions(actions);
        AddTurn(turn);
        return turn;
    }

    /// <summary>
    /// Completed user+assistant turn, no provider. Demo scripting only.
    /// Raises <see cref="TurnAdded"/> so host persistence and the chat feed work unchanged.
    /// </summary>
    public DysonAgentTurn AppendScriptedExchange(string userInstruction, string assistantText)
    {
        var turn = CreateNormalTurn(userInstruction);
        turn.AssistantText = assistantText?.Trim() ?? "";
        turn.FinishStreaming();
        AddTurn(turn);
        return turn;
    }

    /// <summary>
    /// Locks the DisplayInfo card for <paramref name="questionId"/>. Walks every turn, not only the latest.
    /// A second submit sees <see cref="DysonUserQuestion.Answer"/> and does not record again.
    /// </summary>
    public Result<DysonUserQuestionAnswer, string> TryRecordUserQuestionAnswer(
        Guid questionId,
        IReadOnlyList<string> selected,
        string? customText)
    {
        DysonAgentTurn? updated = null;
        DysonUserQuestionAnswer? answer = null;
        lock (_userQuestionGate)
        {
            var turn = FindUserQuestionTurn(questionId);
            if (turn?.UserQuestion is not { } question)
                return Result<DysonUserQuestionAnswer, string>.AsError("PostUserQuestion: not found.");
            if (question.Answer is not null)
                return Result<DysonUserQuestionAnswer, string>.AsError("PostUserQuestion: already answered.");

            var validated = DysonUserQuestion.ValidateAnswer(
                question,
                selected,
                customText,
                DateTime.UtcNow);
            if (validated.IsError)
                return validated;

            answer = validated.Value;
            turn.UserQuestion = question with { Answer = answer };
            updated = turn;
        }

        TurnUpdated?.Invoke(this, updated!);
        return Result<DysonUserQuestionAnswer, string>.AsValue(answer!);
    }

    /// <summary>
    /// Clears the answer only when the stored <see cref="DysonUserQuestionAnswer.AnsweredUtc"/> equals
    /// <paramref name="answeredUtc"/>. A failed clear leaves a newer answer in place.
    /// </summary>
    public VoidResult<string> TryClearUserQuestionAnswer(Guid questionId, DateTime answeredUtc)
    {
        DysonAgentTurn? updated = null;
        lock (_userQuestionGate)
        {
            var turn = FindUserQuestionTurn(questionId);
            if (turn?.UserQuestion is not { } question || question.Answer is null)
                return VoidResult<string>.AsError("PostUserQuestion: not found.");
            if (question.Answer.AnsweredUtc != answeredUtc)
                return VoidResult<string>.AsError("PostUserQuestion: answer changed.");

            turn.UserQuestion = question with { Answer = null };
            updated = turn;
        }

        TurnUpdated?.Invoke(this, updated!);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Replaces an open question card in place. Same id, same turn timestamps.
    /// A SecureData card with this id is refused and left untouched.
    /// </summary>
    public VoidResult<string> TryReplaceUserQuestion(
        Guid questionId,
        DysonUserQuestion replacement,
        string message,
        IReadOnlyList<DysonConversationAction>? actions)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (string.IsNullOrWhiteSpace(message))
            return VoidResult<string>.AsError("UpdateUserQuestion: message is required.");

        DysonAgentTurn? updated = null;
        lock (_userQuestionGate)
        {
            if (FindSecureDataTurn(questionId) is not null)
                return VoidResult<string>.AsError(
                    "UpdateUserQuestion: that id is a secure data request. Use RequestSecureData.");

            var turn = FindUserQuestionTurn(questionId);
            if (turn?.UserQuestion is not { } question)
                return VoidResult<string>.AsError("UpdateUserQuestion: not found.");
            if (question.Answer is not null)
                return VoidResult<string>.AsError("UpdateUserQuestion: already answered.");

            var card = replacement.Id == questionId
                ? replacement with { Answer = null }
                : replacement with { Id = questionId, Answer = null };
            turn.UserQuestion = card;
            turn.AssistantText = message.Trim();
            turn.RestoreConversationActions(actions ?? []);
            // A forwarded form was built for the old choices; drop it like TryWithdrawUserQuestion does.
            turn.A2uiSurface = null;
            updated = turn;
        }

        TurnUpdated?.Invoke(this, updated!);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Withdraws an open question card: the card is cleared and the bubble gains one
    /// <see cref="DysonUserQuestion.WithdrawnMarker"/> line. Actions stay.
    /// </summary>
    public VoidResult<string> TryWithdrawUserQuestion(Guid questionId)
    {
        DysonAgentTurn? updated = null;
        lock (_userQuestionGate)
        {
            if (FindSecureDataTurn(questionId) is not null)
                return VoidResult<string>.AsError(
                    "DeleteUserQuestion: that id is a secure data request. Use RequestSecureData.");

            var turn = FindUserQuestionTurn(questionId);
            if (turn?.UserQuestion is not { } question)
                return VoidResult<string>.AsError("DeleteUserQuestion: not found.");
            if (question.Answer is not null)
                return VoidResult<string>.AsError("DeleteUserQuestion: already answered.");

            turn.UserQuestion = null;
            turn.A2uiSurface = null;
            turn.AssistantText = AppendWithdrawnMarker(turn.AssistantText);
            updated = turn;
        }

        TurnUpdated?.Invoke(this, updated!);
        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Snapshot of this session's question cards. Pending always; answered and withdrawn only when
    /// <paramref name="includeAnswered"/>. Does not mutate turns and does not raise <see cref="TurnUpdated"/>.
    /// A withdrawn card's id is not stored after withdraw, so that row's <see cref="DysonUserQuestionListItem.Id"/>
    /// is <see cref="Guid.Empty"/>.
    /// </summary>
    public IReadOnlyList<DysonUserQuestionListItem> ListUserQuestions(bool includeAnswered)
    {
        lock (_userQuestionGate)
        {
            var items = new List<DysonUserQuestionListItem>();
            foreach (var turn in Turns)
            {
                if (turn.Kind != DysonAgentTurnKind.DisplayInfo || turn.SecureDataRequest is not null)
                    continue;

                if (turn.UserQuestion is { } question)
                {
                    var pending = question.Answer is null;
                    if (!pending && !includeAnswered)
                        continue;

                    items.Add(new DysonUserQuestionListItem(
                        question.Id,
                        question.Question,
                        CollapseListMessage(turn.AssistantText),
                        question.Choices,
                        question.MultiSelect,
                        AsListUtc(turn.StartedUtc),
                        pending ? DysonUserQuestion.StatePending : DysonUserQuestion.StateAnswered));
                    continue;
                }

                if (!includeAnswered || !EndsWithWithdrawnMarker(turn.AssistantText))
                    continue;

                items.Add(new DysonUserQuestionListItem(
                    Guid.Empty,
                    WithdrawnListTitle(turn.AssistantText),
                    CollapseListMessage(turn.AssistantText),
                    [],
                    false,
                    AsListUtc(turn.StartedUtc),
                    DysonUserQuestion.StateWithdrawn));
            }

            items.Sort(static (a, b) =>
            {
                var byTime = a.PostedUtc.CompareTo(b.PostedUtc);
                return byTime != 0 ? byTime : a.Id.CompareTo(b.Id);
            });
            return items;
        }
    }

    private static string AppendWithdrawnMarker(string? assistantText)
    {
        var text = assistantText ?? "";
        if (text.Length == 0)
            return DysonUserQuestion.WithdrawnMarker;
        if (EndsWithWithdrawnMarker(text))
            return text;
        return text + "\n\n" + DysonUserQuestion.WithdrawnMarker;
    }

    private static bool EndsWithWithdrawnMarker(string? assistantText)
    {
        var trimmed = assistantText?.TrimEnd() ?? "";
        return trimmed.EndsWith(DysonUserQuestion.WithdrawnMarker, StringComparison.Ordinal);
    }

    private static string WithdrawnListTitle(string? assistantText)
    {
        if (string.IsNullOrEmpty(assistantText))
            return "";

        var line = "";
        foreach (var raw in assistantText.Split('\n'))
        {
            var candidate = raw.Trim().TrimEnd('\r');
            if (candidate.Length == 0)
                continue;
            line = candidate;
            break;
        }

        return line.Length <= 80 ? line : line[..80];
    }

    private static string CollapseListMessage(string? assistantText)
    {
        if (string.IsNullOrEmpty(assistantText))
            return "";

        var collapsed = assistantText
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        while (collapsed.Contains("  ", StringComparison.Ordinal))
            collapsed = collapsed.Replace("  ", " ", StringComparison.Ordinal);
        return collapsed.Length <= 140 ? collapsed : collapsed[..140];
    }

    private static DateTime AsListUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>
    /// Locks the RequestSecureData card for <paramref name="requestId"/> with a key-only outcome.
    /// A second submit sees the outcome and fails. Returns the card as it was before the lock.
    /// </summary>
    public Result<DysonSecureDataRequest, string> TryRecordSecureDataOutcome(
        Guid requestId,
        DysonSecureDataOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        DysonAgentTurn? updated = null;
        DysonSecureDataRequest? before = null;
        lock (_userQuestionGate)
        {
            var turn = FindSecureDataTurn(requestId);
            if (turn?.SecureDataRequest is not { } request)
                return Result<DysonSecureDataRequest, string>.AsError("RequestSecureData: not found.");
            if (request.Outcome is not null)
                return Result<DysonSecureDataRequest, string>.AsError("RequestSecureData: already submitted.");

            before = request;
            turn.SecureDataRequest = request with { Outcome = outcome };
            updated = turn;
        }

        TurnUpdated?.Invoke(this, updated!);
        return Result<DysonSecureDataRequest, string>.AsValue(before!);
    }

    /// <summary>Clears the outcome only when it is still <paramref name="outcome"/> (failed send rollback).</summary>
    public VoidResult<string> TryClearSecureDataOutcome(Guid requestId, DysonSecureDataOutcome outcome)
    {
        DysonAgentTurn? updated = null;
        lock (_userQuestionGate)
        {
            var turn = FindSecureDataTurn(requestId);
            if (turn?.SecureDataRequest is not { Outcome: not null } request)
                return VoidResult<string>.AsError("RequestSecureData: not found.");
            // By value, not reference: a re-materialized outcome (TurnUpdated persist / reload) must still unlock.
            if (request.Outcome.CompletedUtc != outcome.CompletedUtc || request.Outcome.Cancelled != outcome.Cancelled)
                return VoidResult<string>.AsError("RequestSecureData: outcome changed.");

            turn.SecureDataRequest = request with { Outcome = null };
            updated = turn;
        }

        TurnUpdated?.Invoke(this, updated!);
        return VoidResult<string>.Success;
    }

    /// <summary>The live card for <paramref name="requestId"/>, or null.</summary>
    public DysonSecureDataRequest? FindSecureDataRequest(Guid requestId)
    {
        lock (_userQuestionGate)
            return FindSecureDataTurn(requestId)?.SecureDataRequest;
    }

    private DysonAgentTurn? FindSecureDataTurn(Guid requestId)
    {
        foreach (var turn in Turns)
        {
            if (turn.Kind == DysonAgentTurnKind.DisplayInfo
                && turn.SecureDataRequest is { } request
                && request.Id == requestId)
            {
                return turn;
            }
        }

        return null;
    }

    private DysonAgentTurn? FindUserQuestionTurn(Guid questionId)
    {
        foreach (var turn in Turns)
        {
            if (turn.Kind == DysonAgentTurnKind.DisplayInfo
                && turn.UserQuestion is { } question
                && question.Id == questionId)
            {
                return turn;
            }
        }

        return null;
    }

    /// <summary>The question card for <paramref name="questionId"/> (answered or not), or null. SecureData ids are null.</summary>
    public DysonUserQuestion? FindUserQuestion(Guid questionId)
    {
        lock (_userQuestionGate)
            return FindUserQuestionTurn(questionId)?.UserQuestion;
    }

    /// <summary>
    /// Applies one RenderA2ui call (messages already parsed by <see cref="DysonA2uiValidator"/>) to the
    /// surface with that id. All-or-nothing: any error leaves every turn unchanged. The same id updates the
    /// same DisplayInfo turn in place (<see cref="TurnUpdated"/>); a new unbound surface appends one
    /// DisplayInfo turn (<see cref="TurnAdded"/>); <paramref name="questionId"/> binds a new surface to that
    /// open question's turn.
    /// </summary>
    public Result<DysonA2uiApplied, DysonA2uiError> TryApplyA2ui(
        IReadOnlyList<DysonA2uiMessage> messages,
        Guid? questionId,
        string? message)
    {
        if (messages is not { Count: > 0 })
            return A2uiFail(null, "/messages", "messages must contain at least one message.");

        var surfaceId = messages[0].SurfaceId;
        var hud = string.Equals(surfaceId, DysonMetaHud.SurfaceId, StringComparison.Ordinal);
        if (hud && questionId is not null)
            return A2uiFail(surfaceId, "/questionId", "the HUD cannot be bound to a question");

        DysonAgentTurn updated;
        DysonA2uiApplied applied;
        lock (_userQuestionGate)
        {
            // The HUD lives on its [hud] marker turn (it survives deleteSurface), found by marker, not by surface id.
            var turn = hud ? DysonMetaHud.FindTurn(Turns) : FindA2uiSurfaceTurn(surfaceId);
            var current = turn?.A2uiSurface;
            var boundId = current?.QuestionId;
            var creating = current is not { Components.Count: > 0 };

            if (current is not null && questionId is { } passed && current.QuestionId != passed)
                return A2uiFail(surfaceId, "/questionId", "questionId does not match the surface's question.");

            if (questionId is { } q && creating)
            {
                var notOpen = CheckOpenQuestion(q);
                if (notOpen is not null)
                    return A2uiFail(surfaceId, "/questionId", notOpen);

                var questionTurn = FindUserQuestionTurn(q)!;
                if (turn is null)
                {
                    // A stub (failed create under another id) is replaced; a rendered surface is not.
                    if (questionTurn.A2uiSurface is { Components.Count: > 0 } other)
                        return A2uiFail(
                            surfaceId,
                            "/questionId",
                            $"question already has surface {other.SurfaceId}; reuse that surfaceId.");
                    turn = questionTurn;
                }

                boundId = q;
            }

            // A HUD createSurface replaces the live HUD (no INTEGRITY_ERROR), so an agent that lost it can always resend a snapshot.
            var replacing = hud && current is not null && messages.Any(m => m.Kind == DysonA2uiMessageKind.CreateSurface);
            var result = DysonA2uiSurfaces.Apply(replacing ? null : current, boundId, messages);
            if (result.IsError)
                return Result<DysonA2uiApplied, DysonA2uiError>.AsError(result.Error);

            if (result.Value is not { } surface)
            {
                if (turn is null)
                    return Result<DysonA2uiApplied, DysonA2uiError>.AsValue(
                        new DysonA2uiApplied(Guid.Empty, surfaceId, 0, Deleted: true, Rendered: hud));

                turn.A2uiSurface = null;
                updated = turn;
                applied = new DysonA2uiApplied(turn.Id, surfaceId, current?.Revision ?? 0, Deleted: true, Rendered: hud);
            }
            else
            {
                if (hud && replacing)
                    surface = surface with { Revision = current!.Revision + 1 };

                var slotError = CheckQuestionSlots(surface, current, messages);
                if (slotError is not null)
                    return Result<DysonA2uiApplied, DysonA2uiError>.AsError(slotError);

                if (turn is null)
                {
                    // No creation cap: the chat renders only the newest DysonA2uiProtocol.MaxRenderedSurfaces
                    // (DysonA2uiSurfaceWindow); an aged-out surface stays stored and still takes updates/deletes.
                    // ponytail: appended under the gate; TurnAdded handlers then run inside the (reentrant) gate.
                    var text = hud ? DysonMetaHud.TurnText : string.IsNullOrWhiteSpace(message) ? "Interactive view" : message;
                    var added = AppendDisplayInfoTurn(text, a2uiSurface: surface);
                    return Result<DysonA2uiApplied, DysonA2uiError>.AsValue(
                        new DysonA2uiApplied(added.Id, surfaceId, surface.Revision, Deleted: false));
                }

                turn.A2uiSurface = surface;
                updated = turn;
                applied = new DysonA2uiApplied(
                    turn.Id,
                    surfaceId,
                    surface.Revision,
                    Deleted: false,
                    Rendered: hud || TurnHistory.IndexOf(turn) >= DysonA2uiSurfaceWindow.FirstRenderedIndex(Turns));
            }
        }

        TurnUpdated?.Invoke(this, updated);
        return Result<DysonA2uiApplied, DysonA2uiError>.AsValue(applied);
    }

    /// <summary>Line appended to a bubble whose surface <see cref="TryActualizeA2uiSurface"/> moved to the bottom of the chat.</summary>
    public const string A2uiMovedMarker = "Moved to the latest message.";

    /// <summary>
    /// ActualizeA2UISurface: moves the live surface <paramref name="surfaceId"/> off its DisplayInfo turn onto one newly
    /// appended DisplayInfo turn, so it is the newest chat bubble and the newest surface of the render window. The old
    /// bubble keeps its text plus <see cref="A2uiMovedMarker"/> and no surface (one live copy). A surface bound to an open
    /// question moves together with that question card; one bound to an answered question is refused. The HUD, unknown
    /// ids and error stubs are refused. Already the latest visible bubble (and no new text) is a no-op (<c>Moved</c> false).
    /// </summary>
    public Result<DysonA2uiActualized, string> TryActualizeA2uiSurface(string surfaceId, string? message)
    {
        if (string.IsNullOrWhiteSpace(surfaceId))
            return Result<DysonA2uiActualized, string>.AsError("surfaceId is required.");
        if (string.Equals(surfaceId, DysonMetaHud.SurfaceId, StringComparison.Ordinal))
            return Result<DysonA2uiActualized, string>.AsError(
                $"{DysonMetaHud.SurfaceId} is the session HUD (a drawer above the chat), not a chat bubble; it cannot be moved.");

        var newText = string.IsNullOrWhiteSpace(message) ? null : message.Trim();
        DysonAgentTurn old;
        DysonAgentTurn added;
        lock (_userQuestionGate)
        {
            var turn = FindA2uiSurfaceTurn(surfaceId);
            if (turn?.A2uiSurface is not { } surface)
                return Result<DysonA2uiActualized, string>.AsError($"surface '{surfaceId}' not found.");
            if (surface.Components.Count == 0)
                return Result<DysonA2uiActualized, string>.AsError(
                    $"surface '{surfaceId}' has no render (only an error); fix it with RenderA2ui first.");
            if (surface.QuestionId is { } bound)
            {
                if (turn.UserQuestion is not { Answer: null })
                    return Result<DysonA2uiActualized, string>.AsError(
                        $"surface '{surfaceId}' is bound to a question that is already answered or withdrawn; it cannot be moved.");
                // An embedded question hides its own card and bound form, so the moved bubble would show nothing.
                if (FindOtherSurfaceEmbedding(bound, surfaceId) is { } layout)
                    return Result<DysonA2uiActualized, string>.AsError(
                        $"surface '{surfaceId}' answers a question embedded in surface '{layout}'; move that surface instead.");
            }

            // Moving an aged-out layout back into the window must not embed a question twice (CheckQuestionSlots invariant).
            foreach (var slotted in DysonA2uiSurfaces.QuestionSlotIds(surface))
            {
                if (FindOtherSurfaceEmbedding(slotted, surfaceId) is { } other)
                    return Result<DysonA2uiActualized, string>.AsError(
                        $"surface '{surfaceId}' embeds a question that surface '{other}' already embeds; it cannot be moved.");
            }

            var lastVisible = -1;
            for (var i = TurnHistory.Count - 1; i >= 0; i--)
            {
                if (DysonMetaChatWindow.IsVisible(TurnHistory[i]))
                {
                    lastVisible = i;
                    break;
                }
            }

            if (lastVisible >= 0 && ReferenceEquals(TurnHistory[lastVisible], turn)
                && (newText is null || newText == turn.AssistantText))
            {
                return Result<DysonA2uiActualized, string>.AsValue(
                    new DysonA2uiActualized(turn.Id, turn.Id, surfaceId, Moved: false, turn));
            }

            var text = newText ?? StripMovedMarker(turn.AssistantText);
            if (string.IsNullOrWhiteSpace(text))
                text = "Interactive view";
            if (text == DysonMetaHud.TurnText)
                text = "\\" + text;

            var questionMoves = surface.QuestionId is not null;
            var now = DateTime.UtcNow;
            added = new DysonAgentTurn
            {
                Kind = DysonAgentTurnKind.DisplayInfo,
                AssistantText = text,
                StartedUtc = now,
                CompletedUtc = now,
                UserQuestion = questionMoves ? turn.UserQuestion : null,
                A2uiSurface = surface with { LastError = null },
            };
            if (turn.ConversationActions.Count > 0)
                added.RestoreConversationActions(turn.ConversationActions);

            // The surface's actions were hidden behind it (the surface wins); they travel with it so the old bubble shows no stray pills.
            turn.A2uiSurface = null;
            turn.RestoreConversationActions([]);
            if (questionMoves)
                turn.UserQuestion = null;
            turn.AssistantText = AppendMovedMarker(turn.AssistantText);
            old = turn;

            // ponytail: appended under the gate like TryApplyA2ui; TurnAdded handlers then run inside the (reentrant) gate.
            AddTurn(added);
        }

        TurnUpdated?.Invoke(this, old);
        return Result<DysonA2uiActualized, string>.AsValue(
            new DysonA2uiActualized(added.Id, old.Id, surfaceId, Moved: true, added));
    }

    private static string AppendMovedMarker(string? assistantText)
    {
        var text = (assistantText ?? "").TrimEnd();
        if (text.EndsWith(A2uiMovedMarker, StringComparison.Ordinal))
            return text;
        return text.Length == 0 ? A2uiMovedMarker : text + "\n\n" + A2uiMovedMarker;
    }

    private static string StripMovedMarker(string? assistantText)
    {
        var text = (assistantText ?? "").TrimEnd();
        while (text.EndsWith(A2uiMovedMarker, StringComparison.Ordinal))
            text = text[..^A2uiMovedMarker.Length].TrimEnd();
        return text;
    }

    /// <summary>
    /// Inline error strip for a failed RenderA2ui call. An existing surface keeps its last good render and
    /// gets <see cref="DysonA2uiSurface.LastError"/>. Otherwise a stub (no components, revision 0) goes on
    /// the open question's turn, or on one new DisplayInfo turn. A retry with the same id may createSurface
    /// over the stub, so errors never stack bubbles. A blank or reserved id gets no stub.
    /// </summary>
    public void NoteA2uiError(string surfaceId, Guid? questionId, string? message, DysonA2uiError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrWhiteSpace(surfaceId)
            || surfaceId.StartsWith(DysonA2uiProtocol.ReservedSurfacePrefix, StringComparison.Ordinal))
            return;

        var hud = string.Equals(surfaceId, DysonMetaHud.SurfaceId, StringComparison.Ordinal);
        DysonAgentTurn updated;
        lock (_userQuestionGate)
        {
            var turn = hud ? DysonMetaHud.FindTurn(Turns) : FindA2uiSurfaceTurn(surfaceId);
            if (turn?.A2uiSurface is { } existing)
            {
                turn.A2uiSurface = existing with { LastError = error.Message };
                updated = turn;
            }
            else if (hud && turn is not null)
            {
                // The HUD turn outlived a deleteSurface: the stub goes back on it, never on a bubble.
                turn.A2uiSurface = A2uiStub(surfaceId, null, error);
                updated = turn;
            }
            else if (!hud && questionId is { } q)
            {
                // A bad or busy questionId gets no stub; the tool result alone carries the error.
                if (CheckOpenQuestion(q) is not null)
                    return;
                var questionTurn = FindUserQuestionTurn(q)!;
                if (questionTurn.A2uiSurface is not null)
                    return;
                questionTurn.A2uiSurface = A2uiStub(surfaceId, q, error);
                updated = questionTurn;
            }
            else
            {
                var text = hud ? DysonMetaHud.TurnText : string.IsNullOrWhiteSpace(message) ? "Interactive view" : message;
                AppendDisplayInfoTurn(text, a2uiSurface: A2uiStub(surfaceId, null, error));
                return;
            }
        }

        TurnUpdated?.Invoke(this, updated);
    }

    private static DysonA2uiSurface A2uiStub(string surfaceId, Guid? questionId, DysonA2uiError error) =>
        new(surfaceId, questionId, new Dictionary<string, JsonObject>(StringComparer.Ordinal), new JsonObject(), 0, error.Message);

    private static Result<DysonA2uiApplied, DysonA2uiError> A2uiFail(string? surfaceId, string path, string message) =>
        Result<DysonA2uiApplied, DysonA2uiError>.AsError(
            new DysonA2uiError(DysonA2uiProtocol.ValidationFailed, surfaceId, path, message));

    /// <summary>Null when <paramref name="questionId"/> is an open question card of this session; else the reason.</summary>
    private string? CheckOpenQuestion(Guid questionId)
    {
        if (FindSecureDataTurn(questionId) is not null)
            return "That id is a secure data request, not a question.";
        return FindUserQuestionTurn(questionId)?.UserQuestion switch
        {
            null => "Question not found.",
            { Answer: not null } => "Question already answered.",
            _ => null,
        };
    }

    private DysonAgentTurn? FindA2uiSurfaceTurn(string surfaceId)
    {
        foreach (var turn in Turns)
        {
            if (turn.Kind == DysonAgentTurnKind.DisplayInfo
                && turn.A2uiSurface is { } surface
                && string.Equals(surface.SurfaceId, surfaceId, StringComparison.Ordinal))
            {
                return turn;
            }
        }

        return null;
    }

    /// <summary>
    /// QuestionSlot session checks on the applied, unpublished surface. Ids the previous revision already
    /// embedded skip the open check, so a slot whose question was answered later still updates. The HUD drawer is
    /// independent of chat embedding: it may embed a question a chat layout also embeds (no cross-surface check).
    /// </summary>
    private DysonA2uiError? CheckQuestionSlots(
        DysonA2uiSurface surface,
        DysonA2uiSurface? current,
        IReadOnlyList<DysonA2uiMessage> messages)
    {
        var ids = DysonA2uiSurfaces.QuestionSlotIds(surface);
        if (ids.Count == 0)
            return null;

        var before = current is null
            ? new HashSet<Guid>()
            : new HashSet<Guid>(DysonA2uiSurfaces.QuestionSlotIds(current));
        var seen = new HashSet<Guid>();
        var hud = string.Equals(surface.SurfaceId, DysonMetaHud.SurfaceId, StringComparison.Ordinal);
        foreach (var id in ids)
        {
            string? reason = null;
            if (!seen.Add(id))
                reason = "QuestionSlot: question already embedded in this surface";
            else if (surface.QuestionId == id)
                reason = "QuestionSlot: question is this surface's own bound question";
            else if (!before.Contains(id) && CheckOpenQuestion(id) is not null)
                reason = "QuestionSlot: question not found or not open";
            else if (!hud && FindOtherSurfaceEmbedding(id, surface.SurfaceId) is { } other)
                reason = $"QuestionSlot: question already embedded in surface {other}";

            if (reason is not null)
                return new DysonA2uiError(
                    DysonA2uiProtocol.ValidationFailed,
                    surface.SurfaceId,
                    QuestionSlotPointer(messages, id),
                    reason);
        }

        return null;
    }

    /// <summary>
    /// Another rendered surface already embedding <paramref name="questionId"/>. An aged-out surface (outside the
    /// newest-50 window) does not render its slot, so it does not block a new embedding. The HUD turn never counts
    /// (a drawer slot does not hide the chat card, see <see cref="DysonMetaHud"/>).
    /// </summary>
    private string? FindOtherSurfaceEmbedding(Guid questionId, string surfaceId)
    {
        // Same cutoff MetaChatItems.Build draws: inside both the chat display window and the newest-50 surfaces.
        var first = Math.Max(DysonMetaChatWindow.DisplayStart(Turns), DysonA2uiSurfaceWindow.FirstRenderedIndex(Turns));
        for (var i = first; i < Turns.Count; i++)
        {
            var turn = Turns[i];
            if (turn.Kind != DysonAgentTurnKind.DisplayInfo
                || turn.A2uiSurface is not { } other
                || DysonMetaHud.IsHudTurn(turn)
                || string.Equals(other.SurfaceId, surfaceId, StringComparison.Ordinal))
                continue;
            if (DysonA2uiSurfaces.QuestionSlotIds(other).Contains(questionId))
                return other.SurfaceId;
        }

        return null;
    }

    /// <summary>Pointer to the last QuestionSlot in this call naming <paramref name="questionId"/>.</summary>
    private static string QuestionSlotPointer(IReadOnlyList<DysonA2uiMessage> messages, Guid questionId)
    {
        var pointer = "/messages";
        foreach (var m in messages)
        {
            if (m.Body["components"] is not JsonArray components)
                continue;
            for (var k = 0; k < components.Count; k++)
            {
                if (components[k] is JsonObject c
                    && c["questionId"] is JsonValue v
                    && v.TryGetValue<string>(out var raw)
                    && Guid.TryParse(raw, out var parsed)
                    && parsed == questionId)
                {
                    pointer = $"{m.Path}/components/{k}/questionId";
                }
            }
        }

        return pointer;
    }

    /// <summary>
    /// Binds <paramref name="key"/> to an in-process func. Same key replaces.
    /// Not persisted and not copied onto child sessions.
    /// </summary>
    public VoidResult<string> RegisterConversationAction(
        string key,
        Func<CancellationToken, Task<Result<string, string>>> func)
    {
        var trimmed = key?.Trim() ?? "";
        if (trimmed.Length == 0)
            return VoidResult<string>.AsError("Conversation action key is required.");
        if (func is null)
            return VoidResult<string>.AsError("Conversation action func is required.");

        lock (_conversationActionsGate)
            _conversationActions[trimmed] = func;

        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Runs the func registered for <paramref name="key"/>.
    /// A blank key, a reserved built-in prefix, an unknown key, a failed
    /// <see cref="Result{TValue, TError}"/>, or a thrown func is a failed result.
    /// Does not add or remove turns. Reserved prefixes never run a delegate.
    /// </summary>
    public async Task<Result<string, string>> InvokeConversationActionAsync(
        string key,
        CancellationToken cancellationToken)
    {
        var trimmed = key?.Trim() ?? "";
        if (trimmed.Length == 0)
            return Result<string, string>.AsError("Conversation action key is required.");

        if (DysonBuiltInConversationActions.IsReservedPrefix(trimmed))
            return Result<string, string>.AsError($"Conversation action '{trimmed}' is reserved.");

        Func<CancellationToken, Task<Result<string, string>>>? func;
        lock (_conversationActionsGate)
        {
            if (!_conversationActions.TryGetValue(trimmed, out func))
                return Result<string, string>.AsError($"Conversation action '{trimmed}' is not registered.");
        }

        try
        {
            var result = await func(cancellationToken).ConfigureAwait(false);
            return result ?? Result<string, string>.AsError("Conversation action returned no result.");
        }
        catch (Exception ex)
        {
            var message = string.IsNullOrWhiteSpace(ex.Message)
                ? "Conversation action failed."
                : ex.Message;
            return Result<string, string>.AsError(message, ex);
        }
    }

    /// <summary>
    /// Appends an incomplete UI-only <see cref="DysonAgentTurnKind.WorktreeCreating"/> turn
    /// (spinner until <see cref="CompleteWorktreeCreatingTurn"/> /
    /// <see cref="FailWorktreeCreatingTurn"/>). No inference.
    /// </summary>
    public DysonAgentTurn BeginWorktreeCreatingTurn()
    {
        const string title = "Creating worktree…";
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.WorktreeCreating,
            AgentTitle = title,
            AssistantText = title,
            StartedUtc = DateTime.UtcNow,
            CompletedUtc = null,
        };
        AddTurn(turn);
        return turn;
    }

    /// <summary>
    /// Marks a <see cref="DysonAgentTurnKind.WorktreeCreating"/> turn complete with a ready banner.
    /// </summary>
    public void CompleteWorktreeCreatingTurn(DysonAgentTurn turn, string path, string branch)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        RequireWorktreeCreatingTurn(turn);
        turn.CompletedUtc = DateTime.UtcNow;
        turn.AssistantText = $"Worktree ready — `{branch.Trim()}` at `{path.Trim()}`";
        BumpTranscriptGeneration();
    }

    /// <summary>
    /// Marks a <see cref="DysonAgentTurnKind.WorktreeCreating"/> turn complete with the error text.
    /// </summary>
    public void FailWorktreeCreatingTurn(DysonAgentTurn turn, string error)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        RequireWorktreeCreatingTurn(turn);
        turn.CompletedUtc = DateTime.UtcNow;
        turn.AssistantText = error.Trim();
        BumpTranscriptGeneration();
    }

    private static void RequireWorktreeCreatingTurn(DysonAgentTurn turn)
    {
        if (turn.Kind != DysonAgentTurnKind.WorktreeCreating)
            throw new ArgumentException("Turn must be WorktreeCreating.", nameof(turn));
    }

    /// <summary>
    /// Appends a completed <see cref="DysonAgentTurnKind.ModeSwitch"/> turn
    /// (<see cref="DysonAgentTurn.Instruction"/> = <c>From→To</c>, banner in
    /// <see cref="DysonAgentTurn.AssistantText"/>). No inference. Included in provider
    /// transcripts as a short harness user message.
    /// </summary>
    public DysonAgentTurn AppendModeSwitchTurn(string fromMode, string toMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fromMode);
        ArgumentException.ThrowIfNullOrWhiteSpace(toMode);
        var from = fromMode.Trim();
        var to = toMode.Trim();
        var now = DateTime.UtcNow;
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.ModeSwitch,
            Instruction = $"{from}→{to}",
            AssistantText = $"Switched to {to}",
            StartedUtc = now,
            CompletedUtc = now,
        };
        AddTurn(turn);
        return turn;
    }

    /// <summary>
    /// Compacts eligible older turns' tool history when thresholds are met.
    /// Call before building the next provider request.
    /// </summary>
    public VoidResult<string> OptimizeContextIfNeeded()
    {
        if (!ContextOptimizer.ShouldOptimize(TurnHistory, TokenCounter))
            return VoidResult<string>.Success;

        var result = ContextOptimizer.Optimize(TurnHistory, TokenCounter);
        BumpTranscriptGeneration();
        return result;
    }

    /// <summary>
    /// Runs <see cref="OptimizeContextIfNeeded"/> only when <see cref="DysonAppSettingKeys.ToolHistoryCompaction"/>
    /// is <c>"true"</c>: compaction rewrites already-cached prefix bytes. Missing setting, no settings port, or a
    /// failed read is off. Call once at the start of a prompt turn.
    /// </summary>
    protected internal async Task OptimizeContextIfEnabledAsync(CancellationToken cancellationToken)
    {
        if (Config.AppSettings is not { } settings)
            return;

        var setting = await settings
            .GetSettingAsync(DysonAppSettingKeys.ToolHistoryCompaction, cancellationToken)
            .ConfigureAwait(false);
        if (!setting.IsError && string.Equals(setting.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            OptimizeContextIfNeeded();
    }

    public abstract Task<VoidResult<string>> LoadFunctionalContextAsync(
        CancellationToken cancellationToken = default);

    public abstract Task<VoidResult<string>> PromptAsync(
        string prompt,
        CancellationToken cancellationToken = default);

    public abstract Task<VoidResult<string>> PromptAsync(
        string prompt,
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a pre-built harness/user turn (preserves <see cref="DysonAgentTurn.Kind"/>).
    /// Used for completion confirm / report / continuation and host queue drain.
    /// </summary>
    public abstract Task<VoidResult<string>> PromptHarnessTurnAsync(
        DysonAgentTurn turn,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as <see cref="PromptHarnessTurnAsync(DysonAgentTurn, CancellationToken)"/> with
    /// workspace-relative paths appended to the round-0 user message (<c>Attached paths:</c>).
    /// Default ignores paths; OpenAI-compatible sessions honor them.
    /// </summary>
    public virtual Task<VoidResult<string>> PromptHarnessTurnAsync(
        DysonAgentTurn turn,
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        return PromptHarnessTurnAsync(turn, cancellationToken);
    }

    /// <summary>
    /// Work-mode Build plan: creates a <see cref="DysonAgentTurnKind.BeginBuildPlan"/> turn
    /// and runs the same tool/reply loop as <see cref="PromptAsync"/>.
    /// Optional <paramref name="reportBlocks"/> fold buffered Explore reports into the Instruction.
    /// </summary>
    public abstract Task<VoidResult<string>> PromptBeginBuildPlanAsync(
        string planRelativePath,
        IReadOnlyList<string>? reportBlocks = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the report block of a delivered subagent report (newest 50 per root Meta Agent session).
    /// No-op unless this is a persisted root Meta Agent with a store configured. A store failure is logged
    /// and never blocks the report turn.
    /// </summary>
    protected async Task RecordSubagentReportAsync(
        DysonAgentInterrupt interrupt,
        string? title,
        CancellationToken cancellationToken)
    {
        var repo = Config.MetaSubagentReports;
        if (repo is null
            || Parent is not null
            || PersistenceId == Guid.Empty
            || !string.Equals(Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var stored = await repo.AddAsync(
                    PersistenceId,
                    DysonSubagentReportPrompt.BuildStoredTitle(interrupt, title),
                    DysonSubagentReportPrompt.FormatReportBlock(interrupt, title),
                    cancellationToken)
                .ConfigureAwait(false);
            if (stored.IsError)
                AppendLog($"Subagent report not stored: {stored.Error}");
        }
        catch (OperationCanceledException)
        {
            // Stop while waiting on the DB gate: let the turn itself observe the cancellation, so the
            // host drain gets "Prompt was cancelled" instead of an escaped exception.
            AppendLog("Subagent report not stored: cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog($"Subagent report not stored: {ex.Message}");
        }
    }

    /// <summary>
    /// Parent auto-turn after subagent completion: creates a
    /// <see cref="DysonAgentTurnKind.SubagentReportProcessing"/> turn and runs the same
    /// tool/reply loop as <see cref="PromptAsync"/> (analyze report, then continue — one turn).
    /// </summary>
    public abstract Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
        DysonAgentInterrupt interrupt,
        string? title = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prompt-queue drain path when Instruction is already built
    /// (<see cref="DysonAgentTurnKind.SubagentReportProcessing"/>).
    /// </summary>
    public abstract Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
        string instruction,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Parent auto-turn after a subscribed long-running shell exits: creates a
    /// <see cref="DysonAgentTurnKind.ShellExited"/> turn with auto-read tail and runs the same
    /// tool/reply loop as <see cref="PromptAsync"/>.
    /// </summary>
    public abstract Task<VoidResult<string>> PromptShellExitedAsync(
        DysonAgentInterrupt interrupt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Prefer draining the interrupt queue (see <see cref="WaitForInterruptAsync"/> /
    /// <see cref="TryDequeueInterrupt"/>) when mapping notify events, so Work’s async loop
    /// observes subagent completions without busy-polling.
    /// </summary>
    public abstract Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
        CancellationToken cancellationToken = default);
}
