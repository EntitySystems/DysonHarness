namespace DysonHarness;

/// <summary>
/// Encrypted dynamically registered (RFC 7591) OAuth client, one per subject and authorization-server issuer.
/// <see cref="ProtectedValue"/> holds the client_id and client_secret JSON; plaintext is never persisted.
/// </summary>
public sealed class DysonMcpOAuthClientEntity
{
    public Guid Id { get; set; }
    public string SubjectId { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string RegistrationEndpoint { get; set; } = "";

    /// <summary>Redirect URI registered with the authorization server, including the loopback port.</summary>
    public string RedirectUri { get; set; } = "";

    public string TokenEndpointAuthMethod { get; set; } = "";

    /// <summary>UTC client_secret_expires_at, when the server issued one.</summary>
    public DateTime? ClientSecretExpiresUtc { get; set; }

    public byte[] ProtectedValue { get; set; } = [];

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>UTC.</summary>
    public DateTime UpdatedUtc { get; set; }
}
