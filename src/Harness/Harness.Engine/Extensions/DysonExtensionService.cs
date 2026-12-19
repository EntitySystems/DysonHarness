using System.Text.Json;
using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>Scoped repositories passed per call (the singleton service cannot hold them).</summary>
public sealed record DysonExtensionStores(
    IDysonSubjectSettingsRepository Settings,
    IDysonWorkDirectoryRepository WorkDirectories,
    IDysonWorkDirectoryConfigurationRepository WorkDirectoryConfigs);

/// <summary>In-memory snapshot of one extension for the settings page.</summary>
public sealed record DysonExtensionView(
    DysonExtensionInfo Info,
    DysonExtensionInstallState InstallState,
    bool Installing,
    DysonExtensionInstallProgress? InstallProgress,
    string? InstallError,
    bool Enabled,
    JsonObject Settings,
    IReadOnlyList<DysonExtensionSettingDescriptor> Descriptors,
    int EnabledWorkdirCount,
    int RunningWorkdirCount,
    int ToolCount,
    DysonExtensionRuntimeStatus Runtime,
    string? Error);

/// <summary>One work directory row of the extension's work-directory table.</summary>
public sealed record DysonExtensionWorkdirRow(
    Guid WorkDirectoryId,
    string Name,
    string AbsolutePath,
    bool PathExists,
    bool McpActive,
    bool Enabled,
    DysonCustomMcpIncludeMode IncludeMode,
    DysonCustomMcpServerConnectionState? State,
    int ToolCount,
    int AttachedSessions,
    string? LastError,
    DysonExtensionTrackState? TrackState,
    string? TrackMessage);

public sealed record DysonExtensionWorkdirChange(Guid WorkDirectoryId, bool Enabled, DysonCustomMcpIncludeMode IncludeMode);

/// <summary>A pending change that alters a session's tool list (<see cref="DysonExtensionService.DescribeImpact"/>).</summary>
public sealed record DysonExtensionImpactRow(
    Guid WorkDirectoryId, string Name, int AttachedSessions, bool Enabling, bool Disabling, bool IncludeModeChanged,
    DysonCustomMcpIncludeMode NewIncludeMode);

/// <summary>
/// <see cref="AffectedSessions"/> counts open sessions whose tool list changes; <see cref="AnyEnabling"/> drives the
/// "starts now and indexes" line; <see cref="AnyDiscover"/> drives the "Discover keeps tools hidden" line.
/// </summary>
public sealed record DysonExtensionImpact(
    int AffectedSessions, IReadOnlyList<DysonExtensionImpactRow> Rows, bool AnyEnabling, bool AnyDiscover);

/// <summary>
/// Engine singleton (Local mode only) that owns extension persistence, locking and the install job
/// (plan 558 §4). Every async method hops to the thread pool; <see cref="GetExtensions"/> is in-memory.
/// </summary>
public sealed class DysonExtensionService : IAsyncDisposable
{
    private static readonly TimeSpan DisposeCap = TimeSpan.FromSeconds(5);

    private readonly DysonRuntimeExtensionMcpPipeline _pipeline;
    private readonly Dictionary<string, Entry> _entries;
    private readonly CancellationTokenSource _life = new();

    private sealed class Entry(IDysonExtension extension)
    {
        public IDysonExtension Extension { get; } = extension;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DysonExtensionInstallState InstallState { get; set; } = DysonExtensionInstallState.NotInstalled;
        public CancellationTokenSource? InstallCts { get; set; }
        public Task? InstallJob { get; set; }
        /// <summary>True from StartInstall until just before the job's final Changed (the Task is still running then).</summary>
        public bool Installing { get; set; }
        public DysonExtensionInstallProgress? Progress { get; set; }
        public string? InstallError { get; set; }
        public bool Enabled { get; set; }
        public JsonObject Settings { get; set; } = new();
        public string? Error { get; set; }
    }

    public DysonExtensionService(IEnumerable<IDysonExtension> extensions, DysonRuntimeExtensionMcpPipeline pipeline)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var extension in extensions)
        {
            var entry = new Entry(extension);
            var defaults = extension.ValidateSettings(null);
            entry.Settings = defaults.IsSuccess ? defaults.Value : new JsonObject();
            _entries.Add(extension.Id, entry);
            extension.Changed += RaiseChanged;
        }

        _pipeline.Changed += RaiseChanged;
    }

    /// <summary>Raised on install progress, state, enablement and pipeline/daemon changes, on any thread.</summary>
    public event Action? Changed;

    public IReadOnlyList<DysonExtensionView> GetExtensions()
    {
        var views = new List<DysonExtensionView>(_entries.Count);
        foreach (var (id, e) in _entries)
        {
            var statuses = _pipeline.GetStatuses(id);
            lock (e)
            {
                views.Add(new DysonExtensionView(
                    e.Extension.GetInfo(),
                    e.InstallState,
                    e.Installing,
                    e.Progress,
                    e.InstallError,
                    e.Enabled,
                    (JsonObject)e.Settings.DeepClone(),
                    e.Extension.GetSettingDescriptors(),
                    _pipeline.GetEnabledWorkdirs(id).Count,
                    statuses.Where(s => s.State == DysonCustomMcpServerConnectionState.Connected)
                        .Select(s => s.WorkDirectoryId).Distinct().Count(),
                    statuses.Where(s => s.State == DysonCustomMcpServerConnectionState.Connected).Sum(s => s.ToolCount),
                    e.Extension.GetRuntimeStatus(),
                    e.Error));
            }
        }

        return views;
    }

    /// <summary>
    /// App init (plan 558 §7): probe installs; for installed + enabled extensions apply stored settings
    /// (corrupt → defaults plus a surfaced error) and record enabled work directories with <c>startNow: false</c>.
    /// No process starts here. Errors surface on <see cref="DysonExtensionView.Error"/>; they never throw.
    /// </summary>
    public Task InitializeAsync(DysonExtensionStores stores, CancellationToken ct) => Task.Run(async () =>
    {
        foreach (var (id, e) in _entries)
        {
            var errors = new List<string>();
            var state = await e.Extension.GetInstallStateAsync(ct).ConfigureAwait(false);
            var (settings, settingsError) = await LoadSettingsAsync(e.Extension, stores, ct).ConfigureAwait(false);
            if (settingsError is not null)
                errors.Add(settingsError);
            var enabledSetting = await stores.Settings.GetSettingAsync(DysonAppSettingKeys.ExtensionEnabled(id), ct)
                .ConfigureAwait(false);
            var enabled = enabledSetting.IsSuccess && string.Equals(enabledSetting.Value, "true", StringComparison.Ordinal);
            lock (e)
            {
                e.InstallState = state;
                e.Settings = settings;
                e.Enabled = enabled;
            }

            if (state.Installed && enabled)
                errors.AddRange(await ActivateAsync(e, stores, startNow: false, ct).ConfigureAwait(false));

            lock (e)
                e.Error = errors.Count == 0 ? null : string.Join(" ", errors);
        }

        RaiseChanged();
    }, CancellationToken.None);

    /// <summary>Starts the install job (owned by the service; survives page navigation). Progress via <see cref="Changed"/>.</summary>
    public VoidResult<string> StartInstall(string id)
    {
        if (!_entries.TryGetValue(id, out var e))
            return VoidResult<string>.AsError($"Unknown extension '{id}'.");
        var info = e.Extension.GetInfo();
        if (info.Support == DysonExtensionPlatformSupport.Unsupported)
            return VoidResult<string>.AsError(info.SupportNote ?? $"{info.DisplayName} is not available on this platform.");
        if (_life.IsCancellationRequested)
            return VoidResult<string>.AsError("Dyson is shutting down.");

        lock (e)
        {
            if (e.Installing || e.InstallJob is { IsCompleted: false })
                return VoidResult<string>.AsError($"{info.DisplayName} is already installing.");
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
            e.InstallCts = cts;
            e.Installing = true;
            e.InstallError = null;
            e.Progress = new DysonExtensionInstallProgress(DysonExtensionInstallStep.Preparing, null);
            e.InstallJob = Task.Run(() => RunInstallAsync(e, cts), CancellationToken.None);
        }

        RaiseChanged();
        return VoidResult<string>.Success;
    }

    public void CancelInstall(string id)
    {
        if (!_entries.TryGetValue(id, out var e))
            return;
        lock (e)
        {
            try
            {
                e.InstallCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // job already finished
            }
        }
    }

    private async Task RunInstallAsync(Entry e, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        string? error = null;
        try
        {
            // Any throw (install state probe, RequestRestart) still reaches the finally, so Installing never sticks.
            await e.Gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var progress = new DysonInlineProgress<DysonExtensionInstallProgress>(p =>
                {
                    lock (e)
                        e.Progress = p;
                    RaiseChanged();
                });
                var result = await e.Extension.InstallAsync(progress, ct).ConfigureAwait(false);
                if (result.IsError)
                    error = result.Error;
                var state = await e.Extension.GetInstallStateAsync(CancellationToken.None).ConfigureAwait(false);
                lock (e)
                    e.InstallState = state;

                if (result.IsSuccess)
                {
                    // An update swapped the binary: reconnect running proxies (PrepareAsync restarts the daemon).
                    foreach (var wd in _pipeline.GetEnabledWorkdirs(e.Extension.Id))
                        _pipeline.RequestRestart(e.Extension.Id, wd.WorkDirectoryId);
                }
            }
            finally
            {
                e.Gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            error = DysonVerifiedDownload.CancelledMessage;
        }
        catch (Exception ex)
        {
            error = $"Install failed: {ex.Message}";
        }
        finally
        {
            lock (e)
            {
                e.InstallError = error;
                e.Progress = null;
                e.InstallCts = null;
                e.Installing = false;
            }

            cts.Dispose();
            RaiseChanged();
        }
    }

    /// <summary>
    /// Unregisters the MCP servers, stops processes and deletes the binary and private state. Settings and
    /// work-directory choices stay in the DB (D3); the global enabled flag is cleared so a reinstall starts off.
    /// </summary>
    public Task<VoidResult<string>> UninstallAsync(string id, DysonExtensionStores stores, CancellationToken ct) =>
        WithGateAsync(id, ct, async e =>
        {
            var result = await e.Extension.UninstallAsync(ct).ConfigureAwait(false);
            var state = await e.Extension.GetInstallStateAsync(CancellationToken.None).ConfigureAwait(false);
            var cleared = await stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled(id), null, ct)
                .ConfigureAwait(false);
            lock (e)
            {
                e.InstallState = state;
                e.Enabled = false;
                e.Error = result.IsError ? result.Error : null;
            }

            return result.IsError ? result : cleared;
        });

    /// <summary>
    /// Enable: apply stored settings, register, and start every enabled work directory now (user action).
    /// Disable: unregister the MCP servers (proxies exit) and stop background processes. Keeps the binary (D3).
    /// </summary>
    public Task<VoidResult<string>> SetEnabledAsync(string id, bool enabled, DysonExtensionStores stores, CancellationToken ct) =>
        WithGateAsync(id, ct, async e =>
        {
            if (enabled)
            {
                var state = await e.Extension.GetInstallStateAsync(ct).ConfigureAwait(false);
                lock (e)
                    e.InstallState = state;
                if (!state.Installed)
                    return VoidResult<string>.AsError($"Install {e.Extension.GetInfo().DisplayName} first.");
            }

            var saved = await stores.Settings.SetSettingAsync(
                    DysonAppSettingKeys.ExtensionEnabled(id), enabled ? "true" : null, ct)
                .ConfigureAwait(false);
            if (saved.IsError)
                return saved;
            lock (e)
                e.Enabled = enabled;

            if (!enabled)
            {
                await _pipeline.UnregisterMcpAsync(id).ConfigureAwait(false);
                await e.Extension.StopAsync(ct).ConfigureAwait(false);
                lock (e)
                    e.Error = null;
                return VoidResult<string>.Success;
            }

            var errors = await ActivateAsync(e, stores, startNow: true, ct).ConfigureAwait(false);
            lock (e)
                e.Error = errors.Count == 0 ? null : string.Join(" ", errors);
            return errors.Count == 0 ? VoidResult<string>.Success : VoidResult<string>.AsError(string.Join(" ", errors));
        });

    /// <summary>
    /// Validates first; when enabled, <see cref="IDysonExtension.Configure"/> applies live before anything is persisted.
    /// A rejected value leaves both the stored and the live settings unchanged.
    /// </summary>
    public Task<VoidResult<string>> SaveSettingsAsync(string id, JsonObject settings, DysonExtensionStores stores, CancellationToken ct) =>
        WithGateAsync(id, ct, async e =>
        {
            var validated = e.Extension.ValidateSettings(settings);
            if (validated.IsError)
                return VoidResult<string>.AsError(validated.Error);

            JsonObject previous;
            bool live;
            lock (e)
            {
                previous = e.Settings;
                live = e.Enabled && e.InstallState.Installed;
            }

            if (live)
            {
                var configured = e.Extension.Configure(validated.Value);
                if (configured.IsError)
                    return configured;
            }

            var saved = await stores.Settings.SetSettingAsync(
                    DysonAppSettingKeys.ExtensionSettings(id), validated.Value.ToJsonString(), ct)
                .ConfigureAwait(false);
            if (saved.IsError)
            {
                if (live)
                    e.Extension.Configure(previous);
                return saved;
            }

            lock (e)
                e.Settings = validated.Value;
            return VoidResult<string>.Success;
        });

    /// <summary>Every work directory of the subject, last opened first, with stored choices and live status.</summary>
    public Task<Result<IReadOnlyList<DysonExtensionWorkdirRow>, string>> ListWorkdirsAsync(
        string id, DysonExtensionStores stores, CancellationToken ct) => Task.Run(async () =>
    {
        if (!_entries.TryGetValue(id, out var e))
            return Result<IReadOnlyList<DysonExtensionWorkdirRow>, string>.AsError($"Unknown extension '{id}'.");

        var list = await stores.WorkDirectories.ListAsync(ct).ConfigureAwait(false);
        if (list.IsError)
            return Result<IReadOnlyList<DysonExtensionWorkdirRow>, string>.AsError(list.Error);

        var statuses = _pipeline.GetStatuses(id);
        var runtime = e.Extension.GetRuntimeStatus();
        var rows = new List<DysonExtensionWorkdirRow>();
        foreach (var wd in list.Value.OrderByDescending(w => w.LastOpenedUtc))
        {
            var config = await stores.WorkDirectoryConfigs.GetAsync(wd.Id, ct).ConfigureAwait(false);
            var doc = config.IsSuccess ? config.Value : null;
            var (enabled, mode) = DysonExtensionWorkdirConfig.TryGet(doc, id);
            var status = statuses.FirstOrDefault(s => s.WorkDirectoryId == wd.Id);
            runtime.Workdirs.TryGetValue(wd.Id, out var track);
            rows.Add(new DysonExtensionWorkdirRow(
                wd.Id,
                wd.Name,
                wd.AbsolutePath,
                Directory.Exists(wd.AbsolutePath),
                DysonWorkDirectoryConfig.TryGetMcpActive(doc),
                enabled,
                mode,
                status?.State,
                status?.ToolCount ?? 0,
                _pipeline.GetAttachedSessionCount(wd.Id),
                status?.LastError ?? (config.IsError ? config.Error : null),
                track?.State,
                track?.Message));
        }

        return Result<IReadOnlyList<DysonExtensionWorkdirRow>, string>.AsValue(rows);
    }, CancellationToken.None);

    /// <summary>
    /// Persists each change, then enables/disables it live when the extension is installed and enabled.
    /// Successful rows stay applied; one aggregated error names every failed row.
    /// </summary>
    public Task<VoidResult<string>> ApplyWorkdirChangesAsync(
        string id, IReadOnlyList<DysonExtensionWorkdirChange> changes, DysonExtensionStores stores, CancellationToken ct) =>
        WithGateAsync(id, ct, async e =>
        {
            bool live;
            lock (e)
                live = e.Enabled && e.InstallState.Installed;

            // Stored enablement (live or not) minus this batch's disables: the same-folder-name rule (security H1-b).
            var enabledRoots = await StoredEnabledRootsAsync(id, stores, ct).ConfigureAwait(false);
            foreach (var change in changes.Where(c => !c.Enabled))
                enabledRoots.Remove(change.WorkDirectoryId);

            var failures = new List<string>();
            foreach (var change in changes)
            {
                var wd = await stores.WorkDirectories.GetAsync(change.WorkDirectoryId, ct).ConfigureAwait(false);
                if (wd.IsError)
                {
                    failures.Add($"{change.WorkDirectoryId}: {wd.Error}");
                    continue;
                }

                var name = wd.Value.Name;
                var root = wd.Value.AbsolutePath;
                if (change.Enabled && !Directory.Exists(root))
                {
                    failures.Add($"{name}: folder not found ({root}).");
                    continue;
                }

                if (change.Enabled
                    && DysonExtensionToolCallGuard.FindNameConflict(
                        change.WorkDirectoryId, root, enabledRoots.Select(p => (p.Key, p.Value))) is { } conflict)
                {
                    failures.Add($"{name}: {conflict}");
                    continue;
                }

                var config = await stores.WorkDirectoryConfigs.GetAsync(change.WorkDirectoryId, ct).ConfigureAwait(false);
                if (config.IsError)
                {
                    failures.Add($"{name}: {config.Error}");
                    continue;
                }

                var (wasEnabled, _) = DysonExtensionWorkdirConfig.TryGet(config.Value, id);
                var updated = DysonExtensionWorkdirConfig.With(config.Value, id, change.Enabled, change.IncludeMode);
                var saved = await stores.WorkDirectoryConfigs.UpsertAsync(change.WorkDirectoryId, updated, ct)
                    .ConfigureAwait(false);
                if (saved.IsError)
                {
                    failures.Add($"{name}: {saved.Error}");
                    continue;
                }

                if (change.Enabled)
                    enabledRoots[change.WorkDirectoryId] = root;

                if (!live)
                    continue;

                VoidResult<string> applied;
                if (change.Enabled)
                {
                    applied = await e.Extension.EnableForWorkdirAsync(
                            new DysonExtensionWorkdir(change.WorkDirectoryId, root,
                                DysonWorkDirectoryConfig.TryGetMcpActive(updated), change.IncludeMode),
                            startNow: true, ct)
                        .ConfigureAwait(false);
                }
                else
                {
                    applied = wasEnabled
                        ? await e.Extension.DisableForWorkdirAsync(change.WorkDirectoryId, ct).ConfigureAwait(false)
                        : VoidResult<string>.Success;
                }

                if (applied.IsError)
                    failures.Add($"{name}: {applied.Error}");
            }

            return failures.Count == 0
                ? VoidResult<string>.Success
                : VoidResult<string>.AsError(
                    $"{failures.Count} of {changes.Count} work director{(changes.Count == 1 ? "y" : "ies")} failed: {string.Join(" ", failures)}");
        });

    /// <summary>Work directories whose stored config enables <paramref name="id"/> (id → root); unreadable rows are skipped.</summary>
    private static async Task<Dictionary<Guid, string>> StoredEnabledRootsAsync(
        string id, DysonExtensionStores stores, CancellationToken ct)
    {
        var roots = new Dictionary<Guid, string>();
        var list = await stores.WorkDirectories.ListAsync(ct).ConfigureAwait(false);
        if (list.IsError)
            return roots;
        foreach (var wd in list.Value)
        {
            var config = await stores.WorkDirectoryConfigs.GetAsync(wd.Id, ct).ConfigureAwait(false);
            if (config.IsSuccess && DysonExtensionWorkdirConfig.TryGet(config.Value, id).Enabled)
                roots[wd.Id] = wd.AbsolutePath;
        }

        return roots;
    }

    /// <summary>
    /// Pure: which pending changes alter the tool list of open sessions (enable, disable, or Include↔Discover on
    /// an enabled row), from the rows <see cref="ListWorkdirsAsync"/> returned.
    /// </summary>
    public static DysonExtensionImpact DescribeImpact(
        IReadOnlyList<DysonExtensionWorkdirRow> current, IReadOnlyList<DysonExtensionWorkdirChange> changes)
    {
        var rows = new List<DysonExtensionImpactRow>();
        foreach (var change in changes)
        {
            var row = current.FirstOrDefault(r => r.WorkDirectoryId == change.WorkDirectoryId);
            if (row is null)
                continue;
            var enabling = change.Enabled && !row.Enabled;
            var disabling = !change.Enabled && row.Enabled;
            var modeChanged = change.Enabled && row.Enabled && change.IncludeMode != row.IncludeMode;
            if (!enabling && !disabling && !modeChanged)
                continue;
            rows.Add(new DysonExtensionImpactRow(
                row.WorkDirectoryId, row.Name, row.AttachedSessions, enabling, disabling, modeChanged, change.IncludeMode));
        }

        return new DysonExtensionImpact(
            rows.Sum(r => r.AttachedSessions),
            rows,
            rows.Any(r => r.Enabling),
            rows.Any(r => r.NewIncludeMode == DysonCustomMcpIncludeMode.Discover && !r.Disabling));
    }

    /// <summary>
    /// A work directory row is being deleted: disables every extension that is live-enabled there (processes stop,
    /// tools leave sessions). Runs inside each extension's gate on the pool; the DB row needs not exist any more.
    /// Returns one aggregated error naming the failed extensions.
    /// </summary>
    public Task<VoidResult<string>> OnWorkdirDeletedAsync(Guid workDirectoryId, CancellationToken ct) => Task.Run(async () =>
    {
        var failures = new List<string>();
        foreach (var id in _entries.Keys)
        {
            if (!_pipeline.IsEnabled(id, workDirectoryId))
                continue;
            var result = await WithGateAsync(id, ct, e => _pipeline.IsEnabled(id, workDirectoryId)
                    ? e.Extension.DisableForWorkdirAsync(workDirectoryId, ct)
                    : Task.FromResult(VoidResult<string>.Success))
                .ConfigureAwait(false);
            if (result.IsError)
                failures.Add($"{id}: {result.Error}");
        }

        return failures.Count == 0 ? VoidResult<string>.Success : VoidResult<string>.AsError(string.Join(" ", failures));
    }, CancellationToken.None);

    /// <summary>Restart button: reconnects the extension's servers in one work directory.</summary>
    public VoidResult<string> RestartWorkdir(string id, Guid workDirectoryId) =>
        _entries.ContainsKey(id)
            ? _pipeline.RequestRestart(id, workDirectoryId)
            : VoidResult<string>.AsError($"Unknown extension '{id}'.");

    /// <summary>Cancels running installs and stops every extension's background processes (5 s cap each).</summary>
    public async ValueTask DisposeAsync()
    {
        if (_life.IsCancellationRequested)
            return;
        _life.Cancel();
        _pipeline.Changed -= RaiseChanged;
        await Task.Run(async () =>
        {
            foreach (var e in _entries.Values)
            {
                e.Extension.Changed -= RaiseChanged;
                Task? job;
                lock (e)
                    job = e.InstallJob;
                if (job is not null)
                    await job.WaitAsync(DisposeCap).ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
                await e.Extension.DisposeAsync().AsTask().WaitAsync(DisposeCap)
                    .ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private async Task<List<string>> ActivateAsync(Entry e, DysonExtensionStores stores, bool startNow, CancellationToken ct)
    {
        var errors = new List<string>();
        JsonObject settings;
        lock (e)
            settings = e.Settings;
        var configured = e.Extension.Configure(settings);
        if (configured.IsError)
        {
            errors.Add($"Stored settings were rejected ({configured.Error}); using defaults.");
            configured = e.Extension.Configure(null);
            if (configured.IsError)
            {
                errors.Add(configured.Error);
                return errors;
            }

            lock (e)
                e.Settings = e.Extension.GetSettings();
        }

        var list = await stores.WorkDirectories.ListAsync(ct).ConfigureAwait(false);
        if (list.IsError)
        {
            errors.Add(list.Error);
            return errors;
        }

        foreach (var wd in list.Value)
        {
            var config = await stores.WorkDirectoryConfigs.GetAsync(wd.Id, ct).ConfigureAwait(false);
            if (config.IsError)
            {
                errors.Add($"{wd.Name}: {config.Error}");
                continue;
            }

            var (enabled, mode) = DysonExtensionWorkdirConfig.TryGet(config.Value, e.Extension.Id);
            if (!enabled)
                continue;
            if (!Directory.Exists(wd.AbsolutePath))
            {
                errors.Add($"{wd.Name}: folder not found.");
                continue;
            }

            var result = await e.Extension.EnableForWorkdirAsync(
                    new DysonExtensionWorkdir(wd.Id, wd.AbsolutePath, DysonWorkDirectoryConfig.TryGetMcpActive(config.Value), mode),
                    startNow, ct)
                .ConfigureAwait(false);
            if (result.IsError)
                errors.Add($"{wd.Name}: {result.Error}");
        }

        return errors;
    }

    /// <summary>Stored settings with unknown keys dropped and validated; corrupt or invalid → defaults plus an error.</summary>
    private static async Task<(JsonObject Settings, string? Error)> LoadSettingsAsync(
        IDysonExtension extension, DysonExtensionStores stores, CancellationToken ct)
    {
        var defaults = extension.ValidateSettings(null);
        var fallback = defaults.IsSuccess ? defaults.Value : new JsonObject();
        var stored = await stores.Settings.GetSettingAsync(DysonAppSettingKeys.ExtensionSettings(extension.Id), ct)
            .ConfigureAwait(false);
        if (stored.IsError)
            return (fallback, $"Could not read settings: {stored.Error}");
        if (string.IsNullOrWhiteSpace(stored.Value))
            return (fallback, null);

        JsonObject? parsed;
        try
        {
            parsed = JsonNode.Parse(stored.Value) as JsonObject;
        }
        catch (JsonException)
        {
            parsed = null;
        }

        if (parsed is null)
            return (fallback, "Stored settings are corrupt; using defaults.");

        var known = extension.GetSettingDescriptors().Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        var kept = new JsonObject();
        foreach (var (key, node) in parsed)
        {
            if (known.Contains(key))
                kept[key] = node?.DeepClone();
        }

        var validated = extension.ValidateSettings(kept);
        return validated.IsSuccess
            ? (validated.Value, null)
            : (fallback, $"Stored settings were rejected ({validated.Error}); using defaults.");
    }

    private Task<VoidResult<string>> WithGateAsync(
        string id, CancellationToken ct, Func<Entry, Task<VoidResult<string>>> body) => Task.Run(async () =>
    {
        if (!_entries.TryGetValue(id, out var e))
            return VoidResult<string>.AsError($"Unknown extension '{id}'.");
        try
        {
            await e.Gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return VoidResult<string>.AsError("Cancelled.");
        }

        try
        {
            return await body(e).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return VoidResult<string>.AsError("Cancelled.");
        }
        finally
        {
            e.Gate.Release();
            RaiseChanged();
        }
    }, CancellationToken.None);

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // a disposed UI subscriber must not break the job
        }
    }
}
