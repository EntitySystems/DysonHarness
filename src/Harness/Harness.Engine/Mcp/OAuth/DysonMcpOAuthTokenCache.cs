using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Authentication;

namespace DysonHarness;

/// <summary>Decrypted view of one stored MCP OAuth credential row. Never log or serialize this.</summary>
public sealed record DysonMcpOAuthStoredCredential(
    TokenContainer Tokens,
    string AuthorizationServer,
    string? RevocationEndpoint,
    int? CallbackPort,
    string? GrantedScopes,
    DateTime? ExpiresUtc);

/// <summary>
/// Durable, encrypted <see cref="ITokenCache"/> for one custom MCP server of one work directory.
/// Tokens are AES-256-GCM sealed (associated data binds subject, work directory, server and resource URI)
/// and mirrored in memory, because the SDK calls <see cref="GetTokensAsync"/> on every request.
/// </summary>
/// <remarks>
/// ponytail: the key file sits on the same disk as the DB, so this protects DB-only leaks and backups, not a local
/// attacker with full user access. Upgrade path: DPAPI / Keychain wrapping of the key file.
/// </remarks>
public sealed class DysonMcpOAuthTokenCache : ITokenCache
{
    internal const string Purpose = "mcp-oauth";

    private readonly IDysonMcpOAuthCredentialRepository _repository;
    private readonly DysonPluginVariableProtector _protector;
    private readonly string _subjectId;
    private readonly Guid _workDirectoryId;
    private readonly string _serverId;
    private readonly string _resourceUri;
    private readonly string _scope;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TokenContainer? _cached;
    private bool _loaded;
    private int _storeCount;

    public DysonMcpOAuthTokenCache(
        IDysonMcpOAuthCredentialRepository repository,
        DysonPluginVariableProtector protector,
        string subjectId,
        Guid workDirectoryId,
        string serverId,
        string resourceUri,
        bool startEmpty = false)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceUri);
        if (workDirectoryId == Guid.Empty) throw new ArgumentException("Work directory id is required.", nameof(workDirectoryId));
        _subjectId = subjectId;
        _workDirectoryId = workDirectoryId;
        _serverId = serverId;
        _resourceUri = resourceUri;
        _scope = string.Create(CultureInfo.InvariantCulture, $"{subjectId}|{workDirectoryId:D}|{serverId}|{resourceUri}");
        // A sign-in in progress: the SDK must see no tokens (or it reuses them), while the stored row stays until a store replaces it.
        _loaded = startEmpty;
    }

    /// <summary>Raised after tokens were stored (the SDK completed a sign-in or a refresh).</summary>
    public event Action? TokensStored;

    /// <summary>Number of <see cref="StoreTokensAsync"/> calls on this instance.</summary>
    public int StoreCount => Volatile.Read(ref _storeCount);

    /// <summary>Message of the last failed persist (tokens stay usable in memory); null when the last persist worked.</summary>
    public string? LastPersistError { get; private set; }

    public async ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _loaded)) return _cached;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded) return _cached;
            var loaded = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            _cached = loaded.IsError ? null : loaded.Value?.Tokens;
            // A failed read is not cached, so the next request retries the DB.
            if (!loaded.IsError) Volatile.Write(ref _loaded, true);
            return _cached;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Serialized exactly as the SDK handed it over: do not normalize AuthorizationServer (the SDK ignores the cache otherwise).
            _cached = tokens;
            Volatile.Write(ref _loaded, true);
            LastPersistError = await PersistAsync(tokens, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        Interlocked.Increment(ref _storeCount);
        TokensStored?.Invoke();
    }

    /// <summary>Reads and decrypts the stored row (for revocation / display). Bypasses the memory copy.</summary>
    public async Task<Result<DysonMcpOAuthStoredCredential?, string>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Records the revocation endpoint / DCR callback port on the stored row. No row is a successful no-op.</summary>
    public Task<VoidResult<string>> SetEndpointsAsync(string? revocationEndpoint, int? callbackPort, CancellationToken cancellationToken = default) =>
        _repository.SetEndpointsAsync(_subjectId, _workDirectoryId, _serverId, revocationEndpoint, callbackPort, cancellationToken);

    /// <summary>Deletes the stored row and the in-memory copy (sign-out).</summary>
    public async Task<VoidResult<string>> DeleteAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var deleted = await _repository.DeleteAsync(_subjectId, _workDirectoryId, _serverId, cancellationToken).ConfigureAwait(false);
            if (deleted.IsError) return deleted;
            _cached = null;
            Volatile.Write(ref _loaded, true);
            return VoidResult<string>.Success;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Result<DysonMcpOAuthStoredCredential?, string>> LoadCoreAsync(CancellationToken cancellationToken)
    {
        var row = await _repository.GetAsync(_subjectId, _workDirectoryId, _serverId, cancellationToken).ConfigureAwait(false);
        if (row.IsError) return Result<DysonMcpOAuthStoredCredential?, string>.AsError(row.Error);
        var entity = row.Value;
        if (entity is null) return Result<DysonMcpOAuthStoredCredential?, string>.AsValue(null);
        if (!string.Equals(entity.ResourceUri, _resourceUri, StringComparison.Ordinal))
        {
            // The configured url changed: the token was issued for another resource and must not be sent here.
            var deleted = await _repository.DeleteAsync(_subjectId, _workDirectoryId, _serverId, cancellationToken).ConfigureAwait(false);
            return deleted.IsError
                ? Result<DysonMcpOAuthStoredCredential?, string>.AsError(deleted.Error)
                : Result<DysonMcpOAuthStoredCredential?, string>.AsValue(null);
        }
        var clear = _protector.Unprotect(Purpose, _scope, entity.ProtectedValue);
        if (clear.IsError) return Result<DysonMcpOAuthStoredCredential?, string>.AsError("Stored MCP OAuth credential could not be decrypted.");
        TokenContainer? tokens;
        try
        {
            tokens = JsonSerializer.Deserialize<TokenContainer>(clear.Value);
        }
        catch (JsonException)
        {
            tokens = null;
        }
        if (tokens is null) return Result<DysonMcpOAuthStoredCredential?, string>.AsError("Stored MCP OAuth credential is invalid.");
        return Result<DysonMcpOAuthStoredCredential?, string>.AsValue(new DysonMcpOAuthStoredCredential(
            tokens, entity.AuthorizationServer, entity.RevocationEndpoint, entity.CallbackPort, entity.GrantedScopes, entity.ExpiresUtc));
    }

    private async Task<string?> PersistAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        var sealedValue = _protector.Protect(Purpose, _scope, JsonSerializer.Serialize(tokens));
        if (sealedValue.IsError) return sealedValue.Error;
        DateTime? expiresUtc = tokens.ExpiresIn is > 0 and var seconds
            ? tokens.ObtainedAt.UtcDateTime.AddSeconds(seconds)
            : null;
        var stored = await _repository.UpsertAsync(
            _subjectId, _workDirectoryId, _serverId, _resourceUri,
            tokens.AuthorizationServer ?? "", tokens.Scope, expiresUtc, sealedValue.Value, cancellationToken).ConfigureAwait(false);
        return stored.IsError ? stored.Error : null;
    }
}

/// <summary>Decrypted dynamically registered OAuth client (RFC 7591). Never log or serialize this.</summary>
public sealed record DysonMcpOAuthClientRegistration(
    string Issuer,
    string ClientId,
    string? ClientSecret,
    string RegistrationEndpoint,
    string RedirectUri,
    string TokenEndpointAuthMethod,
    DateTime? ClientSecretExpiresUtc);

/// <summary>
/// Subject-bound access to per-issuer DCR clients. The client id and secret are sealed together with associated
/// data <c>mcp-oauth-client|{subject}|{issuer}</c>, so a row copied to another subject or issuer fails to decrypt.
/// </summary>
public sealed class DysonMcpOAuthClientStore(
    IDysonMcpOAuthCredentialRepository repository,
    DysonPluginVariableProtector protector,
    string subjectId)
{
    internal const string Purpose = "mcp-oauth-client";

    private readonly IDysonMcpOAuthCredentialRepository _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    private readonly DysonPluginVariableProtector _protector = protector ?? throw new ArgumentNullException(nameof(protector));
    private readonly string _subjectId = string.IsNullOrWhiteSpace(subjectId) ? throw new ArgumentException("Subject id is required.", nameof(subjectId)) : subjectId;

    public async Task<Result<DysonMcpOAuthClientRegistration?, string>> GetAsync(string issuer, CancellationToken cancellationToken = default)
    {
        var row = await _repository.GetClientAsync(_subjectId, issuer, cancellationToken).ConfigureAwait(false);
        if (row.IsError) return Result<DysonMcpOAuthClientRegistration?, string>.AsError(row.Error);
        var entity = row.Value;
        if (entity is null) return Result<DysonMcpOAuthClientRegistration?, string>.AsValue(null);
        var clear = _protector.Unprotect(Purpose, Scope(issuer), entity.ProtectedValue);
        if (clear.IsError) return Result<DysonMcpOAuthClientRegistration?, string>.AsError("Stored MCP OAuth client could not be decrypted.");
        Secret? secret;
        try
        {
            secret = JsonSerializer.Deserialize<Secret>(clear.Value);
        }
        catch (JsonException)
        {
            secret = null;
        }
        if (secret is null || string.IsNullOrWhiteSpace(secret.ClientId))
            return Result<DysonMcpOAuthClientRegistration?, string>.AsError("Stored MCP OAuth client is invalid.");
        return Result<DysonMcpOAuthClientRegistration?, string>.AsValue(new DysonMcpOAuthClientRegistration(
            entity.Issuer, secret.ClientId, secret.ClientSecret, entity.RegistrationEndpoint, entity.RedirectUri,
            entity.TokenEndpointAuthMethod, entity.ClientSecretExpiresUtc));
    }

    public Task<VoidResult<string>> UpsertAsync(DysonMcpOAuthClientRegistration client, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (string.IsNullOrWhiteSpace(client.Issuer) || string.IsNullOrWhiteSpace(client.ClientId))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth client issuer and client id are required."));
        var sealedValue = _protector.Protect(Purpose, Scope(client.Issuer), JsonSerializer.Serialize(new Secret(client.ClientId, client.ClientSecret)));
        if (sealedValue.IsError) return Task.FromResult(VoidResult<string>.AsError(sealedValue.Error));
        return _repository.UpsertClientAsync(
            _subjectId, client.Issuer, client.RegistrationEndpoint, client.RedirectUri, client.TokenEndpointAuthMethod,
            client.ClientSecretExpiresUtc, sealedValue.Value, cancellationToken);
    }

    public Task<VoidResult<string>> DeleteAsync(string issuer, CancellationToken cancellationToken = default) =>
        _repository.DeleteClientAsync(_subjectId, issuer, cancellationToken);

    private string Scope(string issuer) => $"{_subjectId}|{issuer}";

    private sealed record Secret(string ClientId, string? ClientSecret);
}
