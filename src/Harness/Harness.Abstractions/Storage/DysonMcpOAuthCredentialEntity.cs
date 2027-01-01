namespace DysonHarness;

/// <summary>
/// Encrypted MCP OAuth token set for one custom MCP server of one work directory (per subject).
/// <see cref="ProtectedValue"/> is the AES-256-GCM envelope of the serialized token container; plaintext is never persisted.
/// </summary>
public sealed class DysonMcpOAuthCredentialEntity
{
    public Guid Id { get; set; }
    public string SubjectId { get; set; } = "";
    public Guid WorkDirectoryId { get; set; }
    public string ServerId { get; set; } = "";

    /// <summary>Normalized MCP endpoint the tokens were issued for. A changed endpoint invalidates the row.</summary>
    public string ResourceUri { get; set; } = "";

    /// <summary>Authorization server issuer, stored verbatim from the token container.</summary>
    public string AuthorizationServer { get; set; } = "";

    public string? RevocationEndpoint { get; set; }

    /// <summary>Loopback callback port registered with the authorization server (DCR only).</summary>
    public int? CallbackPort { get; set; }

    /// <summary>Space-separated scopes granted (display only).</summary>
    public string? GrantedScopes { get; set; }

    /// <summary>UTC access token expiry (obtained-at plus expires-in), when known.</summary>
    public DateTime? ExpiresUtc { get; set; }

    public byte[] ProtectedValue { get; set; } = [];

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>UTC.</summary>
    public DateTime UpdatedUtc { get; set; }

    public DysonWorkDirectoryEntity? WorkDirectory { get; set; }
}
