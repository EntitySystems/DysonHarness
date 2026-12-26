using Microsoft.EntityFrameworkCore;

namespace DysonHarness;

public sealed class DysonRemoteDeviceRepository(
    DysonDbAccessor accessor,
    IDysonSubjectContext subjectContext) : IDysonRemoteDeviceRepository
{
    private readonly DysonDbAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
    private readonly IDysonSubjectContext _subjectContext =
        subjectContext ?? throw new ArgumentNullException(nameof(subjectContext));

    public async Task<VoidResult<string>> AddPairingRequestAsync(
        DysonRemotePairingRequestEntity request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var subjectId = _subjectContext.SubjectId;
        try
        {
            await _accessor.RunAsync(async (db, ct) =>
            {
                request.SubjectId = subjectId;
                db.RemotePairingRequests.Add(request);
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return VoidResult<string>.AsError($"Failed to store pairing request: {ex.Message}");
        }
    }

    public Task<Result<DysonRemotePairingRequestEntity?, string>> GetPairingRequestAsync(
        Guid id,
        CancellationToken cancellationToken = default) =>
        ReadAsync(
            (db, subjectId, ct) => db.RemotePairingRequests.AsNoTracking()
                .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == id, ct),
            cancellationToken);

    public Task<Result<DysonRemotePairingRequestEntity?, string>> GetPairingRequestByTicketHashAsync(
        string ticketHash,
        CancellationToken cancellationToken = default) =>
        ReadAsync(
            (db, subjectId, ct) => db.RemotePairingRequests.AsNoTracking()
                .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.TicketHash == ticketHash, ct),
            cancellationToken);

    public async Task<Result<IReadOnlyList<DysonRemotePairingRequestEntity>, string>> ListPendingPairingRequestsAsync(
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var rows = await _accessor.RunAsync(
                async (db, ct) => await db.RemotePairingRequests.AsNoTracking()
                    .Where(x => x.SubjectId == subjectId && x.Status == DysonRemotePairingStatus.Pending)
                    .ToListAsync(ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            // SQLite cannot ORDER BY DateTime in a translatable way for every provider version; sort in memory (tiny set).
            return Result<IReadOnlyList<DysonRemotePairingRequestEntity>, string>.AsValue(
                rows.OrderBy(x => x.CreatedUtc).ToList());
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<IReadOnlyList<DysonRemotePairingRequestEntity>, string>.AsError(
                $"Failed to list pairing requests: {ex.Message}");
        }
    }

    public async Task<Result<int, string>> ExpireStalePairingRequestsAsync(
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var changed = await _accessor.RunAsync(async (db, ct) =>
            {
                var rows = await db.RemotePairingRequests
                    .Where(x => x.SubjectId == subjectId
                        && (x.Status == DysonRemotePairingStatus.Pending || x.Status == DysonRemotePairingStatus.Accepted))
                    .ToListAsync(ct).ConfigureAwait(false);
                var stale = rows.Where(x => x.ExpiresUtc <= nowUtc).ToList();
                foreach (var row in stale)
                    row.Status = DysonRemotePairingStatus.Expired;
                if (stale.Count > 0)
                    await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return stale.Count;
            }, cancellationToken).ConfigureAwait(false);
            return Result<int, string>.AsValue(changed);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<int, string>.AsError($"Failed to expire pairing requests: {ex.Message}");
        }
    }

    public async Task<Result<bool, string>> TryTransitionPairingRequestAsync(
        Guid id,
        DysonRemotePairingStatus from,
        DysonRemotePairingStatus to,
        DateTime nowUtc,
        DateTime? newExpiresUtc = null,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var ok = await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemotePairingRequests
                    .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == id, ct).ConfigureAwait(false);
                if (row is null || row.Status != from)
                    return false;
                row.Status = to;
                if (to is DysonRemotePairingStatus.Accepted or DysonRemotePairingStatus.Denied or DysonRemotePairingStatus.Cancelled)
                    row.DecidedUtc = nowUtc;
                if (newExpiresUtc is { } expires)
                    row.ExpiresUtc = expires;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return Result<bool, string>.AsValue(ok);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<bool, string>.AsError($"Failed to update pairing request: {ex.Message}");
        }
    }

    public async Task<Result<bool, string>> TryCollectPairingRequestAsync(
        Guid requestId,
        DysonRemoteDeviceEntity device,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var ok = await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemotePairingRequests
                    .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == requestId, ct).ConfigureAwait(false);
                if (row is null || row.Status != DysonRemotePairingStatus.Accepted)
                    return false;
                device.SubjectId = subjectId;
                db.RemoteDevices.Add(device);
                row.Status = DysonRemotePairingStatus.Collected;
                row.DeviceId = device.Id;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return Result<bool, string>.AsValue(ok);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<bool, string>.AsError($"Failed to collect pairing request: {ex.Message}");
        }
    }

    public async Task<Result<DysonRemoteDeviceEntity?, string>> GetDeviceAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        return await ReadDeviceAsync(
            (db, ct) => db.RemoteDevices.AsNoTracking()
                .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == id, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<DysonRemoteDeviceEntity?, string>> GetDeviceByTokenIdAsync(
        string tokenId,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        return await ReadDeviceAsync(
            (db, ct) => db.RemoteDevices.AsNoTracking()
                .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.TokenId == tokenId, ct),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<IReadOnlyList<DysonRemoteDeviceEntity>, string>> ListDevicesAsync(
        bool includeRevoked,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var rows = await _accessor.RunAsync(
                async (db, ct) => await db.RemoteDevices.AsNoTracking()
                    .Where(x => x.SubjectId == subjectId && (includeRevoked || x.RevokedUtc == null))
                    .ToListAsync(ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<DysonRemoteDeviceEntity>, string>.AsValue(
                rows.OrderByDescending(x => x.CreatedUtc).ToList());
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<IReadOnlyList<DysonRemoteDeviceEntity>, string>.AsError(
                $"Failed to list devices: {ex.Message}");
        }
    }

    public async Task<Result<bool, string>> RevokeDeviceAsync(
        Guid id,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var ok = await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemoteDevices
                    .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == id, ct).ConfigureAwait(false);
                if (row is null || row.RevokedUtc is not null)
                    return false;
                row.RevokedUtc = nowUtc;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return Result<bool, string>.AsValue(ok);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<bool, string>.AsError($"Failed to revoke device: {ex.Message}");
        }
    }

    public async Task<Result<IReadOnlyList<Guid>, string>> RevokeAllDevicesAsync(
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var ids = await _accessor.RunAsync(async (db, ct) =>
            {
                var rows = await db.RemoteDevices
                    .Where(x => x.SubjectId == subjectId && x.RevokedUtc == null)
                    .ToListAsync(ct).ConfigureAwait(false);
                foreach (var row in rows)
                    row.RevokedUtc = nowUtc;
                if (rows.Count > 0)
                    await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return (IReadOnlyList<Guid>)rows.Select(x => x.Id).ToList();
            }, cancellationToken).ConfigureAwait(false);
            return Result<IReadOnlyList<Guid>, string>.AsValue(ids);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<IReadOnlyList<Guid>, string>.AsError($"Failed to revoke devices: {ex.Message}");
        }
    }

    public async Task<VoidResult<string>> TouchDeviceAsync(
        Guid id,
        DateTime nowUtc,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemoteDevices
                    .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == id, ct).ConfigureAwait(false);
                if (row is null)
                    return;
                row.LastSeenUtc = nowUtc;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return VoidResult<string>.AsError($"Failed to update device: {ex.Message}");
        }
    }

    public async Task<Result<bool, string>> DeleteDeviceAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var ok = await _accessor.RunAsync(async (db, ct) =>
            {
                var row = await db.RemoteDevices
                    .FirstOrDefaultAsync(x => x.SubjectId == subjectId && x.Id == id, ct).ConfigureAwait(false);
                if (row is null)
                    return false;
                db.RemoteDevices.Remove(row);
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
            return Result<bool, string>.AsValue(ok);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<bool, string>.AsError($"Failed to delete device: {ex.Message}");
        }
    }

    private async Task<Result<DysonRemotePairingRequestEntity?, string>> ReadAsync(
        Func<DysonDbContext, string, CancellationToken, Task<DysonRemotePairingRequestEntity?>> query,
        CancellationToken cancellationToken)
    {
        var subjectId = _subjectContext.SubjectId;
        try
        {
            var row = await _accessor.RunAsync(
                (db, ct) => query(db, subjectId, ct), cancellationToken).ConfigureAwait(false);
            return Result<DysonRemotePairingRequestEntity?, string>.AsValue(row);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<DysonRemotePairingRequestEntity?, string>.AsError(
                $"Failed to read pairing request: {ex.Message}");
        }
    }

    private async Task<Result<DysonRemoteDeviceEntity?, string>> ReadDeviceAsync(
        Func<DysonDbContext, CancellationToken, Task<DysonRemoteDeviceEntity?>> query,
        CancellationToken cancellationToken)
    {
        try
        {
            var row = await _accessor.RunAsync(query, cancellationToken).ConfigureAwait(false);
            return Result<DysonRemoteDeviceEntity?, string>.AsValue(row);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            return Result<DysonRemoteDeviceEntity?, string>.AsError($"Failed to read device: {ex.Message}");
        }
    }
}
