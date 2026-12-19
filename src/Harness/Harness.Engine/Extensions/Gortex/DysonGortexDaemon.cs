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
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(1);
    // Shutdown budget (host caps service disposal at 5 s): lock 0.25 + stop 1.25 (+1 kill) + exit 1 + kill 1 = 4.5 s.
    private static readonly TimeSpan DisposeLockWait = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DisposeStopCommandTimeout = TimeSpan.FromSeconds(1.25);
    private static readonly TimeSpan DisposeExitWait = TimeSpan.FromSeconds(1);
    /// <summary>Total budget for one work directory's track, retries included.</summary>
    private static readonly TimeSpan TrackTimeout = TimeSpan.FromSeconds(660);
    private const string TrackWaitTimeoutArg = "600s";
    private static readonly TimeSpan TrackRetryCap = TimeSpan.FromSeconds(15);
    /// <summary><c>gortex track</c> exit code while the daemon is still resolving graph admission ("retry shortly").</summary>
    internal const int TrackRetryExitCode = 75;
    internal const string NoWorkdirsMessage = "No work directory is enabled for Gortex.";
    internal const string StoppedMessage = "The Gortex daemon was stopped.";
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
    /// <summary>Bumped by every intentional stop; queued restarts (crash, settings) from an older generation are dropped.</summary>
    private int _stopGeneration;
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
        int generation;
        lock (_lock)
        {
            _options = options;
            generation = Volatile.Read(ref _stopGeneration);
            restart = _state == DysonExtensionDaemonState.Running
                && _runningSha != DysonGortexSettings.DaemonConfigSha(options, Xdg);
        }

        if (restart)
            _ = Task.Run(() => RestartAsync(generation, _life.Token));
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

        return StartGuardedAsync(null, ct);
    }

    /// <summary>Generation of the last intentional stop (test seam for queued restarts).</summary>
    internal int StopGeneration => Volatile.Read(ref _stopGeneration);

    /// <summary>
    /// Start that only runs when no intentional stop happened since <paramref name="generation"/> was read
    /// (checked under the lifecycle lock, so a stop that queued first always wins). Used by queued restarts.
    /// </summary>
    internal Task<VoidResult<string>> StartIfCurrentAsync(int generation, CancellationToken ct) =>
        StartGuardedAsync(generation, ct);

    private Task<VoidResult<string>> StartGuardedAsync(int? generation, CancellationToken ct) => Task.Run(async () =>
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
            if (generation is { } g && g != Volatile.Read(ref _stopGeneration))
                return VoidResult<string>.AsError(StoppedMessage);
            return await StartCoreAsync(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }, CancellationToken.None);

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

    /// <summary>
    /// Intentional stop: <c>gortex daemon stop</c> (10 s), wait 5 s, then kill the process tree. Queued crash or
    /// settings restarts from before this call never start the daemon again.
    /// </summary>
    public Task StopAsync()
    {
        Interlocked.Increment(ref _stopGeneration);
        return Task.Run(async () =>
        {
            await _lifecycle.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync(StopCommandTimeout, ExitWait).ConfigureAwait(false);
            }
            finally
            {
                _lifecycle.Release();
            }
        }, CancellationToken.None);
    }

    /// <summary>App shutdown: the short path (1.25 s stop command, 1 s exit wait, then kill) stays under the 5 s host cap.</summary>
    public async ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _stopGeneration);
        if (!_life.IsCancellationRequested)
            _life.Cancel();
        await Task.Run(async () =>
        {
            // ponytail: a start holding the lock is cancelled by _life; if it has not let go in 250 ms we stop
            // without the lock rather than blow the shutdown budget. Upgrade: a cancellable socket wait.
            var locked = await _lifecycle.WaitAsync(DisposeLockWait).ConfigureAwait(false);
            try
            {
                await StopCoreAsync(DisposeStopCommandTimeout, DisposeExitWait).ConfigureAwait(false);
            }
            finally
            {
                if (locked)
                    _lifecycle.Release();
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops and starts the daemon now (config files rewritten from the enabled list). Used when an untrack failed, so a
    /// disabled folder does not stay tracked. Counts as an intentional stop: queued crash / settings restarts are dropped.
    /// </summary>
    public Task<VoidResult<string>> RestartNowAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _stopGeneration);
        return Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
            try
            {
                await _lifecycle.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return VoidResult<string>.AsError("Gortex daemon restart was cancelled.");
            }

            try
            {
                await StopCoreAsync(StopCommandTimeout, ExitWait).ConfigureAwait(false);
                return await StartCoreAsync(linked.Token).ConfigureAwait(false);
            }
            finally
            {
                _lifecycle.Release();
            }
        }, CancellationToken.None);
    }

    private async Task RestartAsync(int generation, CancellationToken ct)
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
            if (generation != Volatile.Read(ref _stopGeneration))
                return; // stopped on purpose after this restart was queued
            await StopCoreAsync(StopCommandTimeout, ExitWait).ConfigureAwait(false);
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
            if (_workdirs.Count == 0)
                return VoidResult<string>.AsError(NoWorkdirsMessage); // nothing to serve; stay Stopped
            options = _options;
            repos = _workdirs.Values.Select(w => w.Root).Distinct(StringComparer.Ordinal).ToList();
        }

        var binary = _binaryPath();
        if (binary is null || !File.Exists(binary))
            return Fail("Gortex is not installed.");
        var safePath = DysonGortexSettings.CheckLaunchPath(Path.GetFullPath(binary));
        if (safePath.IsError)
            return Fail(safePath.Error);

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
                await KillAsync(process, KillWait).ConfigureAwait(false);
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

    private async Task StopCoreAsync(TimeSpan stopCommandTimeout, TimeSpan exitWait)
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
                await RunCliAsync(["daemon", "stop"], stopCommandTimeout, CancellationToken.None).ConfigureAwait(false);
                using var wait = new CancellationTokenSource(exitWait);
                try
                {
                    await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await KillAsync(process, KillWait).ConfigureAwait(false);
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
        int generation;
        lock (_lock)
        {
            if (!ReferenceEquals(sender, _process) || _stopping)
                return;
            generation = Volatile.Read(ref _stopGeneration);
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
                    await StartIfCurrentAsync(generation, _life.Token).ConfigureAwait(false);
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
            var result = await TrackWithRetryAsync(root, cts.Token).ConfigureAwait(false);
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

    internal enum TrackOutcome { Ready, Retry, Fail }

    /// <summary>
    /// Pure: what a <c>gortex track</c> exit means. 0 = indexed and queryable; 75 = the daemon is still resolving
    /// graph admission (repo_loading / identity_pending), retry shortly; anything else, or null (timed out,
    /// cancelled, could not run) = a real failure.
    /// </summary>
    internal static TrackOutcome ClassifyTrackExit(int? exitCode) => exitCode switch
    {
        0 => TrackOutcome.Ready,
        TrackRetryExitCode => TrackOutcome.Retry,
        _ => TrackOutcome.Fail,
    };

    /// <summary>Pure retry backoff after the n-th (0-based) exit-75 attempt: 1 s, 2 s, 4 s, 8 s, then 15 s.</summary>
    internal static TimeSpan TrackRetryDelay(int attempt)
    {
        var seconds = Math.Pow(2, Math.Clamp(attempt, 0, 10));
        return seconds >= TrackRetryCap.TotalSeconds ? TrackRetryCap : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// <c>gortex track --wait --wait-timeout 600s &lt;root&gt;</c>, retried on exit 75 with backoff while the daemon
    /// runs and the work directory stays enabled (the token is cancelled on remove/stop), 11 minutes in total.
    /// The state stays Tracking throughout; only a non-75 failure or the overall timeout is an error.
    /// </summary>
    private async Task<VoidResult<string>> TrackWithRetryAsync(string root, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            var remaining = TrackTimeout - elapsed.Elapsed;
            var (exitCode, result) = await RunCliCoreAsync(
                    ["track", "--wait", "--wait-timeout", TrackWaitTimeoutArg, root],
                    remaining > TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), ct)
                .ConfigureAwait(false);
            switch (ClassifyTrackExit(exitCode))
            {
                case TrackOutcome.Ready:
                    return VoidResult<string>.Success;
                case TrackOutcome.Fail:
                    return result.IsError ? result : VoidResult<string>.AsError("gortex track failed.");
            }

            var delay = TrackRetryDelay(attempt);
            if (elapsed.Elapsed + delay >= TrackTimeout)
            {
                return VoidResult<string>.AsError(
                    $"Gortex did not accept the folder for indexing within {TrackTimeout.TotalMinutes:0} minutes. {result.Error}".TrimEnd());
            }

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return VoidResult<string>.AsError("gortex track was cancelled.");
            }

            lock (_lock)
            {
                if (_state != DysonExtensionDaemonState.Running)
                    return VoidResult<string>.AsError(StoppedMessage);
            }
        }
    }

    /// <summary>Runs a short-lived <c>gortex</c> CLI child with the daemon env (argument list, no shell).</summary>
    private async Task<VoidResult<string>> RunCliAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct) =>
        (await RunCliCoreAsync(args, timeout, ct).ConfigureAwait(false)).Result;

    /// <summary>Like <see cref="RunCliAsync"/> plus the exit code (null when it timed out, was cancelled or could not run).</summary>
    private async Task<(int? ExitCode, VoidResult<string> Result)> RunCliCoreAsync(
        IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var binary = _binaryPath();
        if (binary is null || !File.Exists(binary))
            return (null, VoidResult<string>.AsError("Gortex is not installed."));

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
                await KillAsync(process, KillWait).ConfigureAwait(false);
                return (null, VoidResult<string>.AsError(ct.IsCancellationRequested
                    ? $"gortex {args[0]} was cancelled."
                    : $"gortex {args[0]} timed out after {timeout.TotalSeconds:0} s."));
            }

            if (process.ExitCode == 0)
                return (0, VoidResult<string>.Success);
            var output = ((await stderr.ConfigureAwait(false)) + "\n" + (await stdout.ConfigureAwait(false))).Trim();
            if (output.Length > 500)
                output = output[^500..];
            return (process.ExitCode,
                VoidResult<string>.AsError($"gortex {args[0]} failed (exit {process.ExitCode}): {output}".TrimEnd(' ', ':')));
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            return (null, VoidResult<string>.AsError($"gortex {args[0]} could not run: {ex.Message}"));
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

    private static async Task KillAsync(Process process, TimeSpan wait)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var waitCts = new CancellationTokenSource(wait);
            await process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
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
