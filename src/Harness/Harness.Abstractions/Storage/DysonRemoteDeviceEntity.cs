namespace DysonHarness;

/// <summary>
/// EF row for table <c>remote_devices</c>: a paired phone. Only the hex SHA-256 of the token secret is stored.
/// Revoked rows are kept for audit.
/// </summary>
public sealed class DysonRemoteDeviceEntity
{
    /// <summary><c>deviceId</c> in the remote contract.</summary>
    public Guid Id { get; set; }

    public string SubjectId { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary><c>android</c> or <c>ios</c>.</summary>
    public string Platform { get; set; } = "";

    public string AppVersion { get; set; } = "";

    /// <summary>Base64url of 16 random bytes (22 chars). Unique lookup key.</summary>
    public string TokenId { get; set; } = "";

    /// <summary>Hex SHA-256 of the 32-byte secret (64 chars).</summary>
    public string SecretHash { get; set; } = "";

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>UTC. Written at most once a minute per device.</summary>
    public DateTime? LastSeenUtc { get; set; }

    /// <summary>UTC. Non-null ⇒ the token no longer authenticates.</summary>
    public DateTime? RevokedUtc { get; set; }
}
