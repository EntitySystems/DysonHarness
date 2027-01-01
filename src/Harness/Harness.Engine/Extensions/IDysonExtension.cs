using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// An optional tool Dyson installs into its app data and runs next to sessions (plan 558).
/// <see cref="DysonExtensionService"/> owns persistence and locking; an extension only owns its
/// binary, its processes and its MCP registration with <see cref="DysonRuntimeExtensionMcpPipeline"/>.
/// </summary>
public interface IDysonExtension : IAsyncDisposable
{
    /// <summary>Stable id (<c>^[a-z][a-z0-9-]{1,31}$</c>), e.g. <c>gortex</c>.</summary>
    string Id { get; }

    /// <summary>Raised when runtime state (daemon, track states) changes. May fire on any thread.</summary>
    event Action? Changed;

    /// <summary>Pure, no I/O.</summary>
    DysonExtensionInfo GetInfo();

    /// <summary>Disk probe (hops to the thread pool).</summary>
    Task<DysonExtensionInstallState> GetInstallStateAsync(CancellationToken ct);

    Task<VoidResult<string>> InstallAsync(IProgress<DysonExtensionInstallProgress>? progress, CancellationToken ct);

    /// <summary>Unregisters the MCP servers, stops processes and deletes the binary and private state.</summary>
    Task<VoidResult<string>> UninstallAsync(CancellationToken ct);

    IReadOnlyList<DysonExtensionSettingDescriptor> GetSettingDescriptors();

    /// <summary>Effective live settings (defaults merged).</summary>
    JsonObject GetSettings();

    /// <summary>Pure validation; returns the effective settings (defaults merged) or an error naming the key.</summary>
    Result<JsonObject, string> ValidateSettings(JsonObject? settings);

    /// <summary>Validate, apply, and register the MCP servers with the pipeline. Null = defaults.</summary>
    VoidResult<string> Configure(JsonObject? settings);

    Task<VoidResult<string>> EnableForWorkdirAsync(DysonExtensionWorkdir workdir, bool startNow, CancellationToken ct);

    Task<VoidResult<string>> DisableForWorkdirAsync(Guid workDirectoryId, CancellationToken ct);

    /// <summary>
    /// Forgets enabled work directories and stops background processes (global disable, shutdown).
    /// Does not unregister MCP servers; the service calls <c>pipeline.UnregisterMcpAsync</c> first when disabling.
    /// </summary>
    Task StopAsync(CancellationToken ct);

    /// <summary>In-memory snapshot of the background process and per-work-directory state.</summary>
    DysonExtensionRuntimeStatus GetRuntimeStatus();
}

public sealed record DysonExtensionInfo(
    string Id,
    string DisplayName,
    string Description,
    string PinnedVersion,
    bool IsPreview,
    string HomepageUrl,
    string License,
    DysonExtensionPlatformSupport Support,
    string? SupportNote);

public enum DysonExtensionPlatformSupport { Supported, Emulated, Unsupported }

/// <summary><paramref name="Installed"/> is true when a runnable binary exists (possibly an older version).</summary>
public sealed record DysonExtensionInstallState(bool Installed, string? InstalledVersion, bool UpdateAvailable, string? Error)
{
    public static DysonExtensionInstallState NotInstalled { get; } = new(false, null, false, null);
}

public enum DysonExtensionInstallStep { Preparing, Downloading, Verifying, Extracting, Finalizing }

public sealed record DysonExtensionInstallProgress(DysonExtensionInstallStep Step, DysonDownloadProgress? Download);

public enum DysonExtensionSettingKind { Bool, Int, Text, Choice, TextList }

/// <summary>What a setting change restarts: only the per-work-directory MCP proxies, or the shared daemon.</summary>
public enum DysonExtensionRestartScope { Proxies, Daemon }

public sealed record DysonExtensionSettingDescriptor(
    string Key,
    string Label,
    string Description,
    DysonExtensionSettingKind Kind,
    JsonNode? Default,
    IReadOnlyList<string>? Choices = null,
    int? Min = null,
    int? Max = null,
    DysonExtensionRestartScope Restarts = DysonExtensionRestartScope.Daemon);

public enum DysonExtensionDaemonState { Stopped, Starting, Running, Error }

public enum DysonExtensionTrackState { Pending, Tracking, Ready, Error }

public sealed record DysonExtensionTrackStatus(DysonExtensionTrackState State, string? Message);

public sealed record DysonExtensionRuntimeStatus(
    DysonExtensionDaemonState DaemonState,
    string? DaemonError,
    IReadOnlyDictionary<Guid, DysonExtensionTrackStatus> Workdirs)
{
    public static DysonExtensionRuntimeStatus Idle { get; } =
        new(DysonExtensionDaemonState.Stopped, null, new Dictionary<Guid, DysonExtensionTrackStatus>());
}
