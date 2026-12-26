namespace DysonHarness;

/// <summary>
/// Remote Device Access persistence: pairing tickets and paired devices (current subject only).
/// State changes are compare-and-set so a ticket is decided and collected at most once.
/// </summary>
public interface IDysonRemoteDeviceRepository
{
    Task<VoidResult<string>> AddPairingRequestAsync(
        DysonRemotePairingRequestEntity request,
        CancellationToken cancellationToken = default);

    /// <summary>Ok(null) when no row matches.</summary>
    Task<Result<DysonRemotePairingRequestEntity?, string>> GetPairingRequestAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>Ok(null) when no row matches.</summary>
    Task<Result<DysonRemotePairingRequestEntity?, string>> GetPairingRequestByTicketHashAsync(
        string ticketHash,
        CancellationToken cancellationToken = default);

    /// <summary>Pending rows, oldest first.</summary>
    Task<Result<IReadOnlyList<DysonRemotePairingRequestEntity>, string>> ListPendingPairingRequestsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks Pending/Accepted rows with <c>ExpiresUtc &lt;= nowUtc</c> as Expired. Returns the number changed.
    /// </summary>
    Task<Result<int, string>> ExpireStalePairingRequestsAsync(
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets <paramref name="to"/> (and <c>DecidedUtc</c> for Accepted/Denied/Cancelled) only when the row is
    /// currently <paramref name="from"/>. A non-null <paramref name="newExpiresUtc"/> replaces <c>ExpiresUtc</c>.
    /// Ok(false) when the row is missing or in another state.
    /// </summary>
    Task<Result<bool, string>> TryTransitionPairingRequestAsync(
        Guid id,
        DysonRemotePairingStatus from,
        DysonRemotePairingStatus to,
        DateTime nowUtc,
        DateTime? newExpiresUtc = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically: when the request is Accepted, inserts <paramref name="device"/>, sets the request Collected and
    /// its <c>DeviceId</c>. Ok(false) when the request is not Accepted (already collected, expired, unknown).
    /// </summary>
    Task<Result<bool, string>> TryCollectPairingRequestAsync(
        Guid requestId,
        DysonRemoteDeviceEntity device,
        CancellationToken cancellationToken = default);

    Task<Result<DysonRemoteDeviceEntity?, string>> GetDeviceAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>Ok(null) when no row matches. Revoked rows are returned.</summary>
    Task<Result<DysonRemoteDeviceEntity?, string>> GetDeviceByTokenIdAsync(
        string tokenId,
        CancellationToken cancellationToken = default);

    /// <summary>Newest first. Revoked rows only when <paramref name="includeRevoked"/>.</summary>
    Task<Result<IReadOnlyList<DysonRemoteDeviceEntity>, string>> ListDevicesAsync(
        bool includeRevoked,
        CancellationToken cancellationToken = default);

    /// <summary>Sets <c>RevokedUtc</c> when null. Ok(false) when missing or already revoked.</summary>
    Task<Result<bool, string>> RevokeDeviceAsync(
        Guid id,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Revokes every active device. Returns the revoked device ids.</summary>
    Task<Result<IReadOnlyList<Guid>, string>> RevokeAllDevicesAsync(
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    Task<VoidResult<string>> TouchDeviceAsync(
        Guid id,
        DateTime nowUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Hard delete (the settings page offers it for revoked rows). Ok(false) when missing.</summary>
    Task<Result<bool, string>> DeleteDeviceAsync(
        Guid id,
        CancellationToken cancellationToken = default);
}
