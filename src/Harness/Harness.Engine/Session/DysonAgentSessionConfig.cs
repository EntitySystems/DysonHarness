namespace DysonHarness;

public class DysonAgentSessionConfig
{
    /// <summary>
    /// Local custom agent system prompts keyed by mode string.
    /// Used when agentMode is not a built-in mode name.
    /// </summary>
    public Dictionary<string, string> CustomAgents { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Resolved enabled plugin assets for this session. The host supplies this immutable snapshot
    /// when creating or restoring a session; consumers must not use process-wide plugin state.
    /// </summary>
    public DysonPluginContributionSet PluginContributions { get; init; } = new();

    /// <summary>
    /// Current presentation snapshot (light/dark + accent). The host may replace it between turns.
    /// Children share the parent config instance.
    /// </summary>
    public DysonUiThemeSnapshot UiTheme { get; set; } = DysonUiThemeSnapshot.Default;

    /// <summary>
    /// FullAccess runs tools directly. AutoReview routes calls through the in-process MCP proxy.
    /// No allowlist either way.
    /// </summary>
    public DysonMcpAccessMode McpAccessMode { get; set; } = DysonMcpAccessMode.FullAccess;

    /// <summary>
    /// Enabled shells for ShellExecute / StartLongRunningShell (MCP enum = <see cref="DysonConfiguredShellSpec.Name"/>).
    /// Empty ⇒ those tools (and all long-running shell tools) are omitted. Hosts load from
    /// <see cref="IDysonConfiguredShellRepository"/>; tests set explicitly.
    /// </summary>
    public IReadOnlyList<DysonConfiguredShellSpec> AvailableShells { get; set; } = [];

    /// <summary>
    /// Optional Brave Search API key for FreeSearch / FreeSearchAdvanced.
    /// Falls back to env <c>BRAVE_API_KEY</c> when unset.
    /// </summary>
    public string? BraveApiKey { get; set; }

    /// <summary>
    /// Optional fallback chat provider used after the session provider exhausts inference
    /// retries (or on immediate 401/403). Null ⇒ disabled (fail the turn after retries).
    /// Unlike other role providers, null does <em>not</em> mean “use the session provider”.
    /// Hydrated only for OpenAI-compatible slugs.
    /// </summary>
    public DysonAgentProvider? FallbackChatProvider { get; set; }

    /// <summary>
    /// Optional provider for web-search/fetch result summarization.
    /// Null ⇒ use the session <see cref="DysonAgentSession.Provider"/>.
    /// </summary>
    public DysonAgentProvider? SummarizerProvider { get; set; }

    /// <summary>
    /// Optional provider for the UI /summarize turn summarizer worker.
    /// Null ⇒ use the session <see cref="DysonAgentSession.Provider"/>.
    /// </summary>
    public DysonAgentProvider? TurnSummarizerProvider { get; set; }

    /// <summary>
    /// Optional default provider for Explore subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Null ⇒ inherit the parent session provider.
    /// </summary>
    public DysonAgentProvider? ExploreDefaultProvider { get; set; }

    /// <summary>
    /// Optional default provider for Drone subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Null ⇒ inherit the parent session provider.
    /// </summary>
    public DysonAgentProvider? DroneDefaultProvider { get; set; }

    /// <summary>
    /// Optional default provider for Security Review subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Null ⇒ inherit the parent session provider.
    /// </summary>
    public DysonAgentProvider? SecurityReviewDefaultProvider { get; set; }

    /// <summary>
    /// Optional default provider for Bug Review subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Null ⇒ inherit the parent session provider.
    /// </summary>
    public DysonAgentProvider? BugReviewDefaultProvider { get; set; }

    /// <summary>
    /// Optional default provider for Meta Agent Drone subagents when <c>StartSubagent.modelSlug</c> is omitted.
    /// Null ⇒ inherit the parent session provider.
    /// </summary>
    public DysonAgentProvider? MetaAgentDroneDefaultProvider { get; set; }

    /// <summary>
    /// Optional default provider for the Voice Mode Meta Sidecar (Agent Behavior "Meta Sidecar").
    /// Null ⇒ the sidecar keeps the Meta session's provider.
    /// </summary>
    public DysonAgentProvider? VoiceSidecarDefaultProvider { get; set; }

    /// <summary>
    /// Host-owned settings port. When set, Agent Behavior subagent defaults are read live from the
    /// database on each child start (<see cref="TryGetSubagentDefaultWhenSlugOmittedAsync"/>) instead of
    /// the <c>*DefaultProvider</c> snapshot. Children share this config instance.
    /// </summary>
    public IDysonSubjectSettingsRepository? AppSettings { get; set; }

    /// <summary>
    /// Dedicated direct-OpenAI provider identity for image generation.
    /// Null means <c>GenerateImage</c> is unavailable; it never falls back to the session chat provider.
    /// </summary>
    public OpenAiCompatibleAgentProvider? ImageGenerationProvider { get; set; }

    /// <summary>
    /// Optional pinned S3-compatible image store (tests / hosts without <see cref="AppSettings"/>).
    /// Production hosts leave it null; image paths call <see cref="ResolveFileStorageAsync"/>, which reads
    /// the saved <c>file_storage_s3</c> setting at call time. Do not dispose from the session.
    /// </summary>
    public DysonS3FileStorage? FileStorage { get; set; }

    /// <summary>
    /// File storage for this tool call: pinned <see cref="FileStorage"/>, else the current saved setting via
    /// <see cref="DysonS3FileStorage.ResolveAsync"/>. Children share this config, so every session sees the
    /// same answer. Value null means not configured; an error carries the real read/parse failure.
    /// </summary>
    public async Task<Result<DysonS3FileStorage?, string>> ResolveFileStorageAsync(
        CancellationToken cancellationToken = default)
    {
        if (FileStorage is { } pinned)
            return Result<DysonS3FileStorage?, string>.AsValue(pinned);
        if (AppSettings is null)
            return Result<DysonS3FileStorage?, string>.AsValue(null);

        return await DysonS3FileStorage.ResolveAsync(AppSettings, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Settings default provider for Explore / Drone / Security Review / Bug Review / Meta Agent Drone;
    /// other modes ⇒ null (inherit).
    /// </summary>
    public DysonAgentProvider? TryGetSubagentDefaultProvider(string? agentMode)
    {
        if (string.IsNullOrWhiteSpace(agentMode))
            return null;

        if (string.Equals(agentMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
            return ExploreDefaultProvider;
        if (string.Equals(agentMode, DysonAgentModes.Drone, StringComparison.OrdinalIgnoreCase))
            return DroneDefaultProvider;
        if (string.Equals(agentMode, DysonAgentModes.SecurityReview, StringComparison.OrdinalIgnoreCase))
            return SecurityReviewDefaultProvider;
        if (string.Equals(agentMode, DysonAgentModes.BugReview, StringComparison.OrdinalIgnoreCase))
            return BugReviewDefaultProvider;
        if (string.Equals(agentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
            return MetaAgentDroneDefaultProvider;
        if (DysonSessionPolicy.IsVoiceSidecar(agentMode))
            return VoiceSidecarDefaultProvider;

        return null;
    }

    /// <summary>
    /// Resolve-order helper when spawning a child: explicit <paramref name="modelSlug"/> wins (returns null —
    /// caller looks up the slug); otherwise returns the settings default for that mode when configured;
    /// otherwise null (caller inherits the parent provider).
    /// </summary>
    public DysonAgentProvider? TryGetSubagentDefaultWhenSlugOmitted(string? modelSlug, string? agentMode)
    {
        if (!string.IsNullOrWhiteSpace(modelSlug))
            return null;

        return TryGetSubagentDefaultProvider(agentMode);
    }

    /// <summary>
    /// Same resolve order as <see cref="TryGetSubagentDefaultWhenSlugOmitted"/>, but when <see cref="AppSettings"/>
    /// and <paramref name="models"/> are set the role default is read from the database now (no snapshot fallback,
    /// so a cleared setting inherits). A failed read returns null (inherit).
    /// </summary>
    public async Task<DysonAgentProvider?> TryGetSubagentDefaultWhenSlugOmittedAsync(
        string? modelSlug,
        string? agentMode,
        IDysonModelRepository? models,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(modelSlug))
            return null;

        if (AppSettings is null || models is null || SubagentDefaultSettingKeys(agentMode) is not { } keys)
            return TryGetSubagentDefaultProvider(agentMode);

        var loaded = await OpenAiCompatibleAgentProvider
            .TryLoadFromSettingAsync(AppSettings, models, keys.SlugKey, keys.EffortKey, cancellationToken)
            .ConfigureAwait(false);
        return loaded.IsError ? null : loaded.Value;
    }

    private static (string SlugKey, string EffortKey)? SubagentDefaultSettingKeys(string? agentMode)
    {
        if (string.Equals(agentMode, DysonAgentModes.Explore, StringComparison.OrdinalIgnoreCase))
            return (DysonAppSettingKeys.ExploreModelSlugId, DysonAppSettingKeys.ExploreReasoningEffort);
        if (string.Equals(agentMode, DysonAgentModes.Drone, StringComparison.OrdinalIgnoreCase))
            return (DysonAppSettingKeys.DroneModelSlugId, DysonAppSettingKeys.DroneReasoningEffort);
        if (string.Equals(agentMode, DysonAgentModes.SecurityReview, StringComparison.OrdinalIgnoreCase))
            return (DysonAppSettingKeys.SecurityReviewModelSlugId, DysonAppSettingKeys.SecurityReviewReasoningEffort);
        if (string.Equals(agentMode, DysonAgentModes.BugReview, StringComparison.OrdinalIgnoreCase))
            return (DysonAppSettingKeys.BugReviewModelSlugId, DysonAppSettingKeys.BugReviewReasoningEffort);
        if (string.Equals(agentMode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
            return (DysonAppSettingKeys.MetaAgentDroneModelSlugId, DysonAppSettingKeys.MetaAgentDroneReasoningEffort);
        if (DysonSessionPolicy.IsVoiceSidecar(agentMode))
            return (DysonAppSettingKeys.MetaSidecarModelSlugId, DysonAppSettingKeys.MetaSidecarReasoningEffort);

        return null;
    }

    /// <summary>
    /// Optional process-wide browser control (Windows WebView2 host, macOS WKWebView host).
    /// Null ⇒ browser MCP tools are omitted from the catalog.
    /// </summary>
    public IDysonBrowserControl? BrowserControl { get; set; }

    /// <summary>
    /// Optional process-wide message bus. Plan mutations publish
    /// <see cref="DysonPlansChangedEvent"/> on <see cref="DysonBusScopes.WorkDirectory"/>.
    /// Null ⇒ publish is a silent no-op. Children share this config instance.
    /// </summary>
    public DysonMessageBus? Bus { get; set; }

    /// <summary>
    /// Optional Meta scratch file repository for the <c>*MetaScratchFile</c> tools.
    /// Null ⇒ those tools return "not available". Children share this config instance.
    /// </summary>
    public IDysonMetaScratchFileRepository? MetaScratchFiles { get; set; }

    /// <summary>
    /// Optional store for the subagent reports a root Meta Agent receives (newest 50 per session) and the
    /// <c>*SubagentReport</c> tools. Null ⇒ nothing is stored and those tools return "not available".
    /// Children share this config instance.
    /// </summary>
    public IDysonMetaSubagentReportRepository? MetaSubagentReports { get; set; }

    /// <summary>
    /// Optional voice sidecar memory repository for ReadMemory / EditMemory.
    /// Null ⇒ those tools return "not available". Children share this config instance.
    /// </summary>
    public IDysonVoiceSidecarMemoryRepository? VoiceSidecarMemory { get; set; }

    /// <summary>
    /// Optional pending-question index. Hosts insert a row when a Meta DisplayInfo question card is
    /// posted and delete it when answered. Null ⇒ no rows (tests, no DB). Children share this config instance.
    /// </summary>
    public IDysonPendingUserQuestionRepository? PendingUserQuestions { get; set; }

    /// <summary>
    /// Optional RequestSecureData store (root Meta session rows). Null ⇒ the secure-data tools return
    /// "not available". Children share this config instance.
    /// </summary>
    public IDysonSessionSecretRepository? SessionSecrets { get; set; }

    /// <summary>
    /// Optional Change Stream log. File tools append a row per write, keyed to the root session.
    /// Null ⇒ no rows (tests, no DB). Children share this config instance.
    /// </summary>
    public IDysonFileChangeRepository? FileChanges { get; set; }

    /// <summary>
    /// Optional workdir-scoped custom MCP host (<c>.dyson/mcp</c>).
    /// When set and <see cref="DysonCustomMcpHost.McpActive"/>, namespaced tools are merged into the catalog.
    /// </summary>
    public DysonCustomMcpHost? CustomMcpHost { get; set; }

    /// <summary>
    /// Optional managed plugin MCP host. Installation and enablement do not activate servers;
    /// the host exposes only checksum-bound explicitly granted tools.
    /// </summary>
    public DysonPluginMcpHost? PluginMcpHost { get; set; }

    /// <summary>Work-directory scope used to rebuild this session's effective plugin MCP catalog.</summary>
    public Guid? PluginMcpWorkDirectoryId { get; set; }

    /// <summary>
    /// Pre-resolved tool denylist for this session's current mode.
    /// Used when <see cref="ToolPolicy"/> is null (tests / hosts that resolve once).
    /// </summary>
    public IReadOnlySet<string>? DisabledTools { get; set; }

    /// <summary>
    /// Full policy document for re-resolve on mode switch and child spawn.
    /// When set, preferred over <see cref="DisabledTools"/> for catalog builds.
    /// </summary>
    public DysonToolPolicyDocument? ToolPolicy { get; set; }

    /// <summary>
    /// Root Meta Agent only, set by <see cref="DysonAgentSession.SetVoiceMode"/> while voice mode is on.
    /// Non-null adds SpeakToUser and the voice prompt block. Not persisted.
    /// </summary>
    public DysonVoiceMode? Voice { get; set; }

    /// <summary>
    /// Subject's work-directory focus (the work directory on screen).
    /// Set by the host on every session it builds. Not persisted.
    /// Null is the same as nobody owning the application for the work-directory tools.
    /// </summary>
    public DysonWorkDirectoryFocus? Focus { get; set; }

    /// <summary>
    /// Resolves the pipeline service of a work directory (ListPipelineRuns). Set by the host next to
    /// <see cref="Focus"/>. Not persisted. Null means "Pipelines are not available in this host".
    /// </summary>
    public Func<Guid, CancellationToken, Task<Result<DysonVersionControlService, string>>>? Pipelines { get; set; }
}
