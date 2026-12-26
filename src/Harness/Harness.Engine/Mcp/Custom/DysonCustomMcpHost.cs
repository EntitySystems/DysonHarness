using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;

namespace DysonHarness;

/// <summary>
/// Workdir-scoped custom MCP host: connect / list / call / restart / dispose,
/// gated by <see cref="McpActive"/>. Shared by parent/child sessions via
/// <see cref="DysonCustomMcpHostRegistry"/> refcounting.
/// </summary>
public sealed class DysonCustomMcpHost : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ServerSlot> _servers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<DysonAgentSession, byte> _sessions = new();
    private readonly DysonCustomMcpToolMap _toolMap = new();
    private readonly List<DysonCustomMcpServerStatus> _statuses = [];
    private readonly Dictionary<string, List<DateTimeOffset>> _restartAttempts = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DysonRuntimeExtensionMcpPipeline? _extensions;
    private readonly DysonMcpOAuthService? _oauth;
    private readonly Dictionary<string, DysonMcpAuthUi> _authUi = new(StringComparer.Ordinal);
    // Servers whose silent handler fired before their slot existed (connect finished, tools not listed yet).
    private readonly HashSet<string> _earlyNeedsAuth = new(StringComparer.Ordinal);
    private int _disposed;

    internal static readonly TimeSpan PrepareTimeout = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(10);

    public DysonCustomMcpHost(
        Guid workDirectoryId,
        string workRoot,
        bool mcpActive = true,
        DysonRuntimeExtensionMcpPipeline? extensions = null,
        DysonMcpOAuthService? oauth = null)
    {
        if (workDirectoryId == Guid.Empty)
            throw new ArgumentException("Work directory id is required.", nameof(workDirectoryId));
        ArgumentException.ThrowIfNullOrWhiteSpace(workRoot);

        WorkDirectoryId = workDirectoryId;
        WorkRoot = Path.GetFullPath(workRoot);
        McpActive = mcpActive;
        _extensions = extensions;
        _oauth = oauth;
        PromptUpdater = new DysonCustomMcpPromptUpdater(this);
    }

    public Guid WorkDirectoryId { get; }
    public string WorkRoot { get; }
    public bool McpActive { get; private set; }
    public DysonCustomMcpToolMap ToolMap => _toolMap;
    public DysonCustomMcpPromptUpdater PromptUpdater { get; }

    /// <summary>Raised after a refresh completes (statuses / tools changed).</summary>
    public event Action? Changed;

    public void AttachSession(DysonAgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _sessions[session] = 0;
        ReapplyPipeline(session);
    }

    public void DetachSession(DysonAgentSession session)
    {
        if (session is null)
            return;
        _sessions.TryRemove(session, out _);
    }

    public IReadOnlyList<DysonAgentSession> AttachedSessions =>
        _sessions.Keys.ToArray();

    public IReadOnlyList<DysonCustomMcpServerStatus> GetStatuses()
    {
        DysonCustomMcpServerStatus[] rows;
        lock (_gate)
        {
            rows = _statuses.ToArray();
            // Live sign-in overlay (authorizing / sign-in error / needs a pasted client id); a connected row is clean.
            if (_authUi.Count > 0)
            {
                for (var i = 0; i < rows.Length; i++)
                {
                    if (_authUi.TryGetValue(rows[i].ServerId, out var ui)
                        && (ui.Authorizing || rows[i].State != DysonCustomMcpServerConnectionState.Connected))
                        rows[i] = rows[i].WithAuthUi(ui);
                }
            }
        }

        if (_extensions is null)
            return rows;

        // Notes are live (e.g. indexing progress), so they are read at query time, outside the gate.
        for (var i = 0; i < rows.Length; i++)
        {
            if (rows[i].ExtensionId is { } ext
                && _extensions.FindServer(ext, rows[i].ServerId)?.StatusNote is { } note
                && note(WorkDirectoryId) is { } live)
                rows[i] = rows[i].WithNote(rows[i].Note is { } shadow ? $"{live} {shadow}" : live);
        }

        return rows;
    }

    /// <summary>
    /// Updates in-memory master switch and enqueues a prompt-updater refresh.
    /// Caller persists to DB separately.
    /// </summary>
    public VoidResult<string> SetMcpActive(bool mcpActive)
    {
        if (_disposed != 0)
            return new VoidResult<string>("Custom MCP host is disposed.");

        if (McpActive == mcpActive)
            return VoidResult<string>.Success;

        McpActive = mcpActive;
        PromptUpdater.NotifyMcpActiveChanged();
        return VoidResult<string>.Success;
    }

    /// <summary>Sets (or clears, with null) the live sign-in overlay of one server and raises <see cref="Changed"/>.</summary>
    internal void SetAuthUi(string serverId, DysonMcpAuthUi? ui, bool raise = true)
    {
        lock (_gate)
        {
            if (ui is null)
                _authUi.Remove(serverId);
            else
                _authUi[serverId] = ui;
        }

        if (raise && _disposed == 0)
            RaiseChanged();
    }

    /// <summary>Records the authorization server host a pre-flight just saw, so the UI shows the host the next click would trust.</summary>
    internal void SetAuthorizationServerHost(string serverId, string authorizationServerHost)
    {
        lock (_gate)
        {
            if (_servers.TryGetValue(serverId, out var slot))
                slot.AuthorizationServerHost = authorizationServerHost;
            var i = _statuses.FindIndex(s => string.Equals(s.ServerId, serverId, StringComparison.Ordinal));
            if (i >= 0)
                _statuses[i] = _statuses[i].WithAuthorizationServerHost(authorizationServerHost);
        }

        if (_disposed == 0)
            RaiseChanged();
    }

    // The silent handler of a live client fired (a refresh failed, or the token was revoked): the next call says so
    // and the refresh below reconnects the slot, which then lands in NeedsAuthorization.
    private void OnLiveClientNeedsAuth(string serverId)
    {
        lock (_gate)
        {
            if (_servers.TryGetValue(serverId, out var slot) && slot.Client is not null)
            {
                slot.NeedsAuth = true;
            }
            else
            {
                // No live slot yet: remember it for the slot being built (no refresh now, it would only reconnect in a loop).
                _earlyNeedsAuth.Add(serverId);
                return;
            }
        }

        PromptUpdater.EnqueueRefresh();
    }

    /// <summary>Disposes the live client of one server (sign-out), so it cannot store tokens again after the credential is deleted.</summary>
    internal async Task StopServerClientAsync(string serverId)
    {
        ServerSlot? slot;
        lock (_gate)
            _servers.TryGetValue(serverId, out slot);
        if (slot is not null)
            await DisposeClientAsync(slot).ConfigureAwait(false);
    }

    internal const string SignInHint = "Ask the user to open Work directory settings → MCP servers → Sign in.";

    internal static string NeedsSignInMessage(string serverId) =>
        $"MCP server '{serverId}' needs sign-in. {SignInHint}";

    /// <summary>Forces a reconnect of <paramref name="serverId"/> (null = every server) and resets its crash backoff.</summary>
    public VoidResult<string> RequestRestart(string? serverId = null)
    {
        if (_disposed != 0)
            return new VoidResult<string>("Custom MCP host is disposed.");

        lock (_gate)
        {
            if (serverId is null)
                _restartAttempts.Clear();
            else
                _restartAttempts.Remove(serverId);
        }

        PromptUpdater.NotifyRestartRequested(serverId);
        return VoidResult<string>.Success;
    }

    public bool IsCustomTool(string catalogName) => _toolMap.IsCustomTool(catalogName);

    public async Task<Result<string, string>> CallToolAsync(
        string catalogName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        if (!McpActive)
            return Result<string, string>.AsError("Custom MCP is disabled for this work directory.");

        if (!_toolMap.TryResolve(catalogName, out var serverId, out var remoteName))
        {
            // A server that lost its sign-in dropped its tools from the map; tell the agent why instead of "unknown tool".
            var split = catalogName.IndexOf("__", StringComparison.Ordinal);
            if (split > 0)
            {
                var prefix = catalogName[..split];
                lock (_gate)
                {
                    if (_servers.TryGetValue(prefix, out var needy) && needy.NeedsAuth)
                        return Result<string, string>.AsError(NeedsSignInMessage(prefix));
                }
            }

            return Result<string, string>.AsError($"Unknown custom MCP tool '{catalogName}'.");
        }

        McpClient? client;
        string? extensionId;
        string? inputSchema;
        lock (_gate)
        {
            if (!_servers.TryGetValue(serverId, out var slot))
                return Result<string, string>.AsError($"MCP server '{serverId}' is not connected.");
            if (slot.NeedsAuth)
                return Result<string, string>.AsError(NeedsSignInMessage(serverId));
            client = slot.Client;
            extensionId = slot.Config.ExtensionId;
            // The schema from tools/list is the guard's key allowlist; none found = the guard fails closed.
            inputSchema = slot.CatalogTools.FirstOrDefault(t => string.Equals(t.Name, catalogName, StringComparison.Ordinal))?.InputSchemaJson;
        }

        // Extension servers share one daemon across work directories: every call is checked here, before the client,
        // so a rejected call never reaches the server (plan 558 F1).
        IReadOnlyCollection<string> otherRoots = [];
        if (extensionId is not null)
        {
            otherRoots = OtherEnabledRoots(extensionId);
            var guarded = await Task.Run(
                () => DysonExtensionToolCallGuard.CheckArguments(remoteName, argumentsJson, WorkRoot, otherRoots, inputSchema),
                cancellationToken).ConfigureAwait(false);
            if (guarded.IsError)
                return guarded;
            argumentsJson = guarded.Value;
        }

        if (client is null)
            return Result<string, string>.AsError($"MCP server '{serverId}' is not connected.");

        var result = await DysonCustomMcpClientFactory
            .CallToolAsync(client, remoteName, argumentsJson, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsError)
        {
            // The call is what made the SDK ask for a new sign-in (refresh failed / revoked): say that, not the SDK text.
            lock (_gate)
            {
                if (_servers.TryGetValue(serverId, out var after) && after.NeedsAuth)
                    return Result<string, string>.AsError(NeedsSignInMessage(serverId));
            }
        }

        // A JSON-RPC error response is an ordinary tool error; only a closed transport means the server died.
        if (result.IsError && (result.Exception is IOException or ClientTransportClosedException || client.Completion.IsCompleted))
            MarkCrashed(serverId, client);

        return extensionId is null || otherRoots.Count == 0 ? result : RedactOtherRoots(result, otherRoots);
    }

    /// <summary>Roots of the other work directories the extension is enabled in (its shared server can see them).</summary>
    private IReadOnlyCollection<string> OtherEnabledRoots(string extensionId) =>
        _extensions?.GetEnabledWorkdirs(extensionId)
            .Where(w => w.WorkDirectoryId != WorkDirectoryId)
            .Select(w => w.WorkRoot)
            .ToArray() ?? [];

    private Result<string, string> RedactOtherRoots(Result<string, string> result, IReadOnlyCollection<string> otherRoots) =>
        result.IsError
            ? Result<string, string>.AsError(
                DysonExtensionToolCallGuard.RedactOtherRoots(result.Error, WorkRoot, otherRoots), result.Exception)
            : Result<string, string>.AsValue(
                DysonExtensionToolCallGuard.RedactOtherRoots(result.Value, WorkRoot, otherRoots));

    /// <summary>
    /// Tools of one server for <c>DiscoverCustomMcp</c>: errors for unknown, disabled, not-connected servers and
    /// an inactive host. Never touches a pipeline; returns a snapshot taken under the host gate.
    /// </summary>
    public Result<IReadOnlyList<DysonMcpTool>, string> GetServerTools(string serverId)
    {
        if (!McpActive)
            return Result<IReadOnlyList<DysonMcpTool>, string>.AsError("Custom MCP is disabled for this work directory.");

        lock (_gate)
        {
            var status = _statuses.FirstOrDefault(s => string.Equals(s.ServerId, serverId, StringComparison.Ordinal));
            if (status is null)
                return Result<IReadOnlyList<DysonMcpTool>, string>.AsError(
                    $"Unknown custom MCP '{serverId}'. Call ListCustomMcps.");

            if (status.State == DysonCustomMcpServerConnectionState.Disabled)
                return Result<IReadOnlyList<DysonMcpTool>, string>.AsError(
                    $"MCP server '{serverId}' is disabled in Work Directory settings.");

            if (status.State != DysonCustomMcpServerConnectionState.Connected
                || !_servers.TryGetValue(serverId, out var slot))
                return Result<IReadOnlyList<DysonMcpTool>, string>.AsError(
                    status.State == DysonCustomMcpServerConnectionState.NeedsAuthorization
                        ? $"MCP server '{serverId}' is not connected (state: {status.State}). {SignInHint}"
                        : $"MCP server '{serverId}' is not connected (state: {status.State}).");

            return Result<IReadOnlyList<DysonMcpTool>, string>.AsValue(slot.CatalogTools.ToArray());
        }
    }

    /// <summary>
    /// Merges namespaced custom tools into <paramref name="pipeline"/> (or strips when inactive): every
    /// <see cref="DysonCustomMcpIncludeMode.Include"/> server, plus the Discover servers in
    /// <paramref name="discoveredServerIds"/> (the owning session's active discoveries; null = none).
    /// </summary>
    public void ApplyToPipeline(DysonMcpPipeline pipeline, IReadOnlySet<string>? discoveredServerIds = null)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        StripOwnTools(pipeline);

        if (!McpActive)
            return;

        lock (_gate)
        {
            foreach (var slot in _servers.Values)
            {
                if (!slot.IsConnected || slot.Disabled)
                    continue;

                if (slot.Config.IncludeMode != DysonCustomMcpIncludeMode.Include
                    && discoveredServerIds?.Contains(slot.Config.ServerId) != true)
                    continue;

                foreach (var tool in slot.CatalogTools)
                {
                    if (!pipeline.Tools.ContainsKey(tool.Name))
                        pipeline.Tools[tool.Name] = tool;
                }
            }
        }
    }

    /// <summary>Strips tools present in this host's current tool map.</summary>
    public void StripOwnTools(DysonMcpPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        foreach (var name in _toolMap.ByCatalog.Keys.ToArray())
            pipeline.Tools.Remove(name);
    }

    /// <summary>
    /// Full refresh: reload configs, reconnect (when active), rebuild tool map, merge into sessions, bump generation.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed != 0)
            return;

        if (!McpActive)
        {
            await DisconnectAllAsync().ConfigureAwait(false);
            lock (_gate)
            {
                StripFromAllSessionsLocked();
                _toolMap.Clear();
                RebuildStatusesLocked(loaded: [], connectErrors: []);
            }

            ApplyToAllSessions();
            RaiseChanged();
            return;
        }

        var ensure = DysonCustomMcpConfigLoader.EnsureDirectory(WorkRoot);
        if (ensure.IsError)
        {
            lock (_gate)
            {
                _statuses.Clear();
                _statuses.Add(new DysonCustomMcpServerStatus
                {
                    ServerId = "(root)",
                    State = DysonCustomMcpServerConnectionState.Error,
                    LastError = ensure.Error,
                });
            }

            RaiseChanged();
            return;
        }

        var skipErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        var loaded = DysonCustomMcpConfigLoader.LoadAll(WorkRoot, (id, err) => skipErrors[id] = err);
        if (loaded.IsError)
        {
            lock (_gate)
            {
                _statuses.Clear();
                _statuses.Add(new DysonCustomMcpServerStatus
                {
                    ServerId = "(root)",
                    State = DysonCustomMcpServerConnectionState.Error,
                    LastError = loaded.Error,
                });
            }

            RaiseChanged();
            return;
        }

        // McpActive is true here, so the master switch already keeps extension servers off when it is off.
        var (configs, shadowed) = MergeConfigs(
            loaded.Value,
            _extensions?.GetServerConfigs(WorkDirectoryId, WorkRoot) ?? [],
            skipErrors);
        var restarts = PromptUpdater.TakePendingRestarts();

        // Disconnect servers that disappeared.
        Dictionary<string, ServerSlot> previous;
        lock (_gate)
            previous = new Dictionary<string, ServerSlot>(_servers, StringComparer.Ordinal);

        var desiredIds = new HashSet<string>(
            configs.Select(c => c.ServerId),
            StringComparer.Ordinal);

        foreach (var (id, slot) in previous)
        {
            if (!desiredIds.Contains(id))
            {
                await DisposeClientAsync(slot).ConfigureAwait(false);
                lock (_gate)
                {
                    _servers.Remove(id);
                    _restartAttempts.Remove(id);
                }
            }
        }

        var connectErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, err) in skipErrors)
            connectErrors[id] = err;

        var reserved = new HashSet<string>(StringComparer.Ordinal);
        // Snapshot built-in names from any attached session, else empty (merge still avoids overrides at Apply).
        var sample = _sessions.Keys.FirstOrDefault();
        if (sample is not null)
        {
            foreach (var name in sample.McpPipeline.Tools.Keys)
            {
                if (!_toolMap.IsCustomTool(name))
                    reserved.Add(name);
            }
        }

        var newMap = new DysonCustomMcpToolMap();
        var catalogByServer = new Dictionary<string, List<DysonMcpTool>>(StringComparer.Ordinal);

        foreach (var config in configs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (config.Disabled)
            {
                if (_servers.TryGetValue(config.ServerId, out var disabledSlot))
                {
                    await DisposeClientAsync(disabledSlot).ConfigureAwait(false);
                    lock (_gate)
                        _servers.Remove(config.ServerId);
                }

                lock (_gate)
                {
                    _servers[config.ServerId] = new ServerSlot
                    {
                        Config = config,
                        Disabled = true,
                        CatalogTools = [],
                    };
                }

                catalogByServer[config.ServerId] = [];
                continue;
            }

            var fingerprint = Fingerprint(config);
            var forced = restarts.All || restarts.Ids.Contains(config.ServerId);
            previous.TryGetValue(config.ServerId, out var existing);

            var kept = KeepSlot(existing, config, fingerprint, forced, newMap, reserved);
            if (kept is not null)
            {
                lock (_gate)
                    _servers[config.ServerId] = kept;
                catalogByServer[config.ServerId] = kept.CatalogTools;
                continue;
            }

            if (existing is not null)
            {
                await DisposeClientAsync(existing).ConfigureAwait(false);
                lock (_gate)
                    _servers.Remove(config.ServerId);
            }

            var prepared = await PrepareExtensionAsync(config, cancellationToken).ConfigureAwait(false);
            Result<McpClient, string> connected;
            DateTime? authorizedUntil = null;
            var hasCredential = false;
            string? asHost = null;
            if (prepared.IsError)
            {
                connected = Result<McpClient, string>.AsError(prepared.Error);
            }
            else if (config.OAuth is not null && config.ExtensionId is null && _oauth is not null)
            {
                // Silent: never opens a browser and never registers a client; a needed sign-in becomes NeedsAuthorization.
                lock (_gate)
                    _earlyNeedsAuth.Remove(config.ServerId);
                var silent = await _oauth
                    .ConnectSilentAsync(WorkDirectoryId, config, WorkRoot, () => OnLiveClientNeedsAuth(config.ServerId), cancellationToken)
                    .ConfigureAwait(false);
                authorizedUntil = silent.AuthorizedUntilUtc;
                hasCredential = silent.HasCredential;
                asHost = silent.AuthorizationServerHost;
                lock (_gate)
                {
                    if (silent.NeedsClientId)
                        _authUi[config.ServerId] = new DysonMcpAuthUi(false, null, silent.Error, true);
                    else if (_authUi.TryGetValue(config.ServerId, out var current) && !current.Authorizing)
                        _authUi.Remove(config.ServerId); // a running sign-in keeps its overlay
                }

                if (silent.NeedsAuthorization)
                {
                    lock (_gate)
                    {
                        _servers[config.ServerId] = new ServerSlot
                        {
                            Config = config,
                            Fingerprint = fingerprint,
                            NeedsAuth = true,
                            HasCredential = hasCredential,
                            AuthorizationServerHost = asHost,
                            CatalogTools = [],
                        };
                    }

                    catalogByServer[config.ServerId] = [];
                    continue;
                }

                connected = silent.Client is { } silentClient
                    ? Result<McpClient, string>.AsValue(silentClient)
                    : Result<McpClient, string>.AsError(silent.Error ?? $"Failed to connect MCP server '{config.ServerId}'.");
            }
            else
            {
                // The service's HTTP handler is a test seam (null in production = real sockets, as before).
                connected = await DysonCustomMcpClientFactory
                    .ConnectAsync(config, WorkRoot, null, _oauth?.HttpHandler?.Invoke(), null, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (connected.IsError)
            {
                // An extension slot that fails while coming back from a crash stays in the backoff cycle.
                var retry = existing?.Crashed == true && config.ExtensionId is not null;
                var error = connected.Error;
                lock (_gate)
                {
                    var slot = new ServerSlot
                    {
                        Config = config,
                        Fingerprint = fingerprint,
                        Disabled = false,
                        Crashed = retry,
                        LastError = error,
                        HasCredential = hasCredential,
                        AuthorizationServerHost = asHost,
                        CatalogTools = [],
                    };
                    _servers[config.ServerId] = slot;
                    if (retry)
                        error = ScheduleCrashRestartLocked(slot, error);
                }

                connectErrors[config.ServerId] = error;
                catalogByServer[config.ServerId] = [];
                continue;
            }

            var listed = await DysonCustomMcpClientFactory
                .ListToolsAsync(connected.Value, cancellationToken)
                .ConfigureAwait(false);

            if (listed.IsError)
            {
                connectErrors[config.ServerId] = listed.Error;
                await connected.Value.DisposeAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    _servers[config.ServerId] = new ServerSlot
                    {
                        Config = config,
                        Fingerprint = fingerprint,
                        Disabled = false,
                        LastError = listed.Error,
                        HasCredential = hasCredential,
                        AuthorizationServerHost = asHost,
                        CatalogTools = [],
                    };
                }

                catalogByServer[config.ServerId] = [];
                continue;
            }

            var tools = new List<DysonMcpTool>();
            foreach (var remote in listed.Value)
            {
                var catalogName = DysonCustomMcpToolMap.CatalogName(config.ServerId, remote.Name);
                if (!newMap.TryAdd(config.ServerId, remote.Name, catalogName, reserved))
                {
                    // Collision with built-in or duplicate — skip.
                    continue;
                }

                reserved.Add(catalogName);
                var schema = remote.JsonSchema.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                    ? """{"type":"object","properties":{}}"""
                    : remote.JsonSchema.GetRawText();

                tools.Add(new DysonMcpTool
                {
                    Name = catalogName,
                    Description = string.IsNullOrWhiteSpace(remote.Description)
                        ? $"Custom MCP tool from '{config.ServerId}'."
                        : $"[MCP:{config.ServerId}] {remote.Description}",
                    InputSchemaJson = schema,
                });
            }

            var earlyNeedsAuth = false;
            lock (_gate)
            {
                earlyNeedsAuth = _earlyNeedsAuth.Remove(config.ServerId);
                _servers[config.ServerId] = new ServerSlot
                {
                    Config = config,
                    Fingerprint = fingerprint,
                    Client = connected.Value,
                    Disabled = false,
                    CatalogTools = tools,
                    AuthorizedUntilUtc = authorizedUntil,
                    NeedsAuth = earlyNeedsAuth,
                    HasCredential = hasCredential,
                    AuthorizationServerHost = asHost,
                };
            }

            if (earlyNeedsAuth)
                PromptUpdater.EnqueueRefresh(); // the handler fired while this slot was being built: reconnect once, silently

            WatchForExit(config.ServerId, connected.Value);
            catalogByServer[config.ServerId] = tools;
        }

        lock (_gate)
        {
            StripFromAllSessionsLocked();
            _toolMap.Clear();
            foreach (var (catalog, pair) in newMap.ByCatalog)
                _toolMap.TryAdd(pair.ServerId, pair.RemoteName, catalog, reservedNames: null);

            RebuildStatusesLocked(configs, connectErrors, shadowed);
        }

        ApplyToAllSessions();
        RaiseChanged();
    }

    /// <summary>
    /// Pure merge of <c>.dyson/mcp</c> configs with the extension configs enabled in this work directory. An extension
    /// server wins over a file server (or an unreadable file) with the same id; that id lands in <c>Shadowed</c> with
    /// the reserved message and is removed from <paramref name="skipErrors"/>.
    /// </summary>
    internal static (IReadOnlyList<DysonCustomMcpServerConfig> Configs, IReadOnlyDictionary<string, string> Shadowed) MergeConfigs(
        IReadOnlyList<DysonCustomMcpServerConfig> fileConfigs,
        IReadOnlyList<DysonCustomMcpServerConfig> extensionConfigs,
        IDictionary<string, string> skipErrors)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var merged = new List<DysonCustomMcpServerConfig>(fileConfigs.Count + extensionConfigs.Count);
        var extensions = new List<DysonCustomMcpServerConfig>(extensionConfigs.Count);
        foreach (var ext in extensionConfigs)
        {
            if (owners.TryAdd(ext.ServerId, ext.ExtensionId ?? "unknown"))
                extensions.Add(ext);
        }

        var shadowed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in fileConfigs)
        {
            if (owners.TryGetValue(file.ServerId, out var owner))
                shadowed[file.ServerId] = ReservedMessage(file.ServerId, owner);
            else
                merged.Add(file);
        }

        foreach (var id in skipErrors.Keys.Where(owners.ContainsKey).ToArray())
        {
            shadowed[id] = ReservedMessage(id, owners[id]);
            skipErrors.Remove(id);
        }

        merged.AddRange(extensions);
        return (merged, shadowed);
    }

    private static string ReservedMessage(string serverId, string extensionId) =>
        $"Server id '{serverId}' is reserved by the {extensionId} extension in this work directory.";

    /// <summary>
    /// SHA-256 over what launches the server (transport, command, args, env, cwd, url, headers, owner). Include mode,
    /// Disabled and RawJson formatting are excluded, so they never restart a process.
    /// </summary>
    internal static string Fingerprint(DysonCustomMcpServerConfig config)
    {
        var sb = new StringBuilder();
        void Add(string? value) => sb.Append(value?.Length ?? -1).Append(':').Append(value).Append('\n');

        Add(config.Transport.ToString());
        Add(config.ExtensionId);
        Add(config.Command);
        Add(config.Args.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var arg in config.Args)
            Add(arg);
        Add(config.Env.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (key, value) in config.Env.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            Add(key);
            Add(value);
        }

        Add(config.Cwd);
        Add(config.Url);
        // OAuth settings reconnect the server (a pasted client id, trimmed scopes, a new callback port).
        Add(config.OAuth is null ? "oauth:off" : "oauth:on");
        Add(config.OAuth?.ClientId);
        Add(config.OAuth?.CallbackPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(config.OAuth?.ClientMetadataUrl);
        Add(string.Join(' ', config.OAuth?.Scopes ?? []));
        Add(config.Headers.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (key, value) in config.Headers.OrderBy(kv => kv.Key.ToLowerInvariant(), StringComparer.Ordinal))
        {
            Add(key.ToLowerInvariant());
            Add(value);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>Pure: a slot reconnects when forced, when it has no live client, or when its launch changed.</summary>
    internal static bool NeedsReconnect(string? previousFingerprint, bool previousLive, string fingerprint, bool forced) =>
        forced || !previousLive || !string.Equals(previousFingerprint, fingerprint, StringComparison.Ordinal);

    /// <summary>
    /// Pure crash backoff for extension slots: 2 s, 10 s, 60 s for the attempts inside the 10-minute window, then null
    /// (stop). Attempts older than the window no longer count, so 10 quiet minutes reset it.
    /// </summary>
    internal static TimeSpan? NextRestartDelay(IReadOnlyList<DateTimeOffset> recentAttempts, DateTimeOffset now)
    {
        var count = recentAttempts.Count(a => now - a < RestartWindow);
        return count switch
        {
            0 => TimeSpan.FromSeconds(2),
            1 => TimeSpan.FromSeconds(10),
            2 => TimeSpan.FromSeconds(60),
            _ => null,
        };
    }

    // A live slot with the same launch keeps its client and catalog (no tools/list); a crashed one stays in Error
    // until a restart or a launch change. Returns null when the slot must (re)connect.
    private ServerSlot? KeepSlot(
        ServerSlot? existing,
        DysonCustomMcpServerConfig config,
        string fingerprint,
        bool forced,
        DysonCustomMcpToolMap newMap,
        HashSet<string> reserved)
    {
        if (existing is null || existing.Disabled)
            return null;

        lock (_gate)
        {
            if (existing.Crashed && !forced && existing.Fingerprint == fingerprint)
            {
                return new ServerSlot
                {
                    Config = config,
                    Fingerprint = fingerprint,
                    Crashed = true,
                    LastError = existing.LastError,
                    CatalogTools = [],
                };
            }

            var live = !existing.NeedsAuth
                && (existing.ConnectedForTest
                    || (existing.Client is { } client && !client.Completion.IsCompleted));
            if (NeedsReconnect(existing.Fingerprint, live, fingerprint, forced))
                return null;

            var tools = new List<DysonMcpTool>();
            foreach (var tool in existing.CatalogTools)
            {
                if (!_toolMap.TryResolve(tool.Name, out _, out var remote)
                    || !newMap.TryAdd(config.ServerId, remote, tool.Name, reserved))
                    continue;

                reserved.Add(tool.Name);
                tools.Add(tool);
            }

            return new ServerSlot
            {
                Config = config,
                Fingerprint = fingerprint,
                Client = existing.Client,
                ConnectedForTest = existing.ConnectedForTest,
                AuthorizedUntilUtc = existing.AuthorizedUntilUtc,
                HasCredential = existing.HasCredential,
                AuthorizationServerHost = existing.AuthorizationServerHost,
                CatalogTools = tools,
            };
        }
    }

    private async Task<VoidResult<string>> PrepareExtensionAsync(
        DysonCustomMcpServerConfig config,
        CancellationToken cancellationToken)
    {
        if (config.ExtensionId is null
            || _extensions?.FindServer(config.ExtensionId, config.ServerId)?.PrepareAsync is not { } prepare)
            return VoidResult<string>.Success;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        cts.CancelAfter(PrepareTimeout);
        try
        {
            return await prepare(WorkDirectoryId, WorkRoot, cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new VoidResult<string>(
                $"Preparing MCP server '{config.ServerId}' timed out after {PrepareTimeout.TotalSeconds:0} s.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Extension code is a trust boundary: a throw becomes the slot error.
            return new VoidResult<string>($"Preparing MCP server '{config.ServerId}' failed: {ex.Message}");
        }
    }

    private void WatchForExit(string serverId, McpClient client) =>
        _ = client.Completion.ContinueWith(
            _ => MarkCrashed(serverId, client),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    /// <summary>
    /// The client of <paramref name="serverId"/> died (process exited / transport closed). No-op when that client is no
    /// longer the slot's (refresh or dispose already replaced it). The slot goes to Error and a refresh strips its
    /// tools; extension slots then restart with <see cref="NextRestartDelay"/>, file slots wait for a manual restart.
    /// </summary>
    private void MarkCrashed(string serverId, McpClient client)
    {
        lock (_gate)
        {
            if (_disposed != 0
                || !_servers.TryGetValue(serverId, out var slot)
                || !ReferenceEquals(slot.Client, client))
                return;

            slot.Client = null;
            slot.Crashed = true;
            slot.LastError = slot.Config.ExtensionId is null
                ? "Process exited."
                : ScheduleCrashRestartLocked(slot, "Process exited.");
        }

        _ = DisposeQuietlyAsync(client);
        PromptUpdater.EnqueueRefresh();
    }

    // Records a restart attempt and schedules it per NextRestartDelay; returns the slot error to show.
    private string ScheduleCrashRestartLocked(ServerSlot slot, string error)
    {
        var serverId = slot.Config.ServerId;
        var now = DateTimeOffset.UtcNow;
        if (!_restartAttempts.TryGetValue(serverId, out var attempts))
            _restartAttempts[serverId] = attempts = [];
        attempts.RemoveAll(a => now - a >= RestartWindow);

        if (NextRestartDelay(attempts, now) is not { } delay)
        {
            slot.LastError = $"{error} Stopped after repeated crashes; use Restart.";
            return slot.LastError;
        }

        attempts.Add(now);
        _ = RestartAfterAsync(serverId, delay, _lifetime.Token);
        return error;
    }

    private async Task RestartAfterAsync(string serverId, TimeSpan delay, CancellationToken lifetime)
    {
        try
        {
            await Task.Delay(delay, lifetime).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Not RequestRestart: that resets the backoff, which only a user restart should do.
        if (_disposed == 0)
            PromptUpdater.NotifyRestartRequested(serverId);
    }

    private static async Task DisposeQuietlyAsync(McpClient client)
    {
        try
        {
            await client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best-effort dispose of a dead client.
        }
    }

    // StripOwnTools reads the current map, so names of removed servers/tools must leave pipelines before the
    // map is cleared or replaced; ApplyToAllSessions then re-adds the current set.
    private void StripFromAllSessionsLocked()
    {
        foreach (var session in _sessions.Keys.ToArray())
            StripOwnTools(session.McpPipeline);
    }

    internal void ApplyToAllSessions()
    {
        foreach (var session in _sessions.Keys.ToArray())
            ReapplyTo(session);
    }

    /// <summary>
    /// Rebuilds the custom/plugin part of one session's catalog from its own active discovered set, re-running
    /// the structural gates, the denylist and the mode catalog, then bumps the prompt-cache generation.
    /// </summary>
    internal void ReapplyTo(DysonAgentSession session)
    {
        ReapplyPipeline(session);
        session.BumpSystemPromptGeneration();
    }

    // ponytail: McpPipeline.Tools is a plain Dictionary written here from refresh threads and from the session's
    // own request boundary, unsynchronized (pre-existing race, plan 554 §12). Upgrade: per-session pipeline lock or
    // build-then-swap.
    private void ReapplyPipeline(DysonAgentSession session)
    {
        // Rebuild dynamic precedence deterministically: custom MCP before managed plugin MCP.
        session.Config.PluginMcpHost?.StripOwnTools(session.McpPipeline);
        StripOwnTools(session.McpPipeline);
        DysonSessionToolsetBuilder.ReapplyDisabledTools(
            session.McpPipeline,
            session.Config,
            session.Mode,
            session.ResolveModelSlugId(),
            session.DiscoveredCustomMcpServerIds);
    }

    /// <summary>Test seam: registers a server slot (no client) with its tools and status, as if connected.</summary>
    internal void SetSlotForTest(
        DysonCustomMcpServerConfig config,
        IReadOnlyList<DysonMcpTool> tools,
        bool connected = true,
        string? lastError = null)
    {
        lock (_gate)
        {
            _servers[config.ServerId] = new ServerSlot
            {
                Config = config,
                Fingerprint = Fingerprint(config),
                Disabled = config.Disabled,
                ConnectedForTest = connected && !config.Disabled,
                LastError = lastError,
                CatalogTools = [.. tools],
            };
            foreach (var tool in tools)
                _toolMap.TryAdd(config.ServerId, tool.Name[(tool.Name.IndexOf("__", StringComparison.Ordinal) + 2)..], tool.Name, reservedNames: null);
            RebuildStatusesLocked([.. _servers.Values.Select(s => s.Config)], connectErrors: []);
        }
    }

    private void RebuildStatusesLocked(
        IReadOnlyList<DysonCustomMcpServerConfig> loaded,
        Dictionary<string, string> connectErrors,
        IReadOnlyDictionary<string, string>? shadowed = null)
    {
        _statuses.Clear();
        shadowed ??= new Dictionary<string, string>();

        foreach (var config in loaded)
        {
            _servers.TryGetValue(config.ServerId, out var slot);
            var err = connectErrors.GetValueOrDefault(config.ServerId) ?? slot?.LastError;
            DysonCustomMcpServerConnectionState state;
            if (config.Disabled)
                state = DysonCustomMcpServerConnectionState.Disabled;
            else if (slot?.NeedsAuth == true && string.IsNullOrEmpty(err))
                state = DysonCustomMcpServerConnectionState.NeedsAuthorization;
            else if (!string.IsNullOrEmpty(err))
                state = DysonCustomMcpServerConnectionState.Error;
            else if (slot?.IsConnected == true)
                state = DysonCustomMcpServerConnectionState.Connected;
            else
                state = DysonCustomMcpServerConnectionState.Disconnected;

            _statuses.Add(new DysonCustomMcpServerStatus
            {
                ServerId = config.ServerId,
                Transport = config.Transport,
                State = state,
                Disabled = config.Disabled,
                IncludeMode = config.IncludeMode,
                ToolCount = slot?.CatalogTools.Count ?? 0,
                LastError = err,
                ExtensionId = config.ExtensionId,
                // One row per id: a shadowed .dyson/mcp file server shows up as a note on the extension row.
                Note = config.ExtensionId is not null ? shadowed.GetValueOrDefault(config.ServerId) : null,
                Auth = AuthKindOf(config),
                AuthorizedUntilUtc = state == DysonCustomMcpServerConnectionState.Connected ? slot?.AuthorizedUntilUtc : null,
                HasCredential = slot?.HasCredential == true,
                EndpointHost = config.Transport != DysonCustomMcpTransportKind.Stdio && Uri.TryCreate(config.Url, UriKind.Absolute, out var endpointUri)
                    ? endpointUri.IdnHost
                    : null,
                AuthorizationServerHost = slot?.AuthorizationServerHost,
            });
        }

        foreach (var (id, err) in connectErrors)
        {
            if (_statuses.Any(s => s.ServerId == id))
                continue;

            _statuses.Add(new DysonCustomMcpServerStatus
            {
                ServerId = id,
                State = DysonCustomMcpServerConnectionState.Error,
                LastError = err,
            });
        }
    }

    // OAuth stays OAuth with any header that is not Authorization (the loader only drops OAuth for Authorization or plain remote http).
    private static DysonCustomMcpAuthKind AuthKindOf(DysonCustomMcpServerConfig config) =>
        config.Transport == DysonCustomMcpTransportKind.Stdio
            ? DysonCustomMcpAuthKind.None
            : config.OAuth is not null
                ? DysonCustomMcpAuthKind.OAuth
                : config.Headers.Count > 0 ? DysonCustomMcpAuthKind.Header : DysonCustomMcpAuthKind.None;

    private async Task DisconnectAllAsync()
    {
        List<ServerSlot> slots;
        lock (_gate)
        {
            slots = _servers.Values.ToList();
            _servers.Clear();
        }

        foreach (var slot in slots)
            await DisposeClientAsync(slot).ConfigureAwait(false);
    }

    private async Task DisposeClientAsync(ServerSlot slot)
    {
        // Detach first, so the exit watcher sees an intentional dispose, not a crash.
        McpClient? client;
        lock (_gate)
        {
            client = slot.Client;
            slot.Client = null;
        }

        if (client is not null)
            await DisposeQuietlyAsync(client).ConfigureAwait(false);
    }

    private void RaiseChanged()
    {
        Changed?.Invoke();
        _extensions?.OnHostChanged(WorkDirectoryId);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _lifetime.Cancel();
        await PromptUpdater.DisposeAsync().ConfigureAwait(false);
        await DisconnectAllAsync().ConfigureAwait(false);
        _sessions.Clear();
        _toolMap.Clear();
    }

    private sealed class ServerSlot
    {
        public DysonCustomMcpServerConfig Config { get; init; } = null!;
        public string? Fingerprint { get; init; }
        public McpClient? Client { get; set; }
        public bool ConnectedForTest { get; init; }
        public bool IsConnected => Client is not null || ConnectedForTest;
        public bool Disabled { get; init; }
        public bool Crashed { get; set; }
        /// <summary>The silent connect needed the user to sign in (no client, no tools).</summary>
        public bool NeedsAuth { get; set; }
        public DateTime? AuthorizedUntilUtc { get; init; }
        public bool HasCredential { get; init; }
        public string? AuthorizationServerHost { get; set; }
        public string? LastError { get; set; }
        public List<DysonMcpTool> CatalogTools { get; init; } = [];
    }
}

/// <summary>Process-wide workdir-scoped retain/release for <see cref="DysonCustomMcpHost"/>.</summary>
public static class DysonCustomMcpHostRegistry
{
    private static readonly ConcurrentDictionary<Guid, Entry> Entries = new();
    // Retain and Release-to-zero must be atomic: a Release that drops to zero must not leave a disposed host to a concurrent Retain.
    private static readonly object Gate = new();

    /// <summary>
    /// Set once at startup (Local mode); hosts created by <see cref="Retain"/> merge its extension servers.
    /// ponytail: process-wide, like the registry itself.
    /// </summary>
    public static DysonRuntimeExtensionMcpPipeline? ExtensionPipeline { get; set; }

    /// <summary>
    /// Set once at startup (Local mode); hosts created by <see cref="Retain"/> use it for OAuth http servers. Null = OAuth off.
    /// ponytail: process-wide so every Retain caller reaches the host without a signature change.
    /// </summary>
    public static DysonMcpOAuthService? OAuth { get; set; }

    public static DysonCustomMcpHost Retain(Guid workDirectoryId, string workRoot, bool mcpActive = true)
    {
        if (workDirectoryId == Guid.Empty)
            throw new ArgumentException("Work directory id is required.", nameof(workDirectoryId));
        ArgumentException.ThrowIfNullOrWhiteSpace(workRoot);

        lock (Gate)
        {
            var entry = Entries.GetOrAdd(workDirectoryId, id => new Entry(id, workRoot, mcpActive));
            entry.RefCount++;
            return entry.Host;
        }
    }

    public static async Task ReleaseAsync(Guid workDirectoryId)
    {
        Entry? removed = null;
        lock (Gate)
        {
            if (!Entries.TryGetValue(workDirectoryId, out var entry))
                return;
            if (--entry.RefCount > 0)
                return;
            Entries.TryRemove(workDirectoryId, out removed);
        }

        // Disposed outside the lock: a new Retain already creates a fresh host.
        if (removed is not null)
            await removed.Host.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>App shutdown: disposes every host (so every stdio child exits) and empties the registry.</summary>
    public static Task DisposeAllAsync()
    {
        var hosts = new List<DysonCustomMcpHost>();
        lock (Gate)
        {
            foreach (var id in Entries.Keys.ToArray())
            {
                if (Entries.TryRemove(id, out var entry))
                    hosts.Add(entry.Host);
            }
        }

        // Concurrently: each dispose waits for its stdio children to exit.
        return Task.WhenAll(hosts.Select(h => h.DisposeAsync().AsTask()));
    }

    public static bool TryGet(Guid workDirectoryId, out DysonCustomMcpHost? host)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(workDirectoryId, out var entry))
            {
                host = entry.Host;
                return true;
            }
        }

        host = null;
        return false;
    }

    private sealed class Entry(Guid workDirectoryId, string workRoot, bool mcpActive)
    {
        public DysonCustomMcpHost Host { get; } = new(workDirectoryId, workRoot, mcpActive, ExtensionPipeline, OAuth);
        public int RefCount;
    }
}
