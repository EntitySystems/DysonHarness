using System.Collections.Concurrent;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DysonHarness;

/// <summary>
/// What the connector needs from the host app (all resolved lazily; the app version lives in the UI project).
/// <c>LocalFingerprint</c> is this instance's serving remote-access certificate (null while it does not listen).
/// </summary>
public sealed record DysonRemotePeerConnectorOptions(
    Func<CancellationToken, Task<string?>> LocalInstallId,
    Func<CancellationToken, Task<string>> LocalDisplayName,
    Func<string> AppVersion,
    Func<string?>? LocalFingerprint = null);

/// <summary>A paired peer for the UI list: the stored row plus its live connection state. Never carries the token.</summary>
public sealed record DysonRemotePeerView(
    Guid PeerId,
    string Name,
    string Host,
    int Port,
    string Fingerprint,
    DysonMachineConnectionState State,
    DateTime? LastConnectedUtc,
    bool AutoReconnect,
    bool HasToken);

/// <summary>
/// The Engine service behind the Remote PCs UI: discover, pair, connect, disconnect, forget and auto-reconnect peers, and keep
/// <see cref="DysonMasterMachineRegistry"/> and <see cref="DysonRemoteMachineStateEvent"/> in step. Tokens are sealed in
/// <c>remote_peers</c> and only held in memory by the connected machine.
/// Errors: <c>unknown_peer</c>, <c>repair_needed</c>, <c>identity_changed</c>, <c>unreachable</c>, <c>unsupported_api</c>,
/// <c>self_peer</c>, <c>no_transport</c>, <c>fingerprint_mismatch</c>, plus the pairing errors of <see cref="DysonPeerPairingClient"/>.
/// </summary>
public sealed class DysonRemotePeerConnector : IAsyncDisposable
{
    public const string UnknownPeerError = "unknown_peer";
    public const string RePairNeededError = "repair_needed";
    public const string SelfPeerError = "self_peer";
    public const string NoTransportError = "no_transport";
    public const string FingerprintMismatchError = "fingerprint_mismatch";
    public const int SupportedApi = 1;

    private static readonly TimeSpan[] Backoff =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private static readonly TimeSpan RediscoverWindow = TimeSpan.FromSeconds(3);

    private readonly IServiceScopeFactory _scopes;
    private readonly IEnumerable<IDysonPeerDiscovery> _discoveries;
    private readonly IEnumerable<IDysonPeerTransport> _transports;
    private readonly DysonPeerPairingClient _pairing;
    private readonly DysonRemotePeerTokenSealer _sealer;
    private readonly DysonMasterMachineRegistry _registry;
    private readonly DysonMessageBus? _bus;
    private readonly ILogger? _logger;
    private readonly DysonRemotePeerConnectorOptions _options;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, DysonMachineConnectionState> _states = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _loops = new();
    private readonly CancellationTokenSource _lifetime = new();

    public DysonRemotePeerConnector(
        IServiceScopeFactory scopes,
        IEnumerable<IDysonPeerDiscovery> discoveries,
        IEnumerable<IDysonPeerTransport> transports,
        DysonPeerPairingClient pairing,
        DysonRemotePeerTokenSealer sealer,
        DysonMasterMachineRegistry registry,
        DysonRemotePeerConnectorOptions options,
        DysonMessageBus? bus = null,
        ILogger<DysonRemotePeerConnector>? logger = null)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _discoveries = discoveries ?? throw new ArgumentNullException(nameof(discoveries));
        _transports = transports ?? throw new ArgumentNullException(nameof(transports));
        _pairing = pairing ?? throw new ArgumentNullException(nameof(pairing));
        _sealer = sealer ?? throw new ArgumentNullException(nameof(sealer));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _bus = bus;
        _logger = logger;
    }

    // ---- discover / list --------------------------------------------------------------------

    /// <summary>Browses every discovery provider for <paramref name="window"/> and returns the peers seen (this install excluded), by name.</summary>
    public async Task<IReadOnlyList<DysonPeerAnnouncement>> DiscoverAsync(TimeSpan window, CancellationToken ct = default)
    {
        var found = new ConcurrentDictionary<string, DysonPeerAnnouncement>(StringComparer.OrdinalIgnoreCase);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        cts.CancelAfter(window);
        await Task.WhenAll(_discoveries.Select(d => BrowseIntoAsync(d, found, cts.Token))).ConfigureAwait(false);
        return found.Values.OrderBy(a => a.Info?.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static async Task BrowseIntoAsync(
        IDysonPeerDiscovery discovery, ConcurrentDictionary<string, DysonPeerAnnouncement> found, CancellationToken ct)
    {
        try
        {
            await foreach (var a in discovery.BrowseAsync(ct).ConfigureAwait(false))
            {
                if (a.Kind == DysonPeerAnnouncementKind.Lost)
                    found.TryRemove(a.Endpoint.PeerId, out _);
                else
                    found[a.Endpoint.PeerId] = a;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Every paired peer with its live state, by name.</summary>
    public async Task<Result<IReadOnlyList<DysonRemotePeerView>, string>> ListPeersAsync(CancellationToken ct = default)
    {
        var listed = await WithRepoAsync(repo => repo.ListAsync(ct)).ConfigureAwait(false);
        return listed.IsError
            ? Result<IReadOnlyList<DysonRemotePeerView>, string>.AsError(listed.Error)
            : Result<IReadOnlyList<DysonRemotePeerView>, string>.AsValue(listed.Value.Select(View).ToList());
    }

    /// <summary>True when a discovered row serves this instance's own certificate (discovery already drops this install id).</summary>
    public bool IsThisInstance(DysonPeerAnnouncement announcement) =>
        announcement.Info is { } info && IsSelf(info, null, _options.LocalFingerprint?.Invoke());

    public DysonMachineConnectionState GetState(Guid peerId) =>
        _registry.Get(DysonMachineId.Remote(peerId)) is { IsSuccess: true } machine
            ? machine.Value.State
            : _states.GetValueOrDefault(peerId, DysonMachineConnectionState.Offline);

    private DysonRemotePeerView View(DysonRemotePeer p) => new(
        p.PeerId, p.Name, p.LastHost, p.Port, p.Fingerprint, GetState(p.PeerId), p.LastConnectedUtc, p.AutoReconnect,
        p.TokenEnvelope is { Length: > 0 });

    // ---- pair -------------------------------------------------------------------------------

    /// <summary>
    /// Manual entry, step one: contacts <paramref name="host"/>:<paramref name="port"/> without any pin and returns what it presented
    /// (<see cref="DysonPeerInfo.Fingerprint"/> is the certificate's SHA-256, for the user to confirm). Nothing is stored or
    /// paired. Feed the confirmed fingerprint to <see cref="PairAsync"/> as <c>expectedFingerprint</c>.
    /// Errors: <c>no_transport</c>, <c>unreachable</c>, <c>invalid_info</c>, <c>unsupported_api</c>, <c>self_peer</c>.
    /// </summary>
    public async Task<Result<DysonPeerInfo, string>> ProbeAsync(string host, int port, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var probed = await ProbeEndpointAsync(new DysonPeerEndpoint(DysonLanHubTransport.TransportName, host, port, ""), ct).ConfigureAwait(false);
        return probed.IsError
            ? Result<DysonPeerInfo, string>.AsError(probed.Error)
            : Result<DysonPeerInfo, string>.AsValue(probed.Value.Info);
    }

    private async Task<Result<(DysonPeerInfo Info, Guid PeerId), string>> ProbeEndpointAsync(DysonPeerEndpoint endpoint, CancellationToken ct)
    {
        var transport = TransportFor(endpoint);
        if (transport is null)
            return Result<(DysonPeerInfo, Guid), string>.AsError(NoTransportError);

        var probe = await transport.ProbeAsync(endpoint, null, ct).ConfigureAwait(false);
        if (probe.IsError)
            return Result<(DysonPeerInfo, Guid), string>.AsError(probe.Error);
        var info = probe.Value;
        if (info.Api != SupportedApi)
            return Result<(DysonPeerInfo, Guid), string>.AsError(DysonLanHubTransport.UnsupportedApiError);
        if (!Guid.TryParse(info.PeerId, out var peerId) || peerId == Guid.Empty)
            return Result<(DysonPeerInfo, Guid), string>.AsError("invalid_info");
        if (await IsSelfAsync(info, ct).ConfigureAwait(false))
            return Result<(DysonPeerInfo, Guid), string>.AsError(SelfPeerError);
        return Result<(DysonPeerInfo, Guid), string>.AsValue((info, peerId));
    }

    /// <summary>
    /// First contact: probe (the presented certificate becomes the pin; the pairing code is the user's check), request pairing,
    /// wait for the peer's approval, store the sealed token, then connect. <paramref name="onTicket"/> receives the code to show.
    /// <paramref name="expectedFingerprint"/> is where the pin must come from: the mDNS TXT <c>fp</c> of the row the user picked, or
    /// the fingerprint the user confirmed from <see cref="ProbeAsync"/>. When set, a different presented certificate fails with
    /// <see cref="FingerprintMismatchError"/> before any pairing request is sent. Null keeps trust-on-first-use (tests only).
    /// </summary>
    public async Task<Result<Guid, string>> PairAsync(
        DysonPeerEndpoint endpoint,
        Action<DysonPairingTicket>? onTicket,
        CancellationToken ct = default,
        string? expectedFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var probed = await ProbeEndpointAsync(endpoint, ct).ConfigureAwait(false);
        if (probed.IsError)
            return Fail<Guid>(probed.Error);
        var (info, peerId) = probed.Value;
        if (!string.IsNullOrWhiteSpace(expectedFingerprint)
            && !string.Equals(info.Fingerprint, expectedFingerprint.Trim(), StringComparison.OrdinalIgnoreCase))
            return Fail<Guid>(FingerprintMismatchError);

        var name = await _options.LocalDisplayName(ct).ConfigureAwait(false);
        var grant = await _pairing.PairAsync(endpoint, info.Fingerprint, name, _options.AppVersion(), onTicket, ct).ConfigureAwait(false);
        if (grant.IsError)
            return Fail<Guid>(grant.Error);

        var sealedToken = _sealer.Seal(peerId, grant.Value.Token);
        if (sealedToken.IsError)
            return Fail<Guid>(sealedToken.Error);

        var stored = await WithRepoAsync(async repo =>
        {
            var upserted = await repo.UpsertAsync(new DysonRemotePeer
            {
                PeerId = peerId,
                Name = info.Name,
                LastHost = endpoint.Host,
                Port = endpoint.Port,
                Fingerprint = info.Fingerprint,
                DeviceId = grant.Value.DeviceId,
                CreatedUtc = DateTime.UtcNow,
            }).ConfigureAwait(false);
            return upserted.IsError ? upserted : await repo.SetTokenAsync(peerId, sealedToken.Value).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (stored.IsError)
            return Fail<Guid>(stored.Error);

        var connected = await ConnectAsync(peerId, ct).ConfigureAwait(false);
        return connected.IsError ? Fail<Guid>(connected.Error) : Result<Guid, string>.AsValue(peerId);
    }

    // ---- connect / disconnect / forget ------------------------------------------------------

    public async Task<VoidResult<string>> ConnectAsync(Guid peerId, CancellationToken ct = default)
    {
        var gate = _gates.GetOrAdd(peerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ConnectCoreAsync(peerId, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<VoidResult<string>> ConnectCoreAsync(Guid peerId, CancellationToken ct)
    {
        var got = await WithRepoAsync(repo => repo.GetAsync(peerId, ct)).ConfigureAwait(false);
        if (got.IsError)
            return VoidResult<string>.AsError(got.Error);
        if (got.Value is not { } row)
            return VoidResult<string>.AsError(UnknownPeerError);

        if (_registry.Get(DysonMachineId.Remote(peerId)) is { IsSuccess: true } existing
            && existing.Value.State is DysonMachineConnectionState.Connected or DysonMachineConnectionState.Reconnecting)
        {
            return VoidResult<string>.Success;
        }

        if (row.TokenEnvelope is not { Length: > 0 })
            return Settle(peerId, DysonMachineConnectionState.RePairNeeded, RePairNeededError);

        var opened = _sealer.Open(peerId, row.TokenEnvelope);
        if (opened.IsError)
        {
            // An envelope this install cannot open is as good as revoked: wipe it, ask for a new pairing.
            await WithRepoAsync(repo => repo.ClearTokenAsync(peerId, CancellationToken.None)).ConfigureAwait(false);
            return Settle(peerId, DysonMachineConnectionState.RePairNeeded, RePairNeededError);
        }

        var endpoint = new DysonPeerEndpoint(DysonLanHubTransport.TransportName, row.LastHost, row.Port, peerId.ToString("D"));
        var transport = TransportFor(endpoint);
        if (transport is null)
            return Settle(peerId, DysonMachineConnectionState.Offline, NoTransportError);

        await DropMachineAsync(peerId).ConfigureAwait(false);
        SetState(peerId, DysonMachineConnectionState.Connecting);

        var probe = await transport.ProbeAsync(endpoint, row.Fingerprint, ct).ConfigureAwait(false);
        if (probe.IsError && probe.Error == DysonLanHubTransport.UnreachableError)
        {
            // The peer may have a new address: look for it once, then probe again.
            var moved = await RediscoverAsync(peerId, ct).ConfigureAwait(false);
            if (moved is not null)
            {
                endpoint = moved;
                probe = await transport.ProbeAsync(endpoint, row.Fingerprint, ct).ConfigureAwait(false);
            }
        }

        if (probe.IsError)
            return Settle(peerId, StateOf(probe.Error), probe.Error);

        var info = probe.Value;
        if (!string.Equals(info.PeerId, peerId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return Settle(peerId, DysonMachineConnectionState.IdentityChanged, DysonLanHubTransport.IdentityChangedError);
        if (info.Api != SupportedApi)
            return Settle(peerId, DysonMachineConnectionState.Offline, DysonLanHubTransport.UnsupportedApiError);
        if (await IsSelfAsync(info, ct).ConfigureAwait(false))
            return Settle(peerId, DysonMachineConnectionState.Offline, SelfPeerError);

        var channel = await transport.ConnectAsync(endpoint, row.Fingerprint, opened.Value, ct).ConfigureAwait(false);
        if (channel.IsError)
        {
            if (channel.Error == DysonLanHubTransport.UnauthorizedError)
                await WithRepoAsync(repo => repo.ClearTokenAsync(peerId, CancellationToken.None)).ConfigureAwait(false);
            return Settle(peerId, StateOf(channel.Error), channel.Error);
        }

        var machine = new DysonRemoteMasterMachine(
            peerId, string.IsNullOrWhiteSpace(info.Name) ? row.Name : info.Name, endpoint, row.Fingerprint, opened.Value,
            transport, channel.Value, _bus, _logger);
        machine.StateChanged += state => OnMachineState(peerId, machine, state);
        _registry.Register(machine);
        _states.TryRemove(peerId, out _);

        // Update only a row that still exists: a Forget cannot be undone by a connect that was already in flight.
        var updated = await WithRepoAsync(async repo =>
        {
            var current = await repo.GetAsync(peerId, CancellationToken.None).ConfigureAwait(false);
            if (current.IsError)
                return VoidResult<string>.AsError(current.Error);
            if (current.Value is null)
                return VoidResult<string>.AsError(UnknownPeerError);
            return await repo.UpsertAsync(new DysonRemotePeer
            {
                PeerId = peerId,
                Name = machine.DisplayName,
                LastHost = endpoint.Host,
                Port = endpoint.Port,
                Fingerprint = row.Fingerprint,
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (updated.IsError)
        {
            await DropMachineAsync(peerId).ConfigureAwait(false);
            return updated;
        }

        await WithRepoAsync(repo => repo.MarkConnectedAsync(peerId, DateTime.UtcNow, autoReconnect: true, CancellationToken.None)).ConfigureAwait(false);
        Publish(peerId, DysonMachineConnectionState.Connected);
        return VoidResult<string>.Success;
    }

    /// <summary>Closes the connection and keeps the pairing; the peer no longer reconnects at start.</summary>
    public async Task<VoidResult<string>> DisconnectAsync(Guid peerId, CancellationToken ct = default)
    {
        // Cancel a pending auto-reconnect first so it cannot win the gate after us.
        StopLoop(peerId);
        var gate = _gates.GetOrAdd(peerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var got = await WithRepoAsync(repo => repo.GetAsync(peerId, ct)).ConfigureAwait(false);
            if (got.IsError)
                return VoidResult<string>.AsError(got.Error);
            if (got.Value is null)
                return VoidResult<string>.AsError(UnknownPeerError);

            await DropMachineAsync(peerId).ConfigureAwait(false);
            await WithRepoAsync(repo => repo.MarkConnectedAsync(peerId, DateTime.UtcNow, autoReconnect: false, CancellationToken.None)).ConfigureAwait(false);
            SetState(peerId, DysonMachineConnectionState.Offline);
            return VoidResult<string>.Success;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Tells the peer to drop this device (best effort, when reachable), closes the connection and deletes the pairing.</summary>
    public async Task<VoidResult<string>> ForgetAsync(Guid peerId, CancellationToken ct = default)
    {
        StopLoop(peerId);
        var gate = _gates.GetOrAdd(peerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var got = await WithRepoAsync(repo => repo.GetAsync(peerId, ct)).ConfigureAwait(false);
            if (got.IsError)
                return VoidResult<string>.AsError(got.Error);
            if (got.Value is not { } row)
                return VoidResult<string>.AsError(UnknownPeerError);

            await DropMachineAsync(peerId).ConfigureAwait(false);
            await UnpairOnPeerAsync(row, ct).ConfigureAwait(false);
            var deleted = await WithRepoAsync(repo => repo.DeleteAsync(peerId, CancellationToken.None)).ConfigureAwait(false);
            _states.TryRemove(peerId, out _);
            // The gate stays in _gates: removing it would let a queued Connect and a new one hold different semaphores.
            return deleted.IsError ? VoidResult<string>.AsError(deleted.Error) : VoidResult<string>.Success;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// App start: every peer left connected at last exit reconnects in the background, retrying an unreachable one
    /// at 1 / 2 / 5 / 10 / 30 s (then every 30 s) until it connects, the peer rejects us, or it is disconnected / forgotten.
    /// </summary>
    public async Task AutoReconnectAsync(CancellationToken ct = default)
    {
        var listed = await WithRepoAsync(repo => repo.ListAsync(ct)).ConfigureAwait(false);
        if (listed.IsError)
            return;

        foreach (var peer in listed.Value.Where(p => p.AutoReconnect && p.TokenEnvelope is { Length: > 0 }))
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
            if (_loops.TryAdd(peer.PeerId, cts))
                _ = Task.Run(() => ReconnectLoopAsync(peer.PeerId, cts));
            else
                cts.Dispose();
        }
    }

    private async Task ReconnectLoopAsync(Guid peerId, CancellationTokenSource cts)
    {
        try
        {
            for (var attempt = 0; !cts.IsCancellationRequested; attempt++)
            {
                var result = await ConnectAsync(peerId, cts.Token).ConfigureAwait(false);
                if (result.IsSuccess || result.Error != DysonLanHubTransport.UnreachableError)
                    return;
                await Task.Delay(Backoff[Math.Min(attempt, Backoff.Length - 1)], cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_loops.TryGetValue(peerId, out var current) && ReferenceEquals(current, cts))
                _loops.TryRemove(peerId, out _);
            cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (var machine in _registry.Remotes.OfType<DysonRemoteMasterMachine>().ToList())
            await DropMachineAsync(machine.Id.PeerId).ConfigureAwait(false);
    }

    // ---- internals --------------------------------------------------------------------------

    private void OnMachineState(Guid peerId, DysonRemoteMasterMachine machine, DysonMachineConnectionState state)
    {
        // The token was rejected (Revoked push or 401 on reconnect): it is dead, wipe it so only a new pairing helps.
        if (state == DysonMachineConnectionState.RePairNeeded)
            _ = WithRepoAsync(repo => repo.ClearTokenAsync(peerId, CancellationToken.None));
    }

    private async Task DropMachineAsync(Guid peerId)
    {
        var got = _registry.Get(DysonMachineId.Remote(peerId));
        if (got.IsError)
            return;
        _registry.Unregister(peerId);
        if (got.Value is DysonRemoteMasterMachine machine)
            await machine.DisposeAsync().ConfigureAwait(false);
    }

    private void StopLoop(Guid peerId)
    {
        if (!_loops.TryRemove(peerId, out var cts))
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The loop already finished and disposed its source.
        }
    }

    private VoidResult<string> Settle(Guid peerId, DysonMachineConnectionState state, string error)
    {
        SetState(peerId, state);
        return VoidResult<string>.AsError(error);
    }

    private void SetState(Guid peerId, DysonMachineConnectionState state)
    {
        _states[peerId] = state;
        Publish(peerId, state);
    }

    private void Publish(Guid peerId, DysonMachineConnectionState state) =>
        _bus?.Publish(DysonBusScopes.RemotePeer(peerId), new DysonRemoteMachineStateEvent(peerId, state));

    private static DysonMachineConnectionState StateOf(string error) => error switch
    {
        DysonLanHubTransport.IdentityChangedError => DysonMachineConnectionState.IdentityChanged,
        DysonLanHubTransport.UnauthorizedError => DysonMachineConnectionState.RePairNeeded,
        _ => DysonMachineConnectionState.Offline,
    };

    private IDysonPeerTransport? TransportFor(DysonPeerEndpoint endpoint) => _transports.FirstOrDefault(t => t.CanReach(endpoint));

    private async Task<bool> IsSelfAsync(DysonPeerInfo info, CancellationToken ct) =>
        IsSelf(info, await _options.LocalInstallId(ct).ConfigureAwait(false), _options.LocalFingerprint?.Invoke());

    /// <summary>
    /// This running instance: same install id or same serving certificate. Another Dyson on the same PC has its own data root, so its
    /// own id and certificate, and is not self: it may be paired.
    /// </summary>
    internal static bool IsSelf(DysonPeerInfo info, string? localInstallId, string? localFingerprint) =>
        (!string.IsNullOrWhiteSpace(localInstallId) && string.Equals(localInstallId.Trim(), info.PeerId, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(localFingerprint) && string.Equals(localFingerprint.Trim(), info.Fingerprint, StringComparison.OrdinalIgnoreCase));

    private async Task<DysonPeerEndpoint?> RediscoverAsync(Guid peerId, CancellationToken ct)
    {
        var seen = await DiscoverAsync(RediscoverWindow, ct).ConfigureAwait(false);
        var hit = seen.FirstOrDefault(a => string.Equals(a.Endpoint.PeerId, peerId.ToString("D"), StringComparison.OrdinalIgnoreCase));
        return hit?.Endpoint;
    }

    // Best effort: a peer that is down or already dropped us just keeps a stale device row until the user revokes it there.
    private async Task UnpairOnPeerAsync(DysonRemotePeer row, CancellationToken ct)
    {
        if (row.TokenEnvelope is not { Length: > 0 } || _sealer.Open(row.PeerId, row.TokenEnvelope) is not { IsSuccess: true } token)
            return;
        var endpoint = new DysonPeerEndpoint(DysonLanHubTransport.TransportName, row.LastHost, row.Port, row.PeerId.ToString("D"));
        if (TransportFor(endpoint) is not { } transport)
            return;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var http = transport.CreateHttp(endpoint, row.Fingerprint);
            using var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(DysonLanHubTransport.BaseAddress(endpoint), "/api/remote/me"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Value);
            using var _ = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
        }
    }

    private async Task<Result<T, string>> WithRepoAsync<T>(Func<IDysonRemotePeerRepository, Task<Result<T, string>>> work)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<IDysonRemotePeerRepository>()).ConfigureAwait(false);
    }

    private async Task<VoidResult<string>> WithRepoAsync(Func<IDysonRemotePeerRepository, Task<VoidResult<string>>> work)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<IDysonRemotePeerRepository>()).ConfigureAwait(false);
    }

    private static Result<T, string> Fail<T>(string error) => Result<T, string>.AsError(error);
}
