using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// Gortex (Preview) code-intelligence extension (plan 558 §5, D7): one private daemon per app-data root
/// plus one <c>gortex mcp --proxy</c> MCP server per enabled work directory, registered as <c>gortex</c>.
/// </summary>
public sealed class DysonGortexExtension : IDysonExtension
{
    public const string ExtensionId = "gortex";

    public const string IndexingNote =
        "Gortex is still indexing this work directory; its tools return repo_loading / repo_not_tracked until indexing finishes. Retry later or use built-in file tools.";

    private readonly DysonRuntimeExtensionMcpPipeline _pipeline;
    private readonly HttpClient _http;
    private readonly string _root;
    private readonly DysonGortexDaemon _daemon;
    private readonly object _lock = new();
    private JsonObject _settings = DysonGortexSettings.Defaults();
    private DysonGortexOptions _options = DysonGortexSettings.DefaultOptions();
    private string? _binaryPath;

    /// <param name="extensionsRoot"><see cref="DysonAppPaths.GetExtensionsDirectory"/> for the app mode.</param>
    /// <param name="http">The <c>embedded-runtimes</c> named client (long timeout).</param>
    public DysonGortexExtension(DysonRuntimeExtensionMcpPipeline pipeline, HttpClient http, string extensionsRoot)
    {
        _pipeline = pipeline ?? throw new ArgumentNullException(nameof(pipeline));
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _root = Path.Combine(Path.GetFullPath(extensionsRoot), ExtensionId);
        _daemon = new DysonGortexDaemon(_root, ResolveBinaryPath);
        _daemon.Changed += () => Changed?.Invoke();
    }

    public string Id => ExtensionId;

    /// <summary><c>{extensions}/gortex</c>: version folders, staging and the private XDG store.</summary>
    public string InstallRoot => _root;

    public event Action? Changed;

    public DysonExtensionInfo GetInfo()
    {
        var resolved = DysonGortexPins.ResolveCurrent();
        return new DysonExtensionInfo(
            ExtensionId,
            "Gortex",
            "Code-intelligence engine: indexes a repository into a symbol and call graph and exposes search, navigation and analysis as MCP tools.",
            DysonGortexPins.Version,
            IsPreview: true,
            "https://github.com/zzet/gortex",
            "Apache-2.0",
            resolved.Support,
            resolved.Note);
    }

    public Task<DysonExtensionInstallState> GetInstallStateAsync(CancellationToken ct) => Task.Run(() =>
    {
        var (state, binary) = DysonExtensionInstaller.ProbeInstall(_root, DysonGortexPins.Version, BinaryName());
        lock (_lock)
            _binaryPath = binary;
        return state;
    }, ct);

    public async Task<VoidResult<string>> InstallAsync(IProgress<DysonExtensionInstallProgress>? progress, CancellationToken ct)
    {
        var resolved = DysonGortexPins.ResolveCurrent();
        if (resolved.Pin is null || resolved.Support == DysonExtensionPlatformSupport.Unsupported)
            return VoidResult<string>.AsError(resolved.Note ?? "Gortex is not available on this platform.");

        var installed = await DysonExtensionInstaller.InstallAsync(
                _http, resolved.Pin, DysonGortexPins.BaseUrl, _root, DysonGortexPins.Version, progress,
                _ => _daemon.StopAsync(), ct)
            .ConfigureAwait(false);
        if (installed.IsError)
            return VoidResult<string>.AsError(installed.Error);

        lock (_lock)
            _binaryPath = installed.Value;
        return VoidResult<string>.Success;
    }

    public Task<VoidResult<string>> UninstallAsync(CancellationToken ct) => Task.Run(async () =>
    {
        await _pipeline.UnregisterMcpAsync(ExtensionId).ConfigureAwait(false);
        _daemon.ClearWorkdirs();
        await _daemon.StopAsync().ConfigureAwait(false);
        // Proxies the hosts failed to stop in time still lock the binary on Windows.
        DysonExtensionProcessSweep.KillOwnedOrphans(_root);
        var deleted = DysonSpeechInstaller.DeleteTree(_root);
        lock (_lock)
            _binaryPath = null;
        return deleted;
    }, CancellationToken.None);

    public IReadOnlyList<DysonExtensionSettingDescriptor> GetSettingDescriptors() => DysonGortexSettings.Descriptors;

    public JsonObject GetSettings()
    {
        lock (_lock)
            return (JsonObject)_settings.DeepClone();
    }

    public Result<JsonObject, string> ValidateSettings(JsonObject? settings) => DysonGortexSettings.Validate(settings);

    public VoidResult<string> Configure(JsonObject? settings)
    {
        var validated = DysonGortexSettings.Validate(settings);
        if (validated.IsError)
            return VoidResult<string>.AsError(validated.Error);

        var options = DysonGortexSettings.ToOptions(validated.Value);
        lock (_lock)
        {
            _settings = validated.Value;
            _options = options;
        }

        _daemon.ApplyOptions(options);
        return _pipeline.RegisterMcp(ExtensionId, new DysonExtensionMcpServer(ExtensionId, BuildLaunch)
        {
            PrepareAsync = PrepareAsync,
            StatusNote = id => _daemon.IsReady(id) ? null : IndexingNote,
        });
    }

    /// <summary>The per-work-directory proxy launch (see <see cref="DysonGortexSettings.BuildLaunch"/>).</summary>
    public DysonMcpClientConnectionOptions BuildLaunch(string workRoot)
    {
        DysonGortexOptions options;
        lock (_lock)
            options = _options;
        var binary = ResolveBinaryPath() ?? Path.Combine(_root, DysonGortexPins.Version, BinaryName());
        return DysonGortexSettings.BuildLaunch(binary, options, _daemon.Xdg, workRoot);
    }

    public async Task<VoidResult<string>> EnableForWorkdirAsync(DysonExtensionWorkdir workdir, bool startNow, CancellationToken ct)
    {
        var exists = await Task.Run(() => Directory.Exists(workdir.WorkRoot), ct).ConfigureAwait(false);
        if (!exists)
            return VoidResult<string>.AsError($"Folder not found: {workdir.WorkRoot}");
        var conflict = DysonExtensionToolCallGuard.FindNameConflict(workdir.WorkDirectoryId, workdir.WorkRoot,
            _pipeline.GetEnabledWorkdirs(ExtensionId).Select(w => (w.WorkDirectoryId, w.WorkRoot)));
        if (conflict is not null)
            return VoidResult<string>.AsError(conflict);

        _daemon.SetWorkdir(workdir.WorkDirectoryId, workdir.WorkRoot);
        var enabled = await _pipeline.EnableForWorkdirAsync(ExtensionId, workdir, startNow, ct).ConfigureAwait(false);
        if (enabled.IsError)
        {
            _daemon.RemoveWorkdir(workdir.WorkDirectoryId);
            return enabled;
        }

        // A running daemon picks the new folder up now; otherwise the host's PrepareAsync starts it.
        _daemon.KickTrack(workdir.WorkDirectoryId);
        return VoidResult<string>.Success;
    }

    public async Task<VoidResult<string>> DisableForWorkdirAsync(Guid workDirectoryId, CancellationToken ct)
    {
        // Pipeline first: once it is off there, a concurrent host prepare can no longer re-add it to the daemon.
        var disabled = await _pipeline.DisableForWorkdirAsync(ExtensionId, workDirectoryId, ct).ConfigureAwait(false);
        var root = _daemon.RemoveWorkdir(workDirectoryId);
        var untrack = await UntrackOrRestartAsync(
                root,
                () => _daemon.WorkdirCount,
                r => _daemon.UntrackAsync(r, ct),
                () => _daemon.RestartNowAsync(ct),
                _daemon.StopAsync)
            .ConfigureAwait(false);
        return disabled.IsError ? disabled : untrack;
    }

    /// <summary>
    /// Untracks <paramref name="root"/>; stops the daemon when no work directory is left. When the untrack fails or times
    /// out while others stay enabled, the daemon is restarted: it rewrites <c>config.yaml</c> from the live list on
    /// start, so the folder drops out instead of staying tracked but unguarded (security H1-d).
    /// </summary>
    internal static async Task<VoidResult<string>> UntrackOrRestartAsync(
        string? root,
        Func<int> remaining,
        Func<string, Task<VoidResult<string>>> untrack,
        Func<Task<VoidResult<string>>> restart,
        Func<Task> stop)
    {
        var result = root is null ? VoidResult<string>.Success : await untrack(root).ConfigureAwait(false);
        if (remaining() == 0)
        {
            await stop().ConfigureAwait(false);
            return VoidResult<string>.Success; // a stopped daemon serves nothing; the next start rewrites the list
        }

        if (result.IsSuccess)
            return result;

        var restarted = await restart().ConfigureAwait(false);
        return restarted.IsSuccess
            ? VoidResult<string>.Success
            : VoidResult<string>.AsError($"{result.Error} Restarting the Gortex daemon to drop the folder also failed: {restarted.Error}");
    }


    public Task StopAsync(CancellationToken ct)
    {
        _daemon.ClearWorkdirs();
        return _daemon.StopAsync();
    }

    public DysonExtensionRuntimeStatus GetRuntimeStatus() => _daemon.GetStatus();

    public ValueTask DisposeAsync() => _daemon.DisposeAsync();

    private Task<VoidResult<string>> PrepareAsync(Guid workDirectoryId, string workRoot, CancellationToken ct) =>
        Task.Run(async () =>
        {
            // A prepare racing a disable must not re-add the folder to the daemon (bug M3).
            if (!_pipeline.IsEnabled(ExtensionId, workDirectoryId))
                return VoidResult<string>.AsError("Gortex is not enabled for this work directory.");
            var binary = ResolveBinaryPath();
            if (binary is not null)
            {
                var safe = DysonGortexSettings.CheckLaunchPath(Path.GetFullPath(binary));
                if (safe.IsError)
                    return safe; // never connect the cmd.exe-launched proxy (security M1)
            }

            _daemon.SetWorkdir(workDirectoryId, workRoot);
            // A disable that ran between the check and SetWorkdir already removed the folder; undo the re-add.
            if (!_pipeline.IsEnabled(ExtensionId, workDirectoryId))
            {
                _daemon.RemoveWorkdir(workDirectoryId);
                return VoidResult<string>.AsError("Gortex is not enabled for this work directory.");
            }

            var started = await _daemon.EnsureStartedAsync(ct).ConfigureAwait(false);
            if (started.IsSuccess)
                _daemon.KickTrack(workDirectoryId);
            return started;
        }, CancellationToken.None);

    private string? ResolveBinaryPath()
    {
        lock (_lock)
        {
            if (_binaryPath is not null)
                return _binaryPath;
        }

        // Callers are already off the circuit (daemon start, BuildLaunch inside a host refresh).
        var probed = DysonExtensionInstaller.ProbeInstall(_root, DysonGortexPins.Version, BinaryName()).BinaryPath;
        lock (_lock)
            return _binaryPath ??= probed;
    }

    private static string BinaryName() =>
        DysonGortexPins.ResolveCurrent().Pin?.BinaryName ?? (OperatingSystem.IsWindows() ? "gortex.exe" : "gortex");
}
