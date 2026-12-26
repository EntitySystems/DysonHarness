using System.Text;
using DysonHarness;
using ModelContextProtocol.Authentication;

namespace Harness.Tests;

public sealed class DysonMcpOAuthStorageTests
{
    private const string Subject = "subject-a";
    private const string ServerId = "elevenlabs";
    private const string Resource = "https://api.elevenlabs.io/v1/mcp";
    private const string Issuer = "https://api.us.elevenlabs.io";
    private const string AccessSentinel = "ACCESS-SENTINEL-8f3a91c2";
    private const string RefreshSentinel = "REFRESH-SENTINEL-77d0be41";

    private static TokenContainer Tokens() => new()
    {
        TokenType = "Bearer",
        AccessToken = AccessSentinel,
        RefreshToken = RefreshSentinel,
        ExpiresIn = 3600,
        Scope = "convai_read text_to_speech",
        ObtainedAt = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
        ClientId = "https://entitysystems.github.io/dysonharness-oauth-client/client.json",
        TokenEndpointAuthMethod = "none",
        // Verbatim, deliberately not normalized (no trailing slash difference tolerated by the SDK).
        AuthorizationServer = Issuer + "/",
    };

    private sealed class Env : IAsyncDisposable
    {
        private readonly Microsoft.Data.Sqlite.SqliteConnection _connection;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dyson-mcp-oauth-{Guid.NewGuid():N}");

        public Env()
        {
            Accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            Repository = new DysonMcpOAuthCredentialRepository(Accessor);
            Directory.CreateDirectory(_dir);
            Protector = new DysonPluginVariableProtector(Path.Combine(_dir, "key", "variables.key"));
        }

        public DysonDbAccessor Accessor { get; }
        public DysonMcpOAuthCredentialRepository Repository { get; }
        public DysonPluginVariableProtector Protector { get; }

        public async Task<Guid> CreateWorkDirectoryAsync(string subject, string name)
        {
            var path = Path.Combine(_dir, name);
            Directory.CreateDirectory(path);
            var created = await DysonTempDb.WorkDirectories(Accessor, DysonTempDb.Subject(subject)).CreateAsync(path, name);
            Assert.False(created.IsError, created.IsError ? created.Error : null);
            return created.Value;
        }

        public DysonMcpOAuthTokenCache Cache(string subject, Guid workDir, string serverId = ServerId, string resource = Resource) =>
            new(Repository, Protector, subject, workDir, serverId, resource);

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort temp cleanup */ }
        }
    }

    [Fact]
    public async Task CountByAuthorizationServer_CountsPerSubject_WithOrWithoutTrailingSlash()
    {
        await using var env = new Env();
        var wd = await env.CreateWorkDirectoryAsync(Subject, "wdc");
        await env.Cache(Subject, wd).StoreTokensAsync(Tokens(), CancellationToken.None); // stored with a trailing slash
        await env.Cache(Subject, wd, "second", "https://other.example/mcp").StoreTokensAsync(Tokens(), CancellationToken.None);

        Assert.Equal(2, (await env.Repository.CountByAuthorizationServerAsync(Subject, Issuer)).Value);
        Assert.Equal(2, (await env.Repository.CountByAuthorizationServerAsync(Subject, Issuer + "/")).Value);
        Assert.Equal(0, (await env.Repository.CountByAuthorizationServerAsync(Subject, "https://nobody.example")).Value);
        Assert.Equal(0, (await env.Repository.CountByAuthorizationServerAsync("subject-b", Issuer)).Value);
    }

    [Fact]
    public async Task TokenCache_RoundTrip_EncryptedAtRest()
    {
        await using var env = new Env();
        var workDir = await env.CreateWorkDirectoryAsync(Subject, "wd1");
        var otherWorkDir = await env.CreateWorkDirectoryAsync(Subject, "wd2");
        var cache = env.Cache(Subject, workDir);
        var stored = 0;
        cache.TokensStored += () => stored++;

        Assert.Null(await cache.GetTokensAsync(CancellationToken.None));
        await cache.StoreTokensAsync(Tokens(), CancellationToken.None);
        Assert.Equal(1, stored);
        Assert.Equal(1, cache.StoreCount);
        Assert.Null(cache.LastPersistError);

        var row = (await env.Repository.GetAsync(Subject, workDir, ServerId)).Value;
        Assert.NotNull(row);
        Assert.Equal(Resource, row!.ResourceUri);
        Assert.Equal(Issuer + "/", row.AuthorizationServer);
        Assert.Equal("convai_read text_to_speech", row.GrantedScopes);
        Assert.Equal(new DateTime(2026, 12, 20, 11, 0, 0, DateTimeKind.Utc), row.ExpiresUtc);
        Assert.Equal(DateTimeKind.Utc, row.UpdatedUtc.Kind);

        // Encrypted at rest: neither token appears in the stored bytes, as UTF-8 or as text.
        foreach (var sentinel in new[] { AccessSentinel, RefreshSentinel })
        {
            Assert.False(row.ProtectedValue.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sentinel)) >= 0);
            Assert.DoesNotContain(sentinel, Encoding.UTF8.GetString(row.ProtectedValue), StringComparison.Ordinal);
        }

        // A fresh cache (new process) restores the exact container, including the verbatim authorization server.
        var restored = await env.Cache(Subject, workDir).GetTokensAsync(CancellationToken.None);
        Assert.NotNull(restored);
        Assert.Equal(AccessSentinel, restored!.AccessToken);
        Assert.Equal(RefreshSentinel, restored.RefreshToken);
        Assert.Equal(Issuer + "/", restored.AuthorizationServer);
        Assert.Equal(Tokens().ClientId, restored.ClientId);
        Assert.Equal("none", restored.TokenEndpointAuthMethod);

        // Decrypts only under the same subject / work directory / server / resource.
        Assert.Null(await env.Cache("subject-b", workDir).GetTokensAsync(CancellationToken.None));
        Assert.Null(await env.Cache(Subject, otherWorkDir).GetTokensAsync(CancellationToken.None));
        Assert.Null(await env.Cache(Subject, workDir, serverId: "other").GetTokensAsync(CancellationToken.None));

        // A row moved to another server id / work directory fails authentication instead of yielding tokens.
        var foreign = env.Cache(Subject, otherWorkDir, serverId: "moved");
        Assert.False((await env.Repository.UpsertAsync(
            Subject, otherWorkDir, "moved", Resource, Issuer, null, null, row.ProtectedValue)).IsError);
        Assert.Null(await foreign.GetTokensAsync(CancellationToken.None));
        var foreignLoad = await foreign.LoadAsync();
        Assert.True(foreignLoad.IsError);
        Assert.DoesNotContain(AccessSentinel, foreignLoad.Error, StringComparison.Ordinal);

        // Endpoint metadata, decrypted view and delete for sign-out.
        Assert.False((await cache.SetEndpointsAsync("https://api.us.elevenlabs.io/v1/oauth/revoke", 4455)).IsError);
        var loaded = (await cache.LoadAsync()).Value;
        Assert.NotNull(loaded);
        Assert.Equal(RefreshSentinel, loaded!.Tokens.RefreshToken);
        Assert.Equal("https://api.us.elevenlabs.io/v1/oauth/revoke", loaded.RevocationEndpoint);
        Assert.Equal(4455, loaded.CallbackPort);

        // Storing again (refresh) keeps the endpoint metadata.
        await cache.StoreTokensAsync(Tokens(), CancellationToken.None);
        Assert.Equal("https://api.us.elevenlabs.io/v1/oauth/revoke", (await cache.LoadAsync()).Value!.RevocationEndpoint);

        Assert.False((await cache.DeleteAsync()).IsError);
        Assert.Null(await cache.GetTokensAsync(CancellationToken.None));
        Assert.Null((await env.Repository.GetAsync(Subject, workDir, ServerId)).Value);
    }

    [Fact]
    public async Task UrlChange_InvalidatesCredential()
    {
        await using var env = new Env();
        var workDir = await env.CreateWorkDirectoryAsync(Subject, "wd1");
        await env.Cache(Subject, workDir).StoreTokensAsync(Tokens(), CancellationToken.None);
        Assert.NotNull((await env.Repository.GetAsync(Subject, workDir, ServerId)).Value);

        // The configured url changed: the token was issued for another resource.
        var changed = env.Cache(Subject, workDir, resource: "https://api.eu.residency.elevenlabs.io/v1/mcp");
        Assert.Null(await changed.GetTokensAsync(CancellationToken.None));

        // The stale row is deleted, so even the original url no longer finds it.
        Assert.Null((await env.Repository.GetAsync(Subject, workDir, ServerId)).Value);
        Assert.Null(await env.Cache(Subject, workDir).GetTokensAsync(CancellationToken.None));
    }

    [Fact]
    public async Task OAuthClientRow_EncryptedAtRest_BoundToSubjectAndIssuer()
    {
        await using var env = new Env();
        const string clientId = "client-id-sentinel-31b7";
        const string clientSecret = "CLIENT-SECRET-SENTINEL-c0ffee";
        var store = new DysonMcpOAuthClientStore(env.Repository, env.Protector, Subject);
        var expires = new DateTime(2027, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        Assert.Null((await store.GetAsync(Issuer)).Value);
        Assert.False((await store.UpsertAsync(new DysonMcpOAuthClientRegistration(
            Issuer, clientId, clientSecret, Issuer + "/register", "http://127.0.0.1:4455/callback", "client_secret_post", expires))).IsError);

        var row = (await env.Repository.GetClientAsync(Subject, Issuer)).Value;
        Assert.NotNull(row);
        Assert.Equal("http://127.0.0.1:4455/callback", row!.RedirectUri);
        Assert.Equal("client_secret_post", row.TokenEndpointAuthMethod);
        Assert.Equal(expires, row.ClientSecretExpiresUtc);
        foreach (var sentinel in new[] { clientId, clientSecret })
        {
            Assert.False(row.ProtectedValue.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sentinel)) >= 0);
            Assert.DoesNotContain(sentinel, Encoding.UTF8.GetString(row.ProtectedValue), StringComparison.Ordinal);
        }

        var got = (await store.GetAsync(Issuer)).Value;
        Assert.NotNull(got);
        Assert.Equal(clientId, got!.ClientId);
        Assert.Equal(clientSecret, got.ClientSecret);

        // Bound to subject: another subject sees no row for the same issuer.
        var otherSubject = new DysonMcpOAuthClientStore(env.Repository, env.Protector, "subject-b");
        Assert.Null((await otherSubject.GetAsync(Issuer)).Value);

        // Bound to issuer: the same ciphertext copied under another issuer or subject fails authentication.
        const string otherIssuer = "https://auth.other.example";
        Assert.False((await env.Repository.UpsertClientAsync(
            Subject, otherIssuer, "https://auth.other.example/register", "http://127.0.0.1:4455/callback", "none", null, row.ProtectedValue)).IsError);
        var movedIssuer = await store.GetAsync(otherIssuer);
        Assert.True(movedIssuer.IsError);
        Assert.DoesNotContain(clientSecret, movedIssuer.Error, StringComparison.Ordinal);
        Assert.False((await env.Repository.UpsertClientAsync(
            "subject-b", Issuer, Issuer + "/register", "http://127.0.0.1:4455/callback", "none", null, row.ProtectedValue)).IsError);
        Assert.True((await otherSubject.GetAsync(Issuer)).IsError);

        // Upsert replaces in place (unique per subject + issuer); delete removes only that row.
        Assert.False((await store.UpsertAsync(new DysonMcpOAuthClientRegistration(
            Issuer, "new-client", null, Issuer + "/register", "http://127.0.0.1:5566/callback", "none", null))).IsError);
        var replaced = (await store.GetAsync(Issuer)).Value;
        Assert.Equal("new-client", replaced!.ClientId);
        Assert.Null(replaced.ClientSecret);
        Assert.Null(replaced.ClientSecretExpiresUtc);
        Assert.False((await store.DeleteAsync(Issuer)).IsError);
        Assert.Null((await store.GetAsync(Issuer)).Value);
        Assert.NotNull((await env.Repository.GetClientAsync("subject-b", Issuer)).Value);
    }

    [Fact]
    public async Task WorkDirectoryDelete_CascadesCredentialRows()
    {
        await using var env = new Env();
        var workDir = await env.CreateWorkDirectoryAsync(Subject, "wd1");
        await env.Cache(Subject, workDir).StoreTokensAsync(Tokens(), CancellationToken.None);

        var removed = await DysonTempDb.WorkDirectories(env.Accessor, DysonTempDb.Subject(Subject)).DeleteAsync(workDir);
        Assert.False(removed.IsError, removed.IsError ? removed.Error : null);
        Assert.Null((await env.Repository.GetAsync(Subject, workDir, ServerId)).Value);
    }
}
