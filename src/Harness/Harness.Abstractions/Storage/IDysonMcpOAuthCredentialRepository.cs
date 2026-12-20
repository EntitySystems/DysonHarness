namespace DysonHarness;

/// <summary>
/// Storage for MCP OAuth credentials (per subject, work directory and server) and dynamically registered
/// clients (per subject and issuer). Values arrive already encrypted; subject is an explicit argument so the
/// repository can serve long-lived hosts that have no circuit scope.
/// </summary>
public interface IDysonMcpOAuthCredentialRepository
{
    Task<Result<DysonMcpOAuthCredentialEntity?, string>> GetAsync(
        string subjectId,
        Guid workDirectoryId,
        string serverId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or replaces the token envelope and its metadata. An existing row keeps its
    /// <c>RevocationEndpoint</c> and <c>CallbackPort</c> (see <see cref="SetEndpointsAsync"/>).
    /// </summary>
    Task<VoidResult<string>> UpsertAsync(
        string subjectId,
        Guid workDirectoryId,
        string serverId,
        string resourceUri,
        string authorizationServer,
        string? grantedScopes,
        DateTime? expiresUtc,
        byte[] protectedValue,
        CancellationToken cancellationToken = default);

    /// <summary>Sets revocation endpoint and callback port on an existing row. No row is a successful no-op.</summary>
    Task<VoidResult<string>> SetEndpointsAsync(
        string subjectId,
        Guid workDirectoryId,
        string serverId,
        string? revocationEndpoint,
        int? callbackPort,
        CancellationToken cancellationToken = default);

    Task<VoidResult<string>> DeleteAsync(
        string subjectId,
        Guid workDirectoryId,
        string serverId,
        CancellationToken cancellationToken = default);

    /// <summary>Number of credentials of the subject whose authorization server is <paramref name="authorizationServer"/> (with or without a trailing slash).</summary>
    Task<Result<int, string>> CountByAuthorizationServerAsync(
        string subjectId,
        string authorizationServer,
        CancellationToken cancellationToken = default);

    Task<Result<DysonMcpOAuthClientEntity?, string>> GetClientAsync(
        string subjectId,
        string issuer,
        CancellationToken cancellationToken = default);

    Task<VoidResult<string>> UpsertClientAsync(
        string subjectId,
        string issuer,
        string registrationEndpoint,
        string redirectUri,
        string tokenEndpointAuthMethod,
        DateTime? clientSecretExpiresUtc,
        byte[] protectedValue,
        CancellationToken cancellationToken = default);

    Task<VoidResult<string>> DeleteClientAsync(
        string subjectId,
        string issuer,
        CancellationToken cancellationToken = default);
}
