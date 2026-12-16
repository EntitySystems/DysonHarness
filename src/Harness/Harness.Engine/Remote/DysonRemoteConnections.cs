namespace DysonHarness;

/// <summary>
/// Singleton (per remote app) connection registry: connections per device (max 3), subscription leases per
/// connection (max 10), ordered pushes, and revocation (<c>Revoked()</c> then abort). Subscribes once to
/// <see cref="DysonRemoteAccessChangedEvent"/> and drops that subscription on dispose. With a <see cref="DysonDesktopPresence"/>
/// every connection gets <c>DesktopActive(bool)</c> (C46) on connect and on each change, subscribed or not.
/// ponytail: ceiling = in-memory, single process; upgrade path = a shared store if the hub is ever scaled out.
/// </summary>
public sealed class DysonRemoteConnections : IDisposable
{
    public const int MaxConnectionsPerDevice = 3;
    public const int MaxSubscriptionsPerConnection = 10;

    // The transport flushes asynchronously; aborting right after the write could drop Revoked().
    private const int RevokeFlushDelayMs = 100;
    private const int RevokeSendTimeoutMs = 1000;

    private readonly IDisposable? _busSubscription;
    private readonly DysonDesktopPresence? _presence;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    // Revocation is permanent: remembering ids closes the race where a token validated just before the revoke
    // event registers its connection just after it. ponytail: grows by one Guid per revoked device per process.
    private readonly HashSet<Guid> _revoked = [];
    private bool _disposed;

    public DysonRemoteConnections(DysonMessageBus? bus = null, DysonDesktopPresence? presence = null)
    {
        if (presence is not null)
        {
            _presence = presence;
            presence.Changed += OnDesktopChanged;
        }

        if (bus is null)
            return;

        var subscribed = bus.Subscribe<DysonRemoteAccessChangedEvent>(
            DysonBusScopes.Subject(DysonSubjects.Local),
            e => OnAccessChanged(e));
        // Without this subscription a revoked device would keep its open connection: fail loudly.
        if (subscribed.IsError)
            throw new InvalidOperationException("Remote hub could not subscribe to revocations: " + subscribed.Error);
        _busSubscription = subscribed.Value;
    }

    /// <summary>Registers a connection. False when the device already has <see cref="MaxConnectionsPerDevice"/>.</summary>
    public bool TryAdd(IDysonRemotePeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var deviceId = peer.Caller.DeviceId;
        lock (_gate)
        {
            if (_disposed || _revoked.Contains(deviceId)
                || _entries.Values.Count(e => e.DeviceId == deviceId) >= MaxConnectionsPerDevice)
                return false;
            var entry = _entries[peer.ConnectionId] = new Entry(peer.ConnectionId, deviceId, peer);
            // Queued under _gate so a concurrent transition broadcast cannot be ordered before this connect-time value.
            if (_presence is not null)
                _ = Send(entry, "DesktopActive", _presence.IsActive);
            return true;
        }
    }

    /// <summary>Forgets the connection and disposes its subscription leases.</summary>
    public void Remove(string connectionId)
    {
        IDisposable[] leases;
        lock (_gate)
        {
            if (!_entries.Remove(connectionId, out var entry))
                return;
            leases = [.. entry.Subscriptions.Values];
            entry.Subscriptions.Clear();
        }

        DisposeAll(leases);
    }

    /// <summary>Idempotent per session; at most <see cref="MaxSubscriptionsPerConnection"/> per connection.</summary>
    public async Task<VoidResult<string>> SubscribeAsync(
        string connectionId,
        Guid sessionId,
        DysonRemoteSessionFacade facade,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(facade);
        Guid deviceId;

        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(connectionId, out entry))
                return VoidResult<string>.AsError(ClosedError);
            deviceId = entry.DeviceId;
            if (entry.Subscriptions.ContainsKey(sessionId))
                return VoidResult<string>.Success;
            if (entry.Subscriptions.Count >= MaxSubscriptionsPerConnection)
                return VoidResult<string>.AsError($"At most {MaxSubscriptionsPerConnection} subscriptions per connection.");
        }

        // Callbacks run on engine threads: queue the send, never wait for it.
        var leased = await facade.SubscribeSessionAsync(
            sessionId,
            (id, turn) => _ = Send(entry, "TurnUpserted", id, turn),
            (id, status) => _ = Send(entry, "SessionStatus", id, status),
            cancellationToken,
            deviceId).ConfigureAwait(false);
        if (leased.IsError)
            return VoidResult<string>.AsError(leased.Error);

        // Meta roots also get the agents/plans panel feed (no-op lease otherwise); one combined lease per session.
        var panel = await facade.SubscribeMetaPanelAsync(
            sessionId,
            (id, agents) => _ = Send(entry, "MetaAgentsChanged", id, agents),
            (workDirectoryId, plans) => _ = Send(entry, "PlansChanged", workDirectoryId, plans),
            cancellationToken,
            (workDirectoryId, files) => _ = Send(entry, "ScratchChanged", workDirectoryId, files),
            (id, hud) => _ = Send(entry, "MetaHudChanged", id, (object?)hud),
            deviceId).ConfigureAwait(false);
        // A panel failure only means no panel feed: the conversation subscription still stands.
        var combined = new CombinedLease(leased.Value, panel.IsError ? NoPanelLease.Instance : panel.Value);
        bool closed;
        lock (_gate)
        {
            closed = !_entries.ContainsKey(connectionId);
            if (!closed && entry.Subscriptions.TryAdd(sessionId, combined))
                return VoidResult<string>.Success;
        }

        // Connection went away while subscribing, or a duplicate won the race: release the extra lease.
        combined.Dispose();
        return closed ? VoidResult<string>.AsError(ClosedError) : VoidResult<string>.Success;
    }

    public void Unsubscribe(string connectionId, Guid sessionId)
    {
        IDisposable? lease = null;
        lock (_gate)
        {
            if (_entries.TryGetValue(connectionId, out var entry))
                entry.Subscriptions.Remove(sessionId, out lease);
        }

        lease?.Dispose();
    }

    public void Dispose()
    {
        _busSubscription?.Dispose();
        if (_presence is not null)
            _presence.Changed -= OnDesktopChanged;
        IDisposable[] leases;
        lock (_gate)
        {
            _disposed = true;
            leases = [.. _entries.Values.SelectMany(e => e.Subscriptions.Values)];
            _entries.Clear();
        }

        DisposeAll(leases);
    }

    private const string ClosedError = "Connection is closed.";

    private void OnDesktopChanged(bool active)
    {
        // Read the current value, not the event arg: two racing transitions cannot leave a stale last push.
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
                _ = Send(entry, "DesktopActive", _presence!.IsActive);
        }
    }

    private void OnAccessChanged(DysonRemoteAccessChangedEvent change)
    {
        if (change.RevokedDeviceIds is not { Count: > 0 } revoked)
            return;

        Entry[] targets;
        lock (_gate)
        {
            _revoked.UnionWith(revoked);
            targets = [.. _entries.Values.Where(e => revoked.Contains(e.DeviceId))];
        }

        // Runs on the publisher thread: never block it.
        foreach (var target in targets)
            _ = RevokeAsync(target);
    }

    private async Task RevokeAsync(Entry entry)
    {
        try
        {
            // A stalled earlier send must not keep a revoked connection open: bound the wait, then always abort.
            await Task.WhenAny(Send(entry, "Revoked"), Task.Delay(RevokeSendTimeoutMs)).ConfigureAwait(false);
            await Task.Delay(RevokeFlushDelayMs).ConfigureAwait(false);
        }
        finally
        {
            entry.Peer.Abort();
        }
    }

    /// <summary>Per-connection FIFO so snapshots of one turn cannot overtake each other.</summary>
    private Task Send(Entry entry, string method, params object?[] args)
    {
        lock (entry)
            return entry.Tail = SendAfter(entry.Tail, entry.Peer, method, args);
    }

    private static async Task SendAfter(Task previous, IDysonRemotePeer peer, string method, object?[] args)
    {
        await previous.ConfigureAwait(false);
        try
        {
            // An error result (connection gone) is ignored: the client re-syncs with Subscribe + GetConversation(sinceTurnId) on reconnect.
            // The catch only keeps a misbehaving peer from faulting the chain for every later push.
            _ = await peer.SendAsync(method, args).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Same as an error result.
        }
    }

    private static void DisposeAll(IDisposable[] leases)
    {
        foreach (var lease in leases)
            lease.Dispose();
    }

    private sealed class CombinedLease(IDisposable session, IDisposable panel) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                session.Dispose();
            }
            finally
            {
                panel.Dispose();
            }
        }
    }

    private sealed class NoPanelLease : IDisposable
    {
        public static readonly NoPanelLease Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class Entry(string connectionId, Guid deviceId, IDysonRemotePeer peer)
    {
        public string ConnectionId { get; } = connectionId;
        public Guid DeviceId { get; } = deviceId;
        public IDysonRemotePeer Peer { get; } = peer;

        /// <summary>Guarded by <see cref="DysonRemoteConnections._gate"/>.</summary>
        public Dictionary<Guid, IDisposable> Subscriptions { get; } = [];

        /// <summary>Guarded by <c>lock (entry)</c>.</summary>
        public Task Tail { get; set; } = Task.CompletedTask;
    }
}
