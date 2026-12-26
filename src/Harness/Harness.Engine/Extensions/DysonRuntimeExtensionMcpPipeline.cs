namespace DysonHarness;

/// <summary>
/// Extension-facing MCP API: extensions register servers, then enable them per work directory. The work directory's
/// <see cref="DysonCustomMcpHost"/> merges <see cref="GetServerConfigs"/> with its <c>.dyson/mcp</c> files, so include
/// mode, ListCustomMcps / DiscoverCustomMcp, the tool policy and the mode catalog apply unchanged.
/// <c>startNow</c> takes a registry hold so the servers run with no session open, until disable / unregister / dispose.
/// </summary>
public sealed class DysonRuntimeExtensionMcpPipeline : IAsyncDisposable
{
    private static readonly TimeSpan RefreshWaitCap = TimeSpan.FromSeconds(10);

    // _gate guards the in-memory maps (read from host refresh threads); _ops serializes the async enable / disable /
    // unregister / dispose work so a hold is never released before it was retained.
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ops = new(1, 1);
    private readonly Dictionary<string, DysonExtensionMcpServer[]> _servers = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Extension, Guid WorkDirectoryId), DysonExtensionWorkdir> _enabled = [];
    private readonly HashSet<(string Extension, Guid WorkDirectoryId)> _holds = [];

    /// <summary>Raised on register / enable / disable and when a host of an enabled work directory changes.</summary>
    public event Action? Changed;

    /// <summary>
    /// Registers (or replaces) the servers of <paramref name="extensionName"/> and refreshes the live hosts where it
    /// is enabled. Ids follow <see cref="DysonCustomMcpConfigLoader.ValidateServerId"/> and are unique across extensions.
    /// </summary>
    public VoidResult<string> RegisterMcp(string extensionName, params DysonExtensionMcpServer[] servers)
    {
        if (string.IsNullOrWhiteSpace(extensionName))
            return new VoidResult<string>("Extension name is required.");
        if (servers is null || servers.Length == 0)
            return new VoidResult<string>($"Extension '{extensionName}' registered no MCP servers.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in servers)
        {
            if (server is null)
                return new VoidResult<string>($"Extension '{extensionName}' registered a null MCP server.");

            var check = DysonCustomMcpConfigLoader.ValidateServerId(server.ServerId);
            if (check.IsError)
                return new VoidResult<string>($"Extension '{extensionName}': {check.Error}");
            if (server.ServerId != server.ServerId.Trim())
                return new VoidResult<string>($"Extension '{extensionName}': server id '{server.ServerId}' has surrounding whitespace.");
            if (!ids.Add(server.ServerId))
                return new VoidResult<string>($"Extension '{extensionName}' registered server id '{server.ServerId}' twice.");
        }

        Guid[] live;
        lock (_gate)
        {
            foreach (var (other, registered) in _servers)
            {
                if (other == extensionName)
                    continue;
                var clash = registered.FirstOrDefault(s => ids.Contains(s.ServerId));
                if (clash is not null)
                    return new VoidResult<string>(
                        $"Server id '{clash.ServerId}' is already registered by the {other} extension.");
            }

            _servers[extensionName] = [.. servers];
            live = EnabledWorkdirIdsLocked(extensionName);
        }

        EnqueueRefresh(live);
        RaiseChanged();
        return VoidResult<string>.Success;
    }

    /// <summary>Drops the servers and every work-directory record and hold of the extension; waits for the host refreshes (10 s cap).</summary>
    public Task UnregisterMcpAsync(string extensionName) => Task.Run(async () =>
    {
        await _ops.WaitAsync().ConfigureAwait(false);
        try
        {
            Guid[] workdirs;
            Guid[] holds;
            lock (_gate)
            {
                var removed = _servers.Remove(extensionName);
                workdirs = EnabledWorkdirIdsLocked(extensionName);
                foreach (var id in workdirs)
                    _enabled.Remove((extensionName, id));
                holds = [.. _holds.Where(h => h.Extension == extensionName).Select(h => h.WorkDirectoryId)];
                _holds.RemoveWhere(h => h.Extension == extensionName);
                if (!removed && workdirs.Length == 0 && holds.Length == 0)
                    return;
            }

            await RefreshAndWaitAsync(workdirs).ConfigureAwait(false);
            foreach (var id in holds)
                await DysonCustomMcpHostRegistry.ReleaseAsync(id).ConfigureAwait(false);
        }
        finally
        {
            _ops.Release();
        }

        RaiseChanged();
    });

    /// <summary>
    /// Records the extension as enabled in <paramref name="workdir"/> (idempotent; a repeat only updates the include
    /// mode) and refreshes a live host. <paramref name="startNow"/> also takes a host hold so the servers start now.
    /// </summary>
    public Task<VoidResult<string>> EnableForWorkdirAsync(
        string extensionName,
        DysonExtensionWorkdir workdir,
        bool startNow,
        CancellationToken ct) => Task.Run(async () =>
    {
        if (workdir is null || workdir.WorkDirectoryId == Guid.Empty || string.IsNullOrWhiteSpace(workdir.WorkRoot))
            return new VoidResult<string>("A work directory id and root are required.");

        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = (extensionName, workdir.WorkDirectoryId);
            bool takeHold;
            lock (_gate)
            {
                if (!_servers.ContainsKey(extensionName))
                    return new VoidResult<string>($"Extension '{extensionName}' has no registered MCP servers.");

                _enabled[key] = workdir;
                takeHold = startNow && _holds.Add(key);
            }

            if (takeHold)
            {
                // Mirrors the session / settings-modal retain path.
                var host = DysonCustomMcpHostRegistry.Retain(workdir.WorkDirectoryId, workdir.WorkRoot, workdir.McpActive);
                if (host.McpActive != workdir.McpActive)
                    host.SetMcpActive(workdir.McpActive);
                host.PromptUpdater.StartWatcher();
                host.PromptUpdater.EnqueueRefresh();
            }
            else
            {
                EnqueueRefresh([workdir.WorkDirectoryId]);
            }
        }
        finally
        {
            _ops.Release();
        }

        RaiseChanged();
        return VoidResult<string>.Success;
    }, ct);

    /// <summary>Removes the record, refreshes the live host (10 s cap) so the slot and its tools go, then releases the hold.</summary>
    public Task<VoidResult<string>> DisableForWorkdirAsync(
        string extensionName,
        Guid workDirectoryId,
        CancellationToken ct) => Task.Run(async () =>
    {
        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = (extensionName, workDirectoryId);
            bool hadHold;
            lock (_gate)
            {
                if (!_enabled.Remove(key))
                    return VoidResult<string>.Success;
                hadHold = _holds.Remove(key);
            }

            await RefreshAndWaitAsync([workDirectoryId]).ConfigureAwait(false);
            if (hadHold)
                await DysonCustomMcpHostRegistry.ReleaseAsync(workDirectoryId).ConfigureAwait(false);
        }
        finally
        {
            _ops.Release();
        }

        RaiseChanged();
        return VoidResult<string>.Success;
    }, ct);

    public bool IsEnabled(string extensionName, Guid workDirectoryId)
    {
        lock (_gate)
            return _enabled.ContainsKey((extensionName, workDirectoryId));
    }

    public IReadOnlyList<DysonExtensionWorkdir> GetEnabledWorkdirs(string extensionName)
    {
        lock (_gate)
            return [.. _enabled.Where(kv => kv.Key.Extension == extensionName).Select(kv => kv.Value)];
    }

    /// <summary>One row per enabled work directory × registered server, from the live host statuses.</summary>
    public IReadOnlyList<DysonExtensionMcpWorkdirStatus> GetStatuses(string extensionName)
    {
        DysonExtensionMcpServer[] servers;
        Guid[] workdirs;
        lock (_gate)
        {
            if (!_servers.TryGetValue(extensionName, out var registered))
                return [];
            servers = registered;
            workdirs = EnabledWorkdirIdsLocked(extensionName);
        }

        var rows = new List<DysonExtensionMcpWorkdirStatus>(servers.Length * workdirs.Length);
        foreach (var wd in workdirs)
        {
            DysonCustomMcpHostRegistry.TryGet(wd, out var host);
            var statuses = host?.GetStatuses() ?? [];
            var sessions = host?.AttachedSessions.Count ?? 0;
            foreach (var server in servers)
            {
                var note = server.StatusNote?.Invoke(wd);
                var status = statuses.FirstOrDefault(s =>
                    s.ServerId == server.ServerId && s.ExtensionId == extensionName);
                rows.Add(host is null
                    ? new(wd, server.ServerId, null, 0, null, 0, note)
                    : status is null
                        ? new(wd, server.ServerId, DysonCustomMcpServerConnectionState.Disconnected, 0,
                            host.McpActive ? null : "Custom MCP is off for this work directory.", sessions, note)
                        : new(wd, server.ServerId, status.State, status.ToolCount, status.LastError, sessions, note));
            }
        }

        return rows;
    }

    /// <summary>Sessions attached to the live host of the work directory; 0 when none is live.</summary>
    public int GetAttachedSessionCount(Guid workDirectoryId) =>
        DysonCustomMcpHostRegistry.TryGet(workDirectoryId, out var host) && host is not null
            ? host.AttachedSessions.Count
            : 0;

    /// <summary>Forces a reconnect of the extension's servers in the work directory (resets their crash backoff).</summary>
    public VoidResult<string> RequestRestart(string extensionName, Guid workDirectoryId)
    {
        DysonExtensionMcpServer[] servers;
        lock (_gate)
        {
            if (!_enabled.ContainsKey((extensionName, workDirectoryId))
                || !_servers.TryGetValue(extensionName, out var registered))
                return new VoidResult<string>($"Extension '{extensionName}' is not enabled in this work directory.");
            servers = registered;
        }

        if (!DysonCustomMcpHostRegistry.TryGet(workDirectoryId, out var host) || host is null)
            return new VoidResult<string>($"Extension '{extensionName}' is not running in this work directory.");

        foreach (var server in servers)
        {
            var restarted = host.RequestRestart(server.ServerId);
            if (restarted.IsError)
                return restarted;
        }

        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Host refresh source: the enabled extension servers of the work directory, launched for <paramref name="workRoot"/>
    /// with the include mode of their record.
    /// </summary>
    internal IReadOnlyList<DysonCustomMcpServerConfig> GetServerConfigs(Guid workDirectoryId, string workRoot)
    {
        List<(string Extension, DysonExtensionMcpServer Server, DysonCustomMcpIncludeMode Mode)> enabled = [];
        lock (_gate)
        {
            foreach (var ((extension, wd), workdir) in _enabled)
            {
                if (wd != workDirectoryId || !_servers.TryGetValue(extension, out var servers))
                    continue;
                foreach (var server in servers)
                    enabled.Add((extension, server, workdir.IncludeMode));
            }
        }

        var configs = new List<DysonCustomMcpServerConfig>(enabled.Count);
        foreach (var (extension, server, mode) in enabled.OrderBy(e => e.Server.ServerId, StringComparer.Ordinal))
        {
            DysonMcpClientConnectionOptions launch;
            try
            {
                launch = server.BuildLaunch(workRoot);
            }
            catch (Exception ex)
            {
                // ponytail: a throwing launch builder drops that server from this refresh (logged only) instead of
                // failing the whole host refresh; upgrade = surface it as the slot error.
                System.Diagnostics.Debug.WriteLine($"Extension '{extension}' BuildLaunch failed: {ex.Message}");
                continue;
            }

            configs.Add(new DysonCustomMcpServerConfig
            {
                ServerId = server.ServerId,
                ExtensionId = extension,
                Transport = launch.Transport,
                IncludeMode = mode,
                Command = launch.Command,
                Args = launch.Args,
                Env = launch.Env,
                Cwd = launch.Cwd,
                Url = launch.Url,
                Headers = launch.Headers,
            });
        }

        return configs;
    }

    internal DysonExtensionMcpServer? FindServer(string extensionName, string serverId)
    {
        lock (_gate)
            return _servers.TryGetValue(extensionName, out var servers)
                ? servers.FirstOrDefault(s => s.ServerId == serverId)
                : null;
    }

    /// <summary>Host <c>Changed</c> hook: re-raised when the extension is enabled in that work directory.</summary>
    internal void OnHostChanged(Guid workDirectoryId)
    {
        bool affected;
        lock (_gate)
            affected = _enabled.Keys.Any(k => k.WorkDirectoryId == workDirectoryId);
        if (affected)
            RaiseChanged();
    }

    /// <summary>Releases every hold (app shutdown).</summary>
    public async ValueTask DisposeAsync()
    {
        await _ops.WaitAsync().ConfigureAwait(false);
        try
        {
            Guid[] holds;
            lock (_gate)
            {
                holds = [.. _holds.Select(h => h.WorkDirectoryId)];
                _holds.Clear();
            }

            foreach (var id in holds)
                await DysonCustomMcpHostRegistry.ReleaseAsync(id).ConfigureAwait(false);
        }
        finally
        {
            _ops.Release();
        }
    }

    private Guid[] EnabledWorkdirIdsLocked(string extensionName) =>
        [.. _enabled.Keys.Where(k => k.Extension == extensionName).Select(k => k.WorkDirectoryId)];

    private static void EnqueueRefresh(IEnumerable<Guid> workdirs)
    {
        foreach (var id in workdirs)
        {
            if (DysonCustomMcpHostRegistry.TryGet(id, out var host))
                host?.PromptUpdater.EnqueueRefresh();
        }
    }

    private static Task RefreshAndWaitAsync(IEnumerable<Guid> workdirs) =>
        Task.WhenAll(workdirs
            .Select(id => DysonCustomMcpHostRegistry.TryGet(id, out var host) ? host : null)
            .OfType<DysonCustomMcpHost>()
            .Select(h => h.PromptUpdater.RefreshAndWaitAsync(RefreshWaitCap)));

    private void RaiseChanged() => Changed?.Invoke();
}
