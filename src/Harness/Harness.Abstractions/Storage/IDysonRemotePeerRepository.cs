namespace DysonHarness;

/// <summary>
/// A paired remote PC this desktop connects to (table <c>remote_peers</c>). Desktop-local client state, not subject scoped:
/// it belongs to this installation. <see cref="TokenEnvelope"/> is the sealed bearer token (AES-GCM envelope), never plaintext.
/// </summary>
public sealed class DysonRemotePeer
{
    /// <summary>The peer's install id (TXT <c>id</c>).</summary>
    public Guid PeerId { get; set; }

    public string Name { get; set; } = "";

    /// <summary>Last host or IP that answered.</summary>
    public string LastHost { get; set; } = "";

    public int Port { get; set; }

    /// <summary>Pinned lowercase hex SHA-256 of the peer's leaf certificate.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>The device id the peer minted for this client (<c>deviceId</c> of the pairing result).</summary>
    public Guid? DeviceId { get; set; }

    /// <summary>Sealed bearer token; null when unpaired or wiped (re-pair needed).</summary>
    public byte[]? TokenEnvelope { get; set; }

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>UTC.</summary>
    public DateTime? LastConnectedUtc { get; set; }

    /// <summary>True when the peer was connected at last exit: it reconnects at start. Peers left Offline never auto-connect.</summary>
    public bool AutoReconnect { get; set; }
}

/// <summary>Persistence for <see cref="DysonRemotePeer"/> rows (this desktop as a client of other PCs).</summary>
public interface IDysonRemotePeerRepository
{
    /// <summary>All peers, by name.</summary>
    Task<Result<IReadOnlyList<DysonRemotePeer>, string>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Ok(null) when no row matches.</summary>
    Task<Result<DysonRemotePeer?, string>> GetAsync(Guid peerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts the row, or updates an existing one's identity fields (<c>Name</c>, <c>LastHost</c>, <c>Port</c>,
    /// <c>Fingerprint</c>, and <c>DeviceId</c> when non-null). An existing row keeps its token, <c>CreatedUtc</c>,
    /// <c>LastConnectedUtc</c> and <c>AutoReconnect</c>; use the dedicated methods to change those.
    /// </summary>
    Task<VoidResult<string>> UpsertAsync(DysonRemotePeer peer, CancellationToken cancellationToken = default);

    /// <summary>Stores the sealed token. Error when the peer is unknown.</summary>
    Task<VoidResult<string>> SetTokenAsync(Guid peerId, byte[] tokenEnvelope, CancellationToken cancellationToken = default);

    /// <summary>Wipes the token and <c>AutoReconnect</c> (re-pair needed). Error when the peer is unknown.</summary>
    Task<VoidResult<string>> ClearTokenAsync(Guid peerId, CancellationToken cancellationToken = default);

    /// <summary>Records the last connection time (UTC) and whether the peer reconnects at next start. Error when unknown.</summary>
    Task<VoidResult<string>> MarkConnectedAsync(
        Guid peerId,
        DateTime connectedUtc,
        bool autoReconnect,
        CancellationToken cancellationToken = default);

    /// <summary>True when a row was removed.</summary>
    Task<Result<bool, string>> DeleteAsync(Guid peerId, CancellationToken cancellationToken = default);
}
