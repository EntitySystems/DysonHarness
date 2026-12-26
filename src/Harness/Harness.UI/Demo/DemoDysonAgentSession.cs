using System.Text.Json;
using DysonHarness;

namespace Harness.UI.Demo;

public sealed class DemoDysonAgentSession : DysonAgentSession
{
    private readonly IDysonSessionRepository? _store;
    private readonly IDysonModelRepository? _models;
    private Guid _workDirectoryId;
    private string? _workDirectoryPath;
    private readonly string? _registeredWorkDirectoryPath;

    public DemoDysonAgentSession(
        string agentMode,
        DysonAgentSessionConfig config,
        DysonAgentProvider provider,
        IDysonSessionRepository? store = null,
        Guid workDirectoryId = default,
        IDysonModelRepository? models = null,
        string? systemPromptSuffix = null,
        string? workDirectoryAbsolutePath = null,
        string? registeredWorkDirectoryAbsolutePath = null)
        : base(agentMode, config, provider, systemPromptSuffix)
    {
        _store = store;
        SessionStore = store;
        _workDirectoryId = workDirectoryId;
        _models = models;
        _workDirectoryPath = string.IsNullOrWhiteSpace(workDirectoryAbsolutePath)
            ? null
            : Path.GetFullPath(workDirectoryAbsolutePath);
        _registeredWorkDirectoryPath = string.IsNullOrWhiteSpace(registeredWorkDirectoryAbsolutePath)
            ? _workDirectoryPath
            : Path.GetFullPath(registeredWorkDirectoryAbsolutePath);
        RegisteredWorkDirectoryAbsolutePath = _registeredWorkDirectoryPath;
    }

    public Guid WorkDirectoryId => _workDirectoryId;

    public string? WorkDirectoryPath => _workDirectoryPath;

    /// <summary>Rebinds native workspace root (registered checkout vs session worktree).</summary>
    public override void RebindWorkDirectoryPath(string absolutePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(absolutePath);
        _workDirectoryPath = Path.GetFullPath(absolutePath);
    }

    /// <summary>
    /// Creates a new persisted root session and assigns <see cref="DysonAgentSession.PersistenceId"/>.
    /// </summary>
    public static async Task<Result<DemoDysonAgentSession, string>> CreateAsync(
        IDysonSessionRepository store,
        DemoDysonAgentProvider provider,
        Guid workDirectoryId,
        string agentMode = DysonAgentModes.Work,
        DysonAgentSessionConfig? config = null,
        string? title = null,
        IDysonModelRepository? models = null,
        string? workDirectoryAbsolutePath = null,
        bool worktreeEnabled = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(provider);

        if (workDirectoryId == Guid.Empty)
            return Result<DemoDysonAgentSession, string>.AsError("Work directory is required.");

        config ??= new DysonAgentSessionConfig();
        var providerKind = DysonProviderKinds.EffectiveKind(
            provider.ProviderKind, provider.BaseUrl, provider.ApiKey);
        var suffix = DysonAgentSystemPrompts.JoinSystemPromptSuffix(
            await DysonAgentSystemPrompts.BuildSessionSystemPromptSuffixAsync(
                    models, providerKind, workDirectoryAbsolutePath, agentMode, cancellationToken)
                .ConfigureAwait(false),
            DysonAgentSystemPrompts.BuildWorktreePromptBlock(
                worktreeEnabled,
                worktreeAbsolutePath: null,
                worktreeBranch: null,
                workDirectoryAbsolutePath ?? ""));
        var session = new DemoDysonAgentSession(
            agentMode, config, provider, store, workDirectoryId, models, suffix,
            workDirectoryAbsolutePath);
        session.WorktreeEnabled = worktreeEnabled;
        session.ConfigureRootInterAgentTools();
        session.SlugDefaultMaxTargetContextTokens = provider.DefaultMaxTargetContextTokens;
        var initialTitle = title ?? "New session";
        session.SetDisplayTitle(initialTitle);

        var create = await store.CreateSessionAsync(
            new DysonSessionCreateRequest
            {
                RuntimeId = 0,
                AgentMode = agentMode,
                ModelSlugId = provider.SlugId,
                WorkDirectoryId = workDirectoryId,
                ReasoningEffort = provider.ReasoningEffort,
                MaxTargetContextTokens = null,
                McpAccessMode = config.McpAccessMode,
                Title = initialTitle,
                SystemPromptSnapshot = session.SystemPrompt,
                Status = DysonSessionStatus.Active,
                WorktreeEnabled = worktreeEnabled,
            },
            cancellationToken).ConfigureAwait(false);

        if (create.IsError)
            return Result<DemoDysonAgentSession, string>.AsError(create.Error);

        session.SetPersistenceId(create.Value);

        var createdLog = DysonSessionLogPayload.CreateEntry(
            create.Value,
            DysonSessionLogKind.SessionCreated,
            new DysonSessionLogSessionCreated(create.Value, agentMode, RuntimeId: 0));

        var append = await store.AppendLogAsync(createdLog, cancellationToken).ConfigureAwait(false);
        if (append.IsError)
            return Result<DemoDysonAgentSession, string>.AsError(append.Error);

        return Result<DemoDysonAgentSession, string>.AsValue(session);
    }

    /// <summary>
    /// Loads a persisted session, hydrates turns/logs, and optionally appends a SessionResumed log.
    /// </summary>
    public static async Task<Result<DemoDysonAgentSession, string>> LoadAsync(
        IDysonSessionRepository store,
        Guid sessionId,
        DemoDysonAgentProvider provider,
        DysonAgentSessionConfig? config = null,
        IDysonModelRepository? models = null,
        bool appendResumeLog = true,
        string? workDirectoryAbsolutePath = null,
        string? registeredWorkDirectoryAbsolutePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(provider);

        var full = await store.GetFullSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (full.IsError)
            return Result<DemoDysonAgentSession, string>.AsError(full.Error);

        var state = full.Value;
        config ??= new DysonAgentSessionConfig
        {
            McpAccessMode = state.Session.McpAccessMode,
        };

        var registered = registeredWorkDirectoryAbsolutePath ?? workDirectoryAbsolutePath ?? "";
        var providerKind = DysonProviderKinds.EffectiveKind(
            provider.ProviderKind, provider.BaseUrl, provider.ApiKey);
        var suffix = DysonAgentSystemPrompts.JoinSystemPromptSuffix(
            await DysonAgentSystemPrompts.BuildSessionSystemPromptSuffixAsync(
                    models, providerKind, workDirectoryAbsolutePath, state.Session.AgentMode, cancellationToken)
                .ConfigureAwait(false),
            DysonAgentSystemPrompts.BuildWorktreePromptBlock(
                state.Session.WorktreeEnabled,
                state.Session.WorktreeAbsolutePath,
                state.Session.WorktreeBranch,
                registered));
        var session = new DemoDysonAgentSession(
            state.Session.AgentMode,
            config,
            provider,
            store,
            state.Session.WorkDirectoryId ?? Guid.Empty,
            models,
            suffix,
            workDirectoryAbsolutePath,
            registeredWorkDirectoryAbsolutePath: registeredWorkDirectoryAbsolutePath ?? workDirectoryAbsolutePath);
        session.RestoreFromPersisted(state);
        session.SlugDefaultMaxTargetContextTokens = provider.DefaultMaxTargetContextTokens;
        if (state.Session.ParentSessionId is null)
            session.ConfigureRootInterAgentTools();

        if (appendResumeLog)
        {
            var resumedLog = DysonSessionLogPayload.CreateEntry(
                sessionId,
                DysonSessionLogKind.SessionResumed,
                new DysonSessionLogSessionResumed(sessionId));

            var append = await store.AppendLogAsync(resumedLog, cancellationToken).ConfigureAwait(false);
            if (append.IsError)
                return Result<DemoDysonAgentSession, string>.AsError(append.Error);
        }

        return Result<DemoDysonAgentSession, string>.AsValue(session);
    }

    /// <summary>
    /// Cancels the fire-and-forget demo echo <see cref="CreateChildAsync"/> starts.
    /// Does not mark the child terminal. Demo scripting only.
    /// </summary>
    public void CancelDemoBackgroundRun() => CancelBackgroundRun();

    /// <summary>
    /// Demo scripting only: Meta Agent Drone children stay on the registered checkout instead of
    /// forking a git worktree (the demo sandbox is a plain temp folder, not a repository).
    /// </summary>
    public bool SuppressDroneWorktrees { get; set; }

    public override async Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
        string agentMode,
        string task,
        string? context = null,
        IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
        string? modelSlug = null,
        string? reasoningEffort = null,
        IReadOnlyList<string>? contextFiles = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentMode);
        ArgumentException.ThrowIfNullOrWhiteSpace(task);

        var gate = ValidateSubagentSpawn(Mode, agentMode, Config.CustomAgents);
        if (gate.IsError)
            return Result<DysonStartSubagentResult, string>.AsError(gate.Error);

        if (_store is null)
            return Result<DysonStartSubagentResult, string>.AsError("Session store is required to spawn subagents.");

        if (PersistenceId == Guid.Empty)
            return Result<DysonStartSubagentResult, string>.AsError("Parent session must be persisted before spawning.");

        if (_workDirectoryId == Guid.Empty)
            return Result<DysonStartSubagentResult, string>.AsError("Work directory is required to spawn subagents.");

        var resolved = await ResolveChildProviderAsync(agentMode, modelSlug, reasoningEffort, cancellationToken)
            .ConfigureAwait(false);
        if (resolved.IsError)
            return Result<DysonStartSubagentResult, string>.AsError(resolved.Error);

        var childProvider = resolved.Value;

        var firstTurn = DysonSessionInitialization.CreateTurn(BuildChildFirstPrompt(Mode, agentMode, task, context));
        var attached = await AttachContextFilesToChildTurnAsync(
                firstTurn,
                contextFiles,
                _workDirectoryPath,
                Config.PluginContributions,
                cancellationToken,
                Mode)
            .ConfigureAwait(false);
        if (attached.IsError)
            return Result<DysonStartSubagentResult, string>.AsError(attached.Error);

        var (isolateWorktree, suppressWorktree) = SuppressDroneWorktrees
            && string.Equals(agentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase)
                ? (false, true)
                : ResolveMetaAgentDroneWorktree(agentMode);
        var childWorktreeEnabled = suppressWorktree ? false : isolateWorktree || WorktreeEnabled;
        var childWorktreePath = suppressWorktree || isolateWorktree ? null : WorktreeAbsolutePath;
        var childWorktreeBranch = suppressWorktree || isolateWorktree ? null : WorktreeBranch;

        var providerKind = childProvider is DemoDysonAgentProvider demoKind
            ? DysonProviderKinds.EffectiveKind(demoKind.ProviderKind, demoKind.BaseUrl, demoKind.ApiKey)
            : DysonProviderKinds.Demo;
        var registered = _registeredWorkDirectoryPath ?? _workDirectoryPath ?? "";
        var childWorkDirectory = suppressWorktree && !string.IsNullOrWhiteSpace(registered)
            ? ResolveMetaAgentDroneSuppressWorkDirectory(registered)
            : _workDirectoryPath;
        var worktreePrompt = suppressWorktree
            ? MetaAgentDroneSuppressPromptBlock()
            : DysonAgentSystemPrompts.BuildWorktreePromptBlock(
                childWorktreeEnabled, childWorktreePath, childWorktreeBranch, registered);
        var suffix = DysonAgentSystemPrompts.JoinSystemPromptSuffix(
            await DysonAgentSystemPrompts.BuildSessionSystemPromptSuffixAsync(
                    _models, providerKind, childWorkDirectory, agentMode, cancellationToken)
                .ConfigureAwait(false),
            worktreePrompt);

        var child = new DemoDysonAgentSession(
            agentMode, Config, childProvider, _store, _workDirectoryId, _models, suffix,
            childWorkDirectory,
            registeredWorkDirectoryAbsolutePath: _registeredWorkDirectoryPath);
        child.WorktreeEnabled = childWorktreeEnabled;
        child.WorktreeAbsolutePath = childWorktreePath;
        child.WorktreeBranch = childWorktreeBranch;
        RegisterSubagent(child);

        async Task<Result<DysonStartSubagentResult, string>> FailRegisteredChild(string error)
        {
            await AbandonRegisteredChildAsync(child, cancellationToken).ConfigureAwait(false);
            return Result<DysonStartSubagentResult, string>.AsError(error);
        }

        var title = TitleFromTask(task);
        child.SetDisplayTitle(title);
        if (childProvider is DemoDysonAgentProvider demoSlug)
            child.SlugDefaultMaxTargetContextTokens = demoSlug.DefaultMaxTargetContextTokens;

        Guid? modelSlugId = childProvider is DemoDysonAgentProvider demo ? demo.SlugId : null;

        var create = await _store.CreateSessionAsync(
            new DysonSessionCreateRequest
            {
                RuntimeId = child.Id,
                ParentSessionId = PersistenceId,
                AgentMode = agentMode,
                ModelSlugId = modelSlugId,
                WorkDirectoryId = _workDirectoryId,
                ReasoningEffort = childProvider is DemoDysonAgentProvider dEffort
                    ? dEffort.ReasoningEffort
                    : null,
                MaxTargetContextTokens = null,
                McpAccessMode = Config.McpAccessMode,
                Title = title,
                SystemPromptSnapshot = child.SystemPrompt,
                Status = DysonSessionStatus.Active,
                WorktreeEnabled = childWorktreeEnabled,
                WorktreeAbsolutePath = childWorktreePath,
                WorktreeBranch = childWorktreeBranch,
            },
            cancellationToken).ConfigureAwait(false);

        if (create.IsError)
            return await FailRegisteredChild(create.Error).ConfigureAwait(false);

        child.SetPersistenceId(create.Value);

        if (isolateWorktree)
        {
            var bound = await child.BindOwnWorktreeAsync(registered, cancellationToken)
                .ConfigureAwait(false);
            if (bound.IsError)
                return await FailRegisteredChild(bound.Error).ConfigureAwait(false);

            var reboundSuffix = DysonAgentSystemPrompts.JoinSystemPromptSuffix(
                await DysonAgentSystemPrompts.BuildSessionSystemPromptSuffixAsync(
                        _models, providerKind, child.WorkDirectoryPath, agentMode, cancellationToken)
                    .ConfigureAwait(false),
                DysonAgentSystemPrompts.BuildWorktreePromptBlock(
                    true, child.WorktreeAbsolutePath, child.WorktreeBranch, registered));
            child.ReplaceSystemPromptSuffix(reboundSuffix);

            var persist = await _store.UpdateSessionMetaAsync(
                    new DysonSessionMetaUpdate
                    {
                        SessionId = child.PersistenceId,
                        UpdateWorktreeEnabled = true,
                        WorktreeEnabled = true,
                        UpdateWorktreeLocation = true,
                        WorktreeAbsolutePath = child.WorktreeAbsolutePath,
                        WorktreeBranch = child.WorktreeBranch,
                        SystemPromptSnapshot = child.SystemPrompt,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (persist.IsError)
                return await FailRegisteredChild(persist.Error).ConfigureAwait(false);
        }

        if (initialTodos is { Count: > 0 })
        {
            var seeded = await child.ReplaceTodosAsync(initialTodos, cancellationToken).ConfigureAwait(false);
            if (seeded.IsError)
                return await FailRegisteredChild(seeded.Error).ConfigureAwait(false);
        }

        var createdLog = DysonSessionLogPayload.CreateEntry(
            create.Value,
            DysonSessionLogKind.SessionCreated,
            new DysonSessionLogSessionCreated(create.Value, agentMode, RuntimeId: child.Id));

        var append = await _store.AppendLogAsync(createdLog, cancellationToken).ConfigureAwait(false);
        if (append.IsError)
            return await FailRegisteredChild(append.Error).ConfigureAwait(false);

        var runCts = new CancellationTokenSource();
        child.AttachBackgroundRun(runCts);
        KickOffChildPrompt(
            child,
            firstTurn,
            runCts);

        AppendLog($"started subagent {child.Id} ({agentMode}): {title}");

        string? slug = null;
        string? label = null;
        if (childProvider is DemoDysonAgentProvider d)
        {
            slug = d.Slug;
            label = $"{d.DisplayAlias} · {d.ProviderDisplayName} / {d.Slug}";
        }

        return Result<DysonStartSubagentResult, string>.AsValue(new DysonStartSubagentResult
        {
            SubagentId = child.Id,
            PersistenceId = child.PersistenceId,
            AgentMode = agentMode,
            Title = title,
            ModelSlug = slug,
            ModelLabel = label,
        });
    }

    private async Task<Result<DysonAgentProvider, string>> ResolveChildProviderAsync(
        string agentMode,
        string? modelSlug,
        string? reasoningEffort,
        CancellationToken cancellationToken)
    {
        if (Config.TryGetSubagentDefaultWhenSlugOmitted(modelSlug, agentMode)
            is DemoDysonAgentProvider modeDefault)
        {
            if (reasoningEffort is null)
                return Result<DysonAgentProvider, string>.AsValue(modeDefault);

            return Result<DysonAgentProvider, string>.AsValue(
                modeDefault.WithReasoningEffort(reasoningEffort));
        }

        if (string.IsNullOrWhiteSpace(modelSlug))
        {
            if (reasoningEffort is null)
                return Result<DysonAgentProvider, string>.AsValue(Provider);

            if (Provider is DemoDysonAgentProvider demoParent)
            {
                return Result<DysonAgentProvider, string>.AsValue(
                    demoParent.WithReasoningEffort(reasoningEffort));
            }

            return Result<DysonAgentProvider, string>.AsValue(Provider);
        }

        if (_models is null)
            return Result<DysonAgentProvider, string>.AsError(
                "Model store is required to resolve modelSlug.");

        var found = await _models.FindSlugByNameAsync(modelSlug.Trim(), cancellationToken)
            .ConfigureAwait(false);
        if (found.IsError)
            return Result<DysonAgentProvider, string>.AsError(found.Error);

        var slugEntity = found.Value;
        var provider = slugEntity.Provider;
        var kind = DysonProviderKinds.EffectiveKind(
            provider?.ProviderKind ?? DysonProviderKinds.Demo,
            provider?.BaseUrl,
            provider?.ApiKey);

        if (!string.Equals(kind, DysonProviderKinds.Demo, StringComparison.Ordinal))
        {
            return Result<DysonAgentProvider, string>.AsError(
                $"modelSlug '{modelSlug.Trim()}' is not demo (same provider kind as parent required).");
        }

        return Result<DysonAgentProvider, string>.AsValue(
            new DemoDysonAgentProvider(slugEntity, reasoningEffort));
    }

    public override Task<VoidResult<string>> LoadFunctionalContextAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(VoidResult<string>.Success);

    public override Task<VoidResult<string>> PromptAsync(
        string prompt,
        CancellationToken cancellationToken = default) =>
        PromptAsync(prompt, [], cancellationToken);

    public override Task<VoidResult<string>> PromptAsync(
        string prompt,
        IReadOnlyList<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(filePaths);

        var isRenameReview = TurnHistory.Count % DysonSessionInitialization.RenameSessionReviewInterval == 0;
        var turn = TurnHistory.Count == 0
            ? DysonSessionInitialization.CreateTurn(prompt)
            : new DysonAgentTurn
            {
                Kind = DysonAgentTurnKind.Normal,
                Instruction = prompt,
                StartedUtc = DateTime.UtcNow,
            };

        // Mock RenameSession only on review cadence (turns 1, 9, 17, …) — not every turn.
        if (isRenameReview)
        {
            var renameTitle = Truncate(prompt.Trim(), 64);
            turn.ToolCalls.Add(new DysonToolCall
            {
                CallId = "",
                ToolName = "RenameSession",
                Stage = 0,
                ArgumentsJson = JsonSerializer.Serialize(new { title = renameTitle }),
            });
        }

        SeedDemoTools(turn);
        return PromptWithTurnAsync(turn, prompt, cancellationToken);
    }

    public override Task<VoidResult<string>> PromptHarnessTurnAsync(
        DysonAgentTurn turn,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(turn);
        SeedDemoTools(turn);
        return PromptWithTurnAsync(turn, turn.Instruction ?? turn.Kind.ToString(), cancellationToken);
    }

    public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
        string planRelativePath,
        IReadOnlyList<string>? reportBlocks = null,
        CancellationToken cancellationToken = default)
    {
        var turn = DysonBeginBuildPlanFlow.CreateTurn(planRelativePath, reportBlocks);
        SeedDemoTools(turn);
        return PromptWithTurnAsync(turn, turn.Instruction ?? planRelativePath, cancellationToken);
    }

    public override async Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
        DysonAgentInterrupt interrupt,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        MarkChildReportDelivered(interrupt.SubagentId);
        await RecordSubagentReportAsync(interrupt, title, cancellationToken).ConfigureAwait(false);
        var turn = DysonSubagentReportPrompt.CreateTurn(interrupt, title);
        SeedDemoTools(turn);
        return await PromptWithTurnAsync(turn, turn.Instruction ?? "Subagent report", cancellationToken).ConfigureAwait(false);
    }

    public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
        string instruction,
        CancellationToken cancellationToken = default)
    {
        var turn = DysonSubagentReportPrompt.CreateTurn(instruction);
        SeedDemoTools(turn);
        return PromptWithTurnAsync(turn, turn.Instruction ?? instruction, cancellationToken);
    }

    public override async Task<VoidResult<string>> PromptShellExitedAsync(
        DysonAgentInterrupt interrupt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(interrupt);

        var workDir = interrupt.WorkDirectoryId ?? _workDirectoryId;
        var shellId = interrupt.LongRunningShellId
            ?? throw new ArgumentException("LongRunningShellId is required.", nameof(interrupt));
        var maxChars = interrupt.IncludeTailMaxChars > 0
            ? interrupt.IncludeTailMaxChars
            : DysonLongRunningShellExitedFlow.DefaultIncludeTailMaxChars;

        string? tailText = null;
        DysonLongRunningShellInfo info;
        if (DysonLongRunningShellRegistry.TryGet(workDir, shellId, out var shell) && shell is not null)
        {
            info = shell.ToInfo();
            var tailResult = await DysonLongRunningShellRegistry
                .ReadTailAsync(workDir, shellId, maxChars, sinceOffset: null, timeoutMs: 0, cancellationToken)
                .ConfigureAwait(false);
            if (!tailResult.IsError)
                tailText = tailResult.Value.Text;
        }
        else
        {
            info = new DysonLongRunningShellInfo
            {
                Id = shellId,
                WorkDirectoryId = workDir,
                ShellName = "Cmd",
                Command = "(unknown)",
                WorkingDirectory = "(unknown)",
                StartedUtc = DateTime.UtcNow,
                Status = DysonLongRunningShellStatus.Exited,
                ExitCode = interrupt.ExitCode,
            };
        }

        var turn = DysonLongRunningShellExitedFlow.CreateTurn(interrupt, info, tailText);
        SeedDemoTools(turn);
        return await PromptWithTurnAsync(turn, turn.Instruction ?? "Shell exited", cancellationToken)
            .ConfigureAwait(false);
    }

    private static void SeedDemoTools(DysonAgentTurn turn)
    {
        turn.ToolCalls.Add(new DysonToolCall
        {
            CallId = "",
            ToolName = "read_file",
            Stage = 0,
            ArgumentsJson = """{"path":"README.md"}""",
        });
        turn.ToolCalls.Add(new DysonToolCall
        {
            CallId = "",
            ToolName = "grep",
            Stage = 0,
            ArgumentsJson = """{"pattern":"Dyson","path":"."}""",
        });
        turn.ToolCalls.Add(new DysonToolCall
        {
            CallId = "",
            ToolName = "list_dir",
            Stage = 1,
            ArgumentsJson = """{"path":"src"}""",
        });
    }

    private async Task<VoidResult<string>> PromptWithTurnAsync(
        DysonAgentTurn turn,
        string promptForReply,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);

        // Same as OpenAiCompatibleAgentSession: a host-run child turn gets a linked run CTS so
        // inject sees it as busy and StopSubagent cancels it.
        CancellationTokenSource? hostRunCts = null;
        if (Parent is not null && !HasActiveBackgroundRun)
        {
            hostRunCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            AttachBackgroundRun(hostRunCts);
            cancellationToken = hostRunCts.Token;
        }

        try
        {
            return await PromptWithTurnCoreAsync(turn, promptForReply, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (hostRunCts is not null)
            {
                DetachBackgroundRun(hostRunCts);
                hostRunCts.Dispose();
            }
        }
    }

    private async Task<VoidResult<string>> PromptWithTurnCoreAsync(
        DysonAgentTurn turn,
        string promptForReply,
        CancellationToken cancellationToken)
    {
        ApplyUiTheme(Config.UiTheme);

        await OptimizeContextIfEnabledAsync(cancellationToken).ConfigureAwait(false);

        AppendLog($"prompt: {Truncate(turn.Instruction ?? turn.Kind.ToString(), 120)}");
        var wasTerminal = IsTerminal;
        AddTurn(turn);
        using var inFlightPrompt = BeginInFlightPrompt(turn);
        if (wasTerminal && !IsTerminal)
            await PersistReopenAsync("new in-flight prompt").ConfigureAwait(false);

        try
        {
            var staged = await DysonToolCallScheduler.RunStagedAsync(
                turn,
                ExecuteMockToolAsync,
                cancellationToken).ConfigureAwait(false);

            if (staged.IsError)
                return staged;

            if (turn.ResponseLog.Any(r => r.EndsCurrentTurn && !r.IsError))
            {
                var ending = turn.ResponseLog.Last(r => r.EndsCurrentTurn && !r.IsError);
                // Demo path has no same-round model Content; soft-close uses tool-specific harness notes.
                var endNote = ending.ToolName switch
                {
                    "StartNewTurn" =>
                        "# Starting new turn\n\n" +
                        "StartNewTurn was called; this turn ends. A Normal turn with the provided instructions will run next.",
                    "ExpandThoughtProcess" =>
                        "# Expanding thought process\n\n" +
                        "ExpandThoughtProcess was called; this turn ends. A reformulation turn will run next.",
                    "ResumeCurrentTask" =>
                        "# Resuming task\n\n" +
                        "ResumeCurrentTask was called; this turn ends. A continuation turn with the provided instructions will run next.",
                    _ =>
                        "# Turn ended\n\n" +
                        "An end-turn tool was called; this turn ends.",
                };
                var parsedEnd = DysonAgentTurn.TryParseAgentTitle(endNote);
                if (parsedEnd.IsSuccess)
                {
                    turn.AgentTitle = parsedEnd.Value.Title;
                    turn.AssistantText = parsedEnd.Value.Body;
                }
                else
                {
                    turn.AssistantText = endNote;
                }

                turn.FinishStreaming();
                AppendLog($"turn complete (ends current turn): {turn.AgentTitle ?? turn.Id.ToString("N")[..8]}");
                return VoidResult<string>.Success;
            }

            var reply = turn.Kind == DysonAgentTurnKind.BeginBuildPlan
                ? $"""
                    # Begin build plan

                    Processed BeginBuildPlan for `{turn.PlanRelativePath}`.

                    ## Recap
                    Demo recap of the published plan (provider: {DescribeProvider()}).

                    ## Agent actions
                    1. Read `{turn.PlanRelativePath}` and confirm scope.
                    2. Spawn Drone(s) for implementation slices.
                    3. Verify outcomes before claiming done.

                    Tools completed: {turn.TrackedToolCalls.Count}.
                    """
                : $"# Demo turn\n\nProcessed: {Truncate(promptForReply, 200)}\n\n" +
                  $"Tools completed: {turn.TrackedToolCalls.Count} " +
                  $"(provider: {DescribeProvider()}).";

            foreach (var chunk in ChunkForStreaming(reply, chunkSize: 12))
            {
                turn.AppendStreamingDelta(chunk);
                await Task.Delay(25, cancellationToken).ConfigureAwait(false);
            }

            // Title parse only at finalize — preview stays raw until FinishStreaming.
            var parsed = DysonAgentTurn.TryParseAgentTitle(reply);
            if (parsed.IsSuccess)
            {
                turn.AgentTitle = parsed.Value.Title;
                turn.AssistantText = parsed.Value.Body;
            }
            else
            {
                turn.AssistantText = reply;
            }

            turn.FinishStreaming();

            AppendLog($"turn complete: {turn.AgentTitle ?? turn.Id.ToString("N")[..8]}");
            return VoidResult<string>.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            turn.ClearStreamingPreview();
            turn.FinalizeIncompleteTools(
                OpenAiCacheFriendlyTranscriptBuilder.IncompleteToolResultContent);
            return new VoidResult<string>("Prompt was cancelled.");
        }
    }

    public override async Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
        CancellationToken cancellationToken = default)
    {
        var interrupt = await WaitForInterruptAsync(cancellationToken).ConfigureAwait(false);
        if (interrupt.IsError)
            return Result<DysonAgentSessionEvent, string>.AsError(interrupt.Error);

        return Result<DysonAgentSessionEvent, string>.AsValue(
            new DysonSubagentInterruptEvent
            {
                Interrupt = interrupt.Value,
            });
    }

    private string DescribeProvider() =>
        Provider is DemoDysonAgentProvider demo
            ? $"{demo.ProviderKind}/{demo.Slug}"
            : Provider.GetType().Name;

    private async Task<DysonToolCallResult> ExecuteMockToolAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (string.Equals(call.ToolName, "RenameSession", StringComparison.OrdinalIgnoreCase))
            return await ExecuteRenameSessionAsync(call, cancellationToken).ConfigureAwait(false);

        if (string.Equals(call.ToolName, "StartSubagent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.ToolName, "ListSubagents", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.ToolName, "WaitForSubagent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.ToolName, "InspectSubagentLog", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.ToolName, "StopSubagent", StringComparison.OrdinalIgnoreCase)
            || string.Equals(call.ToolName, "SubmitSubagentReport", StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteSubagentToolAsync(call, cancellationToken).ConfigureAwait(false);
        }

        var delayMs = 180 + (Math.Abs(call.ToolName.GetHashCode(StringComparison.Ordinal)) % 220);
        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);

        return new DysonToolCallResult
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = false,
            Content = $"[demo] {call.ToolName} ok — args={Truncate(call.ArgumentsJson, 80)}",
        };
    }

    private async Task<DysonToolCallResult> ExecuteSubagentToolAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = doc.RootElement;

            if (string.Equals(call.ToolName, "StartSubagent", StringComparison.OrdinalIgnoreCase))
            {
                if (!root.TryGetProperty("agentMode", out var modeProp)
                    || string.IsNullOrWhiteSpace(modeProp.GetString()))
                {
                    return ToolError(call, "StartSubagent: agentMode is required.");
                }

                if (!root.TryGetProperty("task", out var taskProp)
                    || string.IsNullOrWhiteSpace(taskProp.GetString()))
                {
                    return ToolError(call, "StartSubagent: task is required.");
                }

                var context = root.TryGetProperty("context", out var ctxProp)
                    ? ctxProp.GetString()
                    : null;
                var modelSlug = root.TryGetProperty("modelSlug", out var slugProp)
                    && slugProp.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(slugProp.GetString())
                    ? slugProp.GetString()
                    : null;
                var reasoningEffort = root.TryGetProperty("reasoningEffort", out var effortProp)
                    && effortProp.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(effortProp.GetString())
                    ? effortProp.GetString()
                    : null;
                var todos = DysonWorkspaceToolExecutor.TryParseTodoSeedItems(root, "todos");
                if (todos.IsError)
                    return ToolError(call, todos.Error);
                var contextFiles = DysonWorkspaceToolExecutor.TryParseOptionalStringArray(root, "contextFiles");
                if (contextFiles.IsError)
                    return ToolError(call, contextFiles.Error);

                var started = await CreateChildAsync(
                        modeProp.GetString()!,
                        taskProp.GetString()!,
                        context,
                        todos.Value,
                        modelSlug,
                        reasoningEffort,
                        contextFiles.Value,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (started.IsError)
                    return ToolError(call, started.Error);

                var r = started.Value;
                return ToolOk(call, JsonSerializer.Serialize(new
                {
                    subagentId = r.SubagentId,
                    persistenceId = r.PersistenceId,
                    agentMode = r.AgentMode,
                    title = r.Title,
                    modelSlug = r.ModelSlug,
                    modelLabel = r.ModelLabel,
                }));
            }

            if (string.Equals(call.ToolName, "ListSubagents", StringComparison.OrdinalIgnoreCase))
                return ToolOk(call, await FormatListSubagentsJsonAsync(cancellationToken).ConfigureAwait(false));

            if (string.Equals(call.ToolName, "WaitForSubagent", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadSubagentId(root, out var waitId))
                    return ToolError(call, "WaitForSubagent: subagentId (≥ 1) is required.");

                int? timeoutMs = null;
                if (root.TryGetProperty("timeoutMs", out var tProp) && tProp.TryGetInt32(out var tVal))
                    timeoutMs = tVal;

                var waited = await WaitForSubagentAsync(waitId, timeoutMs, cancellationToken)
                    .ConfigureAwait(false);
                return waited.IsError ? ToolError(call, waited.Error) : ToolOk(call, waited.Value);
            }

            if (string.Equals(call.ToolName, "InspectSubagentLog", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadSubagentId(root, out var inspectId))
                    return ToolError(call, "InspectSubagentLog: subagentId (≥ 1) is required.");

                int? maxLines = null;
                if (root.TryGetProperty("maxLines", out var mProp) && mProp.TryGetInt32(out var mVal))
                    maxLines = mVal;

                var inspected = InspectSubagentLog(inspectId, maxLines);
                return inspected.IsError ? ToolError(call, inspected.Error) : ToolOk(call, inspected.Value);
            }

            if (string.Equals(call.ToolName, "StopSubagent", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadSubagentId(root, out var stopId))
                    return ToolError(call, "StopSubagent: subagentId (≥ 1) is required.");

                var reason = root.TryGetProperty("reason", out var reasonProp)
                    ? reasonProp.GetString()
                    : null;
                var recursive = !root.TryGetProperty("recursive", out var recursiveProp)
                    || recursiveProp.ValueKind != JsonValueKind.False;
                if (!TryGetSubagent(stopId, out var child))
                    return ToolError(call, $"Unknown subagentId {stopId}.");

                var stopped = await StopSubagentAsync(stopId, reason, recursive, cancellationToken)
                    .ConfigureAwait(false);
                if (stopped.IsError)
                    return ToolError(call, stopped.Error);

                await PersistChildStatusAsync(child, child.Status, reason, cancellationToken)
                    .ConfigureAwait(false);
                return ToolOk(call, stopped.Value);
            }

            // SubmitSubagentReport
            if (!root.TryGetProperty("summary", out var summaryProp)
                || string.IsNullOrWhiteSpace(summaryProp.GetString()))
            {
                return ToolError(call, "SubmitSubagentReport: summary is required.");
            }

            var failed = false;
            if (root.TryGetProperty("status", out var statusProp)
                && statusProp.ValueKind == JsonValueKind.String)
            {
                var status = statusProp.GetString();
                if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                    failed = true;
                else if (!string.IsNullOrWhiteSpace(status)
                         && !string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    return ToolError(call, "SubmitSubagentReport: status must be 'completed' or 'failed'.");
                }
            }

            var summary = summaryProp.GetString()!;
            var submitted = await SubmitSubagentReportAsync(
                    summary,
                    failed,
                    cancellationToken)
                .ConfigureAwait(false);
            if (submitted.IsError)
                return ToolError(call, submitted.Error);

            await PersistChildStatusAsync(this, Status, summary, cancellationToken).ConfigureAwait(false);
            return ToolOk(call, submitted.Value, endsCurrentTurn: true);
        }
        catch (JsonException)
        {
            return ToolError(call, $"{call.ToolName}: invalid JSON arguments.");
        }
    }

    private async Task PersistChildStatusAsync(
        DysonAgentSession session,
        DysonSessionStatus status,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (_store is null || session.PersistenceId == Guid.Empty)
            return;

        await _store.UpdateSessionMetaAsync(
            new DysonSessionMetaUpdate
            {
                SessionId = session.PersistenceId,
                Status = status,
            },
            cancellationToken).ConfigureAwait(false);

        var statusLog = DysonSessionLogPayload.CreateEntry(
            session.PersistenceId,
            DysonSessionLogKind.SessionStatusChanged,
            new DysonSessionLogSessionStatusChanged(status, reason));

        await _store.AppendLogAsync(statusLog, cancellationToken).ConfigureAwait(false);
    }

    private static bool TryReadSubagentId(JsonElement root, out int subagentId)
    {
        subagentId = 0;
        if (!root.TryGetProperty("subagentId", out var prop))
            return false;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var n) && n >= 1)
        {
            subagentId = n;
            return true;
        }

        return false;
    }

    private static DysonToolCallResult ToolOk(
        DysonToolCall call,
        string content,
        bool endsCurrentTurn = false) =>
        new()
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = false,
            Content = content,
            EndsCurrentTurn = endsCurrentTurn,
        };

    private static DysonToolCallResult ToolError(DysonToolCall call, string content) =>
        new()
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = true,
            Content = content,
        };

    private async Task<DysonToolCallResult> ExecuteRenameSessionAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string? title = null;
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.TryGetProperty("title", out var titleProp))
                title = titleProp.GetString();
        }
        catch (JsonException)
        {
            return new DysonToolCallResult
            {
                CallId = call.CallId,
                ToolName = call.ToolName,
                Stage = call.Stage,
                IsError = true,
                Content = "RenameSession: invalid JSON arguments.",
            };
        }

        var rename = await RenameAsync(title ?? "", cancellationToken).ConfigureAwait(false);
        if (rename.IsError)
        {
            return new DysonToolCallResult
            {
                CallId = call.CallId,
                ToolName = call.ToolName,
                Stage = call.Stage,
                IsError = true,
                Content = rename.Error,
            };
        }

        if (_store is not null && PersistenceId != Guid.Empty)
        {
            var persist = await _store.UpdateSessionMetaAsync(
                new DysonSessionMetaUpdate
                {
                    SessionId = PersistenceId,
                    Title = DisplayTitle,
                },
                cancellationToken).ConfigureAwait(false);

            if (persist.IsError)
            {
                return new DysonToolCallResult
                {
                    CallId = call.CallId,
                    ToolName = call.ToolName,
                    Stage = call.Stage,
                    IsError = true,
                    Content = persist.Error,
                };
            }

            var renamedLog = DysonSessionLogPayload.CreateEntry(
                PersistenceId,
                DysonSessionLogKind.SessionRenamed,
                new DysonSessionLogSessionRenamed(DisplayTitle!));

            await _store.AppendLogAsync(renamedLog, cancellationToken).ConfigureAwait(false);
        }

        return new DysonToolCallResult
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = false,
            Content = $"Renamed session to \"{DisplayTitle}\".",
        };
    }

    private static string Truncate(string value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
            return value;
        return value[..max] + "…";
    }

    private static IEnumerable<string> ChunkForStreaming(string text, int chunkSize)
    {
        if (string.IsNullOrEmpty(text))
            yield break;

        for (var i = 0; i < text.Length; i += chunkSize)
        {
            var len = Math.Min(chunkSize, text.Length - i);
            yield return text.Substring(i, len);
        }
    }
}
