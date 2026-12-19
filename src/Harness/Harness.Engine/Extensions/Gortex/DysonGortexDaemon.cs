using System.ComponentModel;
using System.Diagnostics;
using ModelContextProtocol.Client;

namespace DysonHarness;

/// <summary>
/// The one private Gortex daemon per Dyson app-data root (plan 558 §5 "D7 redesign"). Dyson owns the
/// foreground <c>gortex daemon start</c> process under private XDG folders, writes its config files while
/// it is stopped, tracks/untracks work directories through CLI children, and restarts it on daemon-scope
/// setting changes or crashes (2 s, 10 s, 60 s; at most 3 in 10 minutes). All process work runs on the pool.
/// </summary>
public sealed class DysonGortexDaemon : IAsyncDisposable
{
    public static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopCommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TrackTimeout = TimeSpan.FromSeconds(660);
    private static readonly TimeSpan UntrackTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CrashWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan[] CrashDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60)];
    private const int TailLines = 20;

    private readonly Func<string?> _binaryPath;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly object _lock = new();
    private readonly Dictionary<Guid, Workdir> _workdirs = [];
    private readonly List<DateTime> _crashRestartsUtc = [];
    private readonly Queue<string> _tail = new();

    private DysonGortexOptions _options = DysonGortexSettings.DefaultOptions();
    private Process? _process;
    private string? _runningSha;
    private bool _stopping;
    private DysonExtensionDaemonState _state = DysonExtensionDaemonState.Stopped;
    private string? _error;

    private sealed class Workdir(string root)
    {
        public string Root { get; set; } = root;
        public DysonExtensionTrackStatus Status { get; set; } = new(DysonExtensionTrackState.Pending, null);
        public CancellationTokenSource? Track { get; set; }
    }

    /// <param name="gortexRoot"><c>{extensions}/gortex</c>; the XDG folders live under <c>xdg/</c>.</param>
    /// <param name="binaryPath">Absolute installed binary, or null when not installed.</param>
    public DysonGortexDaemon(string gortexRoot, Func<string?> binaryPath)
    {
        Xdg = new DysonGortexXdg(Path.Combine(Path.GetFullPath(gortexRoot), "xdg"));
        _binaryPath = binaryPath;
    }

    public DysonGortexXdg Xdg { get; }

    /// <summary>Raised on daemon or track state changes, on any thread.</summary>
    public event Action? Changed;

    public DysonExtensionRuntimeStatus GetStatus()
    {
        lock (_lock)
            return new(_state, _error, _workdirs.ToDictionary(p => p.Key, p => p.Value.Status));
    }

    public bool IsReady(Guid workDirectoryId)
    {
        lock (_lock)
            return _workdirs.TryGetValue(workDirectoryId, out var w) && w.Status.State == DysonExtensionTrackState.Ready;
    }

    public int WorkdirCount
    {
        get { lock (_lock) return _workdirs.Count; }
    }

    /// <summary>Applies settings; a running daemon whose daemon-scope SHA changed restarts in the background.</summary>
    public void ApplyOptions(DysonGortexOptions options)
    {
        bool restart;
        lock (_lock)
        {
            _options = options;
            restart = _state == DysonExtensionDaemonState.Running
                && _runningSha != DysonGortexSettings.DaemonConfigSha(options, Xdg);
        }

        if (restart)
            _ = Task.Run(() => RestartAsync(_life.Token));
    }

    /// <summary>Records an enabled work directory (no process work). Idempotent.</summary>
    public void SetWorkdir(Guid workDirectoryId, string root)
    {
        lock (_lock)
        {
            if (_workdirs.TryGetValue(workDirectoryId, out var w))
                w.Root = root;
            else
                _workdirs[workDirectoryId] = new Workdir(root);
        }

        RaiseChanged();
    }

    /// <summary>Forgets a work directory and cancels its track; returns its root, or null when unknown.</summary>
    public string? RemoveWorkdir(Guid workDirectoryId)
    {
        string? root = null;
        lock (_lock)
        {
            if (_workdirs.Remove(workDirectoryId, out var w))
            {
                w.Track?.Cancel();
                root = w.Root;
            }
        }

        RaiseChanged();
        return root;
    }

    public void ClearWorkdirs()
    {
        lock (_lock)
        {
            foreach (var w in _workdirs.Values)
                w.Track?.Cancel();
            _workdirs.Clear();
        }

        RaiseChanged();
    }

    /// <summary>Starts the daemon if needed and waits for its socket (30 s). Safe to call concurrently.</summary>
    public Task<VoidResult<string>> EnsureStartedAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_state == DysonExtensionDaemonState.Running && _process is { HasExited: false })
                return Task.FromResult(VoidResult<string>.Success);
        }

        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
            try
            {
                await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return VoidResult<string>.AsError("Gortex daemon start was cancelled.");
            }

            try
            {
                return await StartCoreAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _lifecycle.Release();
            }
        }, CancellationToken.None);
    }

    /// <summary>Starts <c>gortex track</c> for one work directory unless it is tracking or ready, or the daemon is down.</summary>
    public void KickTrack(Guid workDirectoryId)
    {
        lock (_lock)
        {
            if (_state != DysonExtensionDaemonState.Running
                || !_workdirs.TryGetValue(workDirectoryId, out var w)
                || w.Status.State is DysonExtensionTrackState.Tracking or DysonExtensionTrackState.Ready)
                return;
            StartTrackLocked(w);
        }

        RaiseChanged();
    }

    /// <summary>Runs <c>gortex untrack &lt;root&gt;</c> when the daemon is running; otherwise a no-op.</summary>
    public Task<VoidResult<string>> UntrackAsync(string root, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_state != DysonExtensionDaemonState.Running)
                return Task.FromResult(VoidResult<string>.Success);
        }

        return Task.Run(() => RunCliAsync(["untrack", root], UntrackTimeout, ct), CancellationToken.None);
    }

    /// <summary><c>gortex daemon stop</c> (10 s), wait 5 s, then kill the process tree.</summary>
    public Task StopAsync() => Task.Run(async () =>
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        if (!_life.IsCancellationRequested)
            _life.Cancel();
        await StopAsync().ConfigureAwait(false);
    }

    private async Task RestartAsync(CancellationToken ct)
    {
        try
        {
            await _lifecycle.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            await StartCoreAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task<VoidResult<string>> StartCoreAsync(CancellationToken ct)
    {
        DysonGortexOptions options;
        List<string> repos;
        lock (_lock)
        {
            if (_state == DysonExtensionDaemonState.Running && _process is { HasExited: false })
                return VoidResult<string>.Success;
            options = _options;
            repos = _workdirs.Values.Select(w => w.Root).Distinct(StringComparer.Ordinal).ToList();
        }

        var binary = _binaryPath();
        if (binary is null || !File.Exists(binary))
            return Fail("Gortex is not installed.");

        Process process;
        try
        {
            Directory.CreateDirectory(Path.Combine(Xdg.Config, "gortex"));
            Directory.CreateDirectory(Path.Combine(Xdg.Data, "gortex"));
            Directory.CreateDirectory(Path.Combine(Xdg.Cache, "gortex"));
            // The Dyson DB is the source of truth; Gortex may rewrite config.yaml on track/untrack while running.
            DysonGortexSettings.WriteIfChanged(Xdg.ConfigYamlPath,
                DysonGortexSettings.BuildConfigYaml(options, repos.Where(Directory.Exists)));
            DysonGortexSettings.WriteIfChanged(Xdg.OperatorYamlPath, DysonGortexSettings.BuildOperatorYaml(options));
            if (File.Exists(Xdg.SocketPath))
                File.Delete(Xdg.SocketPath); // stale socket from a crash would fake readiness

            lock (_lock)
            {
                _stopping = false;
                _tail.Clear();
                SetStateLocked(DysonExtensionDaemonState.Starting, null);
            }

            RaiseChanged();
            process = new Process
            {
                StartInfo = BuildStartInfo(binary, ["daemon", "start"], Xdg.Root,
                    DysonGortexSettings.BuildDaemonEnv(options, Xdg)),
                EnableRaisingEvents = true,
            };
            process.OutputDataReceived += (_, e) => AddTail(e.Data);
            process.ErrorDataReceived += (_, e) => AddTail(e.Data);
            process.Exited += OnExited;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            process.StandardInput.Close();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            return Fail($"Could not start the Gortex daemon: {ex.Message}");
        }

        lock (_lock)
        {
            _process = process;
            _runningSha = DysonGortexSettings.DaemonConfigSha(options, Xdg);
        }

        var deadline = Stopwatch.StartNew();
        while (!File.Exists(Xdg.SocketPath))
        {
            if (process.HasExited)
            {
                lock (_lock)
                    _process = null;
                return Fail($"The Gortex daemon exited during start (code {SafeExitCode(process)}). {TailText()}".TrimEnd());
            }

            if (deadline.Elapsed >= ReadyTimeout || ct.IsCancellationRequested)
            {
                await KillAsync(process).ConfigureAwait(false);
                lock (_lock)
                    _process = null;
                return Fail(ct.IsCancellationRequested
                    ? "Gortex daemon start was cancelled."
                    : $"The Gortex daemon did not become ready within {ReadyTimeout.TotalSeconds:0} s. {TailText()}".TrimEnd());
            }

            await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
        }

        lock (_lock)
        {
            SetStateLocked(DysonExtensionDaemonState.Running, null);
            // Re-run track for every enabled work directory: idempotent, and the readiness probe.
            foreach (var w in _workdirs.Values)
                StartTrackLocked(w);
        }

        RaiseChanged();
        return VoidResult<string>.Success;
    }

    private async Task StopCoreAsync()
    {
        Process? process;
        lock (_lock)
        {
            process = _process;
            _stopping = true;
            foreach (var w in _workdirs.Values)
            {
                w.Track?.Cancel();
                w.Track = null;
                w.Status = new(DysonExtensionTrackState.Pending, null);
            }
        }

        if (process is not null)
        {
            if (!process.HasExited)
            {
                await RunCliAsync(["daemon", "stop"], StopCommandTimeout, CancellationToken.None).ConfigureAwait(false);
                using var wait = new CancellationTokenSource(ExitWait);
                try
                {
                    await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await KillAsync(process).ConfigureAwait(false);
                }
            }

            process.Dispose();
        }

        lock (_lock)
        {
            _process = null;
            _runningSha = null;
            SetStateLocked(DysonExtensionDaemonState.Stopped, null);
        }

        RaiseChanged();
    }

    private void OnExited(object? sender, EventArgs e)
    {
        TimeSpan? delay = null;
        lock (_lock)
        {
            if (!ReferenceEquals(sender, _process) || _stopping)
                return;
            var wasRunning = _state == DysonExtensionDaemonState.Running;
            _process = null;
            _runningSha = null;
            foreach (var w in _workdirs.Values)
            {
                w.Track?.Cancel();
                w.Track = null;
                w.Status = new(DysonExtensionTrackState.Pending, null);
            }

            var now = DateTime.UtcNow;
            _crashRestartsUtc.RemoveAll(t => now - t > CrashWindow);
            if (wasRunning && _workdirs.Count > 0)
                delay = NextRestartDelay(_crashRestartsUtc, now);
            if (delay is not null)
                _crashRestartsUtc.Add(now);
            SetStateLocked(DysonExtensionDaemonState.Error, delay is null && wasRunning && _workdirs.Count > 0
                ? "The Gortex daemon stopped after repeated crashes."
                : $"The Gortex daemon exited unexpectedly. {TailTextLocked()}".TrimEnd());
        }

        RaiseChanged();
        if (delay is { } d)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(d, _life.Token).ConfigureAwait(false);
                    await EnsureStartedAsync(_life.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // shutting down
                }
            });
        }
    }

    /// <summary>
    /// Crash backoff: 2 s, 10 s, 60 s for the 1st..3rd restart within 10 minutes; null = give up.
    /// Pure; attempts older than the window are ignored, so it resets after 10 quiet minutes.
    /// </summary>
    internal static TimeSpan? NextRestartDelay(IReadOnlyList<DateTime> attemptsUtc, DateTime nowUtc)
    {
        var recent = attemptsUtc.Count(t => nowUtc - t <= CrashWindow);
        return recent < CrashDelays.Length ? CrashDelays[recent] : null;
    }

    private void StartTrackLocked(Workdir w)
    {
        w.Track?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        w.Track = cts;
        w.Status = new(DysonExtensionTrackState.Tracking, null);
        var root = w.Root;
        _ = Task.Run(async () =>
        {
            var result = await RunCliAsync(["track", "--loading-wait", "600s", root], TrackTimeout, cts.Token)
                .ConfigureAwait(false);
            bool current;
            lock (_lock)
            {
                current = ReferenceEquals(w.Track, cts); // false: superseded, removed or stopped
                if (current)
                {
                    w.Track = null;
                    w.Status = result.IsSuccess
                        ? new(DysonExtensionTrackState.Ready, null)
                        : new(DysonExtensionTrackState.Error, result.Error);
                }
            }

            cts.Dispose();
            if (current)
                RaiseChanged();
        }, CancellationToken.None);
    }

    /// <summary>Runs a short-lived <c>gortex</c> CLI child with the daemon env (argument list, no shell).</summary>
    private async Task<VoidResult<string>> RunCliAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var binary = _binaryPath();
        if (binary is null || !File.Exists(binary))
            return VoidResult<string>.AsError("Gortex is not installed.");

        DysonGortexOptions options;
        lock (_lock)
            options = _options;

        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout);
        try
        {
            using var process = new Process
            {
                StartInfo = BuildStartInfo(binary, args, Xdg.Root, DysonGortexSettings.BuildDaemonEnv(options, Xdg)),
            };
            process.Start();
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(timer.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await KillAsync(process).ConfigureAwait(false);
                return VoidResult<string>.AsError(ct.IsCancellationRequested
                    ? $"gortex {args[0]} was cancelled."
                    : $"gortex {args[0]} timed out after {timeout.TotalSeconds:0} s.");
            }

            if (process.ExitCode == 0)
                return VoidResult<string>.Success;
            var output = ((await stderr.ConfigureAwait(false)) + "\n" + (await stdout.ConfigureAwait(false))).Trim();
            if (output.Length > 500)
                output = output[^500..];
            return VoidResult<string>.AsError($"gortex {args[0]} failed (exit {process.ExitCode}): {output}".TrimEnd(' ', ':'));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            return VoidResult<string>.AsError($"gortex {args[0]} could not run: {ex.Message}");
        }
    }

    /// <summary>
    /// Child start info: absolute binary, argument list, no shell, redirected stdio, and an env of the SDK's
    /// curated OS allowlist (no inherited <c>GORTEX_*</c>) plus <paramref name="overlay"/>.
    /// </summary>
    internal static ProcessStartInfo BuildStartInfo(
        string binary, IReadOnlyList<string> args, string workingDirectory, IReadOnlyDictionary<string, string> overlay)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(binary),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        foreach (var (key, value) in DysonGortexSettings.BuildProcessEnv(
                     StdioClientTransportOptions.GetDefaultEnvironmentVariables()!, overlay))
            psi.Environment[key] = value;
        return psi;
    }

    private static async Task KillAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var wait = new CancellationTokenSource(ExitWait);
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or OperationCanceledException)
        {
            // already gone, or the OS refused; the startup sweep is the backstop
        }
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (InvalidOperationException) { return "?"; }
    }

    private VoidResult<string> Fail(string message)
    {
        lock (_lock)
            SetStateLocked(DysonExtensionDaemonState.Error, message);
        RaiseChanged();
        return VoidResult<string>.AsError(message);
    }

    private void SetStateLocked(DysonExtensionDaemonState state, string? error)
    {
        _state = state;
        _error = error;
    }

    private void AddTail(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        lock (_lock)
        {
            _tail.Enqueue(line.Length > 300 ? line[..300] : line);
            while (_tail.Count > TailLines)
                _tail.Dequeue();
        }
    }

    private string TailText()
    {
        lock (_lock)
            return TailTextLocked();
    }

    private string TailTextLocked() =>
        _tail.Count == 0 ? "" : "Last output: " + string.Join(" | ", _tail.TakeLast(3));

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // a disposed UI subscriber must not break process supervision
        }
    }
}
