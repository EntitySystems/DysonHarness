using Microsoft.EntityFrameworkCore;

namespace DysonHarness;

public sealed class DysonRemotePeerRepository(DysonDbAccessor accessor) : IDysonRemotePeerRepository
{
    private const string UnknownPeer = "unknown_peer";

    private readonly DysonDbAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));

    public async Task<Result<IReadOnlyList<DysonRemotePeer>, string>> ListAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var rows = await _accessor.RunAsync(
                async (db, ct) => await db.RemotePeers.AsNoTracking().ToListAsync(ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<DysonRemotePeer>, string>.AsValue(
                rows.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.PeerId).ToList());
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<IReadOnlyList<DysonRemotePeer>, string>.AsError($"Failed to list peers: {ex.Message}");
        }
    }

    public async Task<Result<DysonRemotePeer?, string>> GetAsync(Guid peerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var row = await _accessor.RunAsync(
                (db, ct) => db.RemotePeers.AsNoTracking().FirstOrDefaultAsync(x => x.PeerId == peerId, ct),
                cancellationToken).ConfigureAwait(false);
            return Result<DysonRemotePeer?, string>.AsValue(row);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<DysonRemotePeer?, string>.AsError($"Failed to read peer: {ex.Message}");
        }
    }

    public async Task<VoidResult<string>> UpsertAsync(DysonRemotePeer peer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(peer);
        if (peer.PeerId == Guid.Empty)
            return VoidResult<string>.AsError("Peer id is required.");

        return await UpdateAsync(peer.PeerId, createIfMissing: true, row =>
        {
            row.Name = peer.Name;
            row.LastHost = peer.LastHost;
            row.Port = peer.Port;
            row.Fingerprint = peer.Fingerprint;
            if (peer.DeviceId is { } deviceId)
                row.DeviceId = deviceId;
        }, peer, cancellationToken).ConfigureAwait(false);
    }

    public Task<VoidResult<string>> SetTokenAsync(Guid peerId, byte[] tokenEnvelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tokenEnvelope);
        return UpdateAsync(peerId, createIfMissing: false, row => row.TokenEnvelope = tokenEnvelope, null, cancellationToken);
    }

    public Task<VoidResult<string>> ClearTokenAsync(Guid peerId, CancellationToken cancellationToken = default) =>
        UpdateAsync(peerId, createIfMissing: false, row =>
        {
            row.TokenEnvelope = null;
            row.AutoReconnect = false;
        }, null, cancellationToken);

    public Task<VoidResult<string>> MarkConnectedAsync(
        Guid peerId,
        DateTime connectedUtc,
        bool autoReconnect,
        CancellationToken cancellationToken = default) =>
        UpdateAsync(peerId, createIfMissing: false, row =>
        {
            row.LastConnectedUtc = connectedUtc;
            row.AutoReconnect = autoReconnect;
        }, null, cancellationToken);

    public async Task<Result<bool, string>> DeleteAsync(Guid peerId, CancellationToken cancellationToken = default)
    {
        try
        {
            var ok = await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemotePeers.FirstOrDefaultAsync(x => x.PeerId == peerId, ct).ConfigureAwait(false);
                if (row is null)
                    return false;
                db.RemotePeers.Remove(row);
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return Result<bool, string>.AsValue(ok);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<bool, string>.AsError($"Failed to delete peer: {ex.Message}");
        }
    }

    /// <summary>Loads (or, for an upsert, creates from <paramref name="seed"/>) the row, applies <paramref name="apply"/> and saves.</summary>
    private async Task<VoidResult<string>> UpdateAsync(
        Guid peerId,
        bool createIfMissing,
        Action<DysonRemotePeer> apply,
        DysonRemotePeer? seed,
        CancellationToken cancellationToken)
    {
        try
        {
            var found = await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemotePeers.FirstOrDefaultAsync(x => x.PeerId == peerId, ct).ConfigureAwait(false);
                if (row is null)
                {
                    if (!createIfMissing || seed is null)
                        return false;
                    row = new DysonRemotePeer
                    {
                        PeerId = peerId,
                        CreatedUtc = seed.CreatedUtc == default ? DateTime.UtcNow : seed.CreatedUtc,
                        LastConnectedUtc = seed.LastConnectedUtc,
                        TokenEnvelope = seed.TokenEnvelope,
                        AutoReconnect = seed.AutoReconnect,
                    };
                    db.RemotePeers.Add(row);
                }

                apply(row);
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return found ? VoidResult<string>.Success : VoidResult<string>.AsError(UnknownPeer);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return VoidResult<string>.AsError($"Failed to update peer: {ex.Message}");
        }
    }
}
