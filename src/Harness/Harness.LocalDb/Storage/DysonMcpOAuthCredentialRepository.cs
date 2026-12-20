using Microsoft.EntityFrameworkCore;

namespace DysonHarness;

/// <summary>
/// LocalDb storage for MCP OAuth token rows and per-issuer DCR clients. Singleton-safe: only needs the
/// <see cref="DysonDbAccessor"/>; the subject is passed on every call and filters every query.
/// </summary>
public sealed class DysonMcpOAuthCredentialRepository(DysonDbAccessor accessor) : IDysonMcpOAuthCredentialRepository
{
    private readonly DysonDbAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));

    public Task<Result<DysonMcpOAuthCredentialEntity?, string>> GetAsync(
        string subjectId, Guid workDirectoryId, string serverId, CancellationToken cancellationToken = default)
    {
        if (!ValidScope(subjectId, workDirectoryId, serverId))
            return Task.FromResult(Result<DysonMcpOAuthCredentialEntity?, string>.AsError("MCP OAuth credential scope is invalid."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthCredentials.AsNoTracking().FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.WorkDirectoryId == workDirectoryId && x.ServerId == serverId, ct).ConfigureAwait(false);
                if (entity is not null)
                {
                    entity.CreatedUtc = DateTime.SpecifyKind(entity.CreatedUtc, DateTimeKind.Utc);
                    entity.UpdatedUtc = DateTime.SpecifyKind(entity.UpdatedUtc, DateTimeKind.Utc);
                    if (entity.ExpiresUtc is { } exp) entity.ExpiresUtc = DateTime.SpecifyKind(exp, DateTimeKind.Utc);
                }
                return Result<DysonMcpOAuthCredentialEntity?, string>.AsValue(entity);
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return Result<DysonMcpOAuthCredentialEntity?, string>.AsError("Failed to load MCP OAuth credential.");
            }
        }, cancellationToken);
    }

    public Task<VoidResult<string>> UpsertAsync(
        string subjectId, Guid workDirectoryId, string serverId, string resourceUri, string authorizationServer,
        string? grantedScopes, DateTime? expiresUtc, byte[] protectedValue, CancellationToken cancellationToken = default)
    {
        if (!ValidScope(subjectId, workDirectoryId, serverId))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth credential scope is invalid."));
        if (string.IsNullOrWhiteSpace(resourceUri))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth resource URI is required."));
        if (string.IsNullOrWhiteSpace(authorizationServer))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth authorization server is required."));
        if (protectedValue is null || protectedValue.Length == 0)
            return Task.FromResult(VoidResult<string>.AsError("Protected MCP OAuth value is required."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthCredentials.FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.WorkDirectoryId == workDirectoryId && x.ServerId == serverId, ct).ConfigureAwait(false);
                var now = DateTime.UtcNow;
                if (entity is null)
                {
                    entity = new DysonMcpOAuthCredentialEntity
                    {
                        Id = Guid.NewGuid(), SubjectId = subjectId, WorkDirectoryId = workDirectoryId,
                        ServerId = serverId, CreatedUtc = now,
                    };
                    db.McpOAuthCredentials.Add(entity);
                }
                entity.ResourceUri = resourceUri;
                entity.AuthorizationServer = authorizationServer;
                entity.GrantedScopes = grantedScopes;
                entity.ExpiresUtc = expiresUtc?.ToUniversalTime();
                entity.ProtectedValue = [.. protectedValue];
                entity.UpdatedUtc = now;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return VoidResult<string>.Success;
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return VoidResult<string>.AsError("Failed to store MCP OAuth credential.");
            }
        }, cancellationToken);
    }

    public Task<VoidResult<string>> SetEndpointsAsync(
        string subjectId, Guid workDirectoryId, string serverId, string? revocationEndpoint, int? callbackPort,
        CancellationToken cancellationToken = default)
    {
        if (!ValidScope(subjectId, workDirectoryId, serverId))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth credential scope is invalid."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthCredentials.FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.WorkDirectoryId == workDirectoryId && x.ServerId == serverId, ct).ConfigureAwait(false);
                if (entity is null) return VoidResult<string>.Success;
                entity.RevocationEndpoint = revocationEndpoint;
                entity.CallbackPort = callbackPort;
                entity.UpdatedUtc = DateTime.UtcNow;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return VoidResult<string>.Success;
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return VoidResult<string>.AsError("Failed to update MCP OAuth credential.");
            }
        }, cancellationToken);
    }

    public Task<VoidResult<string>> DeleteAsync(
        string subjectId, Guid workDirectoryId, string serverId, CancellationToken cancellationToken = default)
    {
        if (!ValidScope(subjectId, workDirectoryId, serverId))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth credential scope is invalid."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthCredentials.FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.WorkDirectoryId == workDirectoryId && x.ServerId == serverId, ct).ConfigureAwait(false);
                if (entity is not null)
                {
                    db.McpOAuthCredentials.Remove(entity);
                    await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                }
                return VoidResult<string>.Success;
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return VoidResult<string>.AsError("Failed to delete MCP OAuth credential.");
            }
        }, cancellationToken);
    }

    public Task<Result<int, string>> CountByAuthorizationServerAsync(
        string subjectId, string authorizationServer, CancellationToken cancellationToken = default)
    {
        if (!ValidClientScope(subjectId, authorizationServer))
            return Task.FromResult(Result<int, string>.AsError("MCP OAuth credential scope is invalid."));
        var plain = authorizationServer.TrimEnd('/');
        string[] keys = [plain, plain + "/"];
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var count = await db.McpOAuthCredentials.AsNoTracking()
                    .CountAsync(x => x.SubjectId == subjectId && keys.Contains(x.AuthorizationServer), ct).ConfigureAwait(false);
                return Result<int, string>.AsValue(count);
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return Result<int, string>.AsError("Failed to count MCP OAuth credentials.");
            }
        }, cancellationToken);
    }

    public Task<Result<DysonMcpOAuthClientEntity?, string>> GetClientAsync(
        string subjectId, string issuer, CancellationToken cancellationToken = default)
    {
        if (!ValidClientScope(subjectId, issuer))
            return Task.FromResult(Result<DysonMcpOAuthClientEntity?, string>.AsError("MCP OAuth client scope is invalid."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthClients.AsNoTracking().FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.Issuer == issuer, ct).ConfigureAwait(false);
                if (entity is not null)
                {
                    entity.CreatedUtc = DateTime.SpecifyKind(entity.CreatedUtc, DateTimeKind.Utc);
                    entity.UpdatedUtc = DateTime.SpecifyKind(entity.UpdatedUtc, DateTimeKind.Utc);
                    if (entity.ClientSecretExpiresUtc is { } exp)
                        entity.ClientSecretExpiresUtc = DateTime.SpecifyKind(exp, DateTimeKind.Utc);
                }
                return Result<DysonMcpOAuthClientEntity?, string>.AsValue(entity);
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return Result<DysonMcpOAuthClientEntity?, string>.AsError("Failed to load MCP OAuth client.");
            }
        }, cancellationToken);
    }

    public Task<VoidResult<string>> UpsertClientAsync(
        string subjectId, string issuer, string registrationEndpoint, string redirectUri, string tokenEndpointAuthMethod,
        DateTime? clientSecretExpiresUtc, byte[] protectedValue, CancellationToken cancellationToken = default)
    {
        if (!ValidClientScope(subjectId, issuer))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth client scope is invalid."));
        if (string.IsNullOrWhiteSpace(registrationEndpoint) || string.IsNullOrWhiteSpace(redirectUri) || string.IsNullOrWhiteSpace(tokenEndpointAuthMethod))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth client registration details are required."));
        if (protectedValue is null || protectedValue.Length == 0)
            return Task.FromResult(VoidResult<string>.AsError("Protected MCP OAuth client value is required."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthClients.FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.Issuer == issuer, ct).ConfigureAwait(false);
                var now = DateTime.UtcNow;
                if (entity is null)
                {
                    entity = new DysonMcpOAuthClientEntity
                    {
                        Id = Guid.NewGuid(), SubjectId = subjectId, Issuer = issuer, CreatedUtc = now,
                    };
                    db.McpOAuthClients.Add(entity);
                }
                entity.RegistrationEndpoint = registrationEndpoint;
                entity.RedirectUri = redirectUri;
                entity.TokenEndpointAuthMethod = tokenEndpointAuthMethod;
                entity.ClientSecretExpiresUtc = clientSecretExpiresUtc?.ToUniversalTime();
                entity.ProtectedValue = [.. protectedValue];
                entity.UpdatedUtc = now;
                await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                return VoidResult<string>.Success;
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return VoidResult<string>.AsError("Failed to store MCP OAuth client.");
            }
        }, cancellationToken);
    }

    public Task<VoidResult<string>> DeleteClientAsync(
        string subjectId, string issuer, CancellationToken cancellationToken = default)
    {
        if (!ValidClientScope(subjectId, issuer))
            return Task.FromResult(VoidResult<string>.AsError("MCP OAuth client scope is invalid."));
        return _accessor.RunAsync(async (db, ct) =>
        {
            try
            {
                var entity = await db.McpOAuthClients.FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.Issuer == issuer, ct).ConfigureAwait(false);
                if (entity is not null)
                {
                    db.McpOAuthClients.Remove(entity);
                    await DysonDbAccessor.SaveChangesAsync(db, ct).ConfigureAwait(false);
                }
                return VoidResult<string>.Success;
            }
            catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
            {
                return VoidResult<string>.AsError("Failed to delete MCP OAuth client.");
            }
        }, cancellationToken);
    }

    private static bool ValidScope(string subjectId, Guid workDirectoryId, string serverId) =>
        !string.IsNullOrWhiteSpace(subjectId) && subjectId != DysonSubjects.Shared
        && workDirectoryId != Guid.Empty && !string.IsNullOrWhiteSpace(serverId);

    private static bool ValidClientScope(string subjectId, string issuer) =>
        !string.IsNullOrWhiteSpace(subjectId) && subjectId != DysonSubjects.Shared && !string.IsNullOrWhiteSpace(issuer);
}
