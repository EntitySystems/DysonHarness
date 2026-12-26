using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using DysonHarness;
using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>In-process MCP server + OAuth authorization server (CIMD / DCR / PKCE toggles). No sockets, no real browser.</summary>
internal sealed class FakeMcpOAuthServer : HttpMessageHandler
{
    public const string McpUrl = "https://mcp.test/mcp";
    public const string AuthUrl = "https://auth.test";

    public bool Cimd { get; set; } = true;
    public bool Dcr { get; set; }
    public bool S256 { get; set; } = true;
    public int McpStatus { get; set; }
    public int ExpiresIn { get; set; } = 3600;
    public bool RefreshFails { get; set; }
    public int RevokeStatus { get; set; } = 200;
    public long SecretExpiresAt { get; set; }
    /// <summary>Auth method the AS assigns at registration (the SDK asks for client_secret_post; an AS may answer none).</summary>
    public string DcrAuthMethod { get; set; } = "none";
    public string? DcrSecret { get; set; }
    public string AccessPrefix { get; set; } = "AT-";
    public string RefreshPrefix { get; set; } = "RT-";
    public bool IssParameterSupported { get; set; } = true;
    /// <summary>False = the MCP endpoint needs no bearer (an API-key / open server).</summary>
    public bool AuthRequired { get; set; } = true;
    /// <summary>Non-zero = a JSON-RPC <c>ping</c> POST answers this status (a server that rejects ping with 400/405 but serves initialize).</summary>
    public int PingStatus { get; set; }
    /// <summary>The pre-flight probe succeeds without a bearer while every other request still needs one (probe 2xx, then initialize 401).</summary>
    public bool ProbeWithoutAuth { get; set; }
    /// <summary>Non-null = the pre-flight probe POSTed to <c>/mcp</c> is answered 307 to this path (a <c>/mcp</c> to <c>/mcp/</c> redirect).</summary>
    public string? RedirectProbeTo { get; set; }
    /// <summary>POSTs without this header answer 400 (an <c>X-Api-Key</c> server).</summary>
    public string? RequiredHeader { get; set; }
    /// <summary>PRM authorization_servers entry (default <see cref="AuthUrl"/>).</summary>
    public string? PrmAuthServer { get; set; }
    /// <summary>AS metadata <c>issuer</c> (default <see cref="AuthUrl"/>).</summary>
    public string? MetadataIssuer { get; set; }
    public string? RevocationEndpointOverride { get; set; }
    /// <summary><c>resource_metadata</c> of the 401 challenge (default: the https PRM of the MCP host).</summary>
    public string? ResourceMetadataUrl { get; set; }
    /// <summary>Non-null = every non-probe POST to the MCP path is answered 307 to this (absolute url, or a path on the same host).</summary>
    public string? RedirectPostsTo { get; set; }
    /// <summary>Every request that reached this fake: absolute uri, and whether it carried <c>X-Api-Key</c>.</summary>
    public ConcurrentQueue<(string Uri, bool ApiKey)> Seen { get; } = new();
    /// <summary>Body of the 400 the token endpoint answers for an authorization_code grant.</summary>
    public string? TokenErrorBody { get; set; }

    public void AllowToken(string token)
    {
        lock (_gate)
            _valid.Add(token);
    }
    public HashSet<string> RejectedClients { get; } = [];
    public ConcurrentQueue<string> Hits { get; } = new();
    public ConcurrentQueue<Dictionary<string, string>> TokenForms { get; } = new();
    public ConcurrentQueue<Dictionary<string, string>> RevokeForms { get; } = new();
    public ConcurrentQueue<string> RegisterBodies { get; } = new();

    private readonly object _gate = new();
    private readonly HashSet<string> _valid = [];
    private int _tokenN;
    private int _clientN;

    public int Count(string hit) => Hits.Count(h => h == hit);

    public IEnumerable<string> ValidTokens
    {
        get { lock (_gate) return _valid.ToArray(); }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Hits.Enqueue($"{request.Method} {uri.Host}{uri.AbsolutePath}");
        Seen.Enqueue((uri.AbsoluteUri, request.Headers.Contains("X-Api-Key")));
        return uri.Host switch
        {
            "mcp.test" => HandleMcp(request, uri, body),
            "auth.test" or "auth2.test" => HandleAuth(request, uri, body),
            "other.test" => new HttpResponseMessage(HttpStatusCode.OK),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private HttpResponseMessage HandleMcp(HttpRequestMessage request, Uri uri, string body)
    {
        if (uri.AbsolutePath.StartsWith("/.well-known/oauth-protected-resource", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, $$"""{"resource":"{{McpUrl}}","authorization_servers":["{{PrmAuthServer ?? AuthUrl}}"],"scopes_supported":["read"]}""");

        if (McpStatus != 0)
            return new HttpResponseMessage((HttpStatusCode)McpStatus);
        if (request.Method != HttpMethod.Post)
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        if (RequiredHeader is not null && !request.Headers.Contains(RequiredHeader))
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        var isProbe = body.Contains("dyson-preflight", StringComparison.Ordinal);
        if (!isProbe && RedirectPostsTo is not null && uri.AbsolutePath == "/mcp")
        {
            var elsewhere = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            elsewhere.Headers.Location = new Uri(RedirectPostsTo, UriKind.RelativeOrAbsolute);
            return elsewhere;
        }

        if (isProbe && RedirectProbeTo is not null && uri.AbsolutePath != RedirectProbeTo)
        {
            var moved = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            moved.Headers.Location = new Uri(RedirectProbeTo, UriKind.Relative);
            return moved;
        }

        if (PingStatus != 0 && body.Contains("\"method\":\"ping\"", StringComparison.Ordinal))
            return new HttpResponseMessage((HttpStatusCode)PingStatus);

        var bearer = request.Headers.Authorization?.ToString();
        bool ok;
        lock (_gate)
            ok = !AuthRequired || (isProbe && ProbeWithoutAuth)
                || (bearer is not null && bearer.StartsWith("Bearer ", StringComparison.Ordinal) && _valid.Contains(bearer[7..]));
        if (!ok)
        {
            var denied = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            denied.Headers.TryAddWithoutValidation(
                "WWW-Authenticate",
                $"Bearer resource_metadata=\"{ResourceMetadataUrl ?? "https://mcp.test/.well-known/oauth-protected-resource/mcp"}\"");
            return denied;
        }

        var node = JsonNode.Parse(body);
        var method = node?["method"]?.GetValue<string>();
        var id = node?["id"];
        if (id is null)
            return new HttpResponseMessage(HttpStatusCode.Accepted);

        JsonObject reply = new() { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
        switch (method)
        {
            case "initialize":
                reply["result"] = new JsonObject
                {
                    ["protocolVersion"] = node!["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "fake", ["version"] = "1" },
                };
                break;
            case "tools/list":
                reply["result"] = new JsonObject
                {
                    ["tools"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "echo",
                        ["description"] = "Echo",
                        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    }),
                };
                break;
            case "ping":
                reply["result"] = new JsonObject();
                break;
            default:
                reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
                break;
        }

        return Json(HttpStatusCode.OK, reply.ToJsonString());
    }

    private HttpResponseMessage HandleAuth(HttpRequestMessage request, Uri uri, string body)
    {
        switch (uri.AbsolutePath)
        {
            case "/.well-known/oauth-authorization-server":
                var meta = new JsonObject
                {
                    ["issuer"] = MetadataIssuer ?? AuthUrl,
                    ["authorization_endpoint"] = AuthUrl + "/authorize",
                    ["token_endpoint"] = AuthUrl + "/token",
                    ["revocation_endpoint"] = RevocationEndpointOverride ?? AuthUrl + "/revoke",
                    ["response_types_supported"] = new JsonArray("code"),
                    ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
                    ["token_endpoint_auth_methods_supported"] = new JsonArray("none", "client_secret_post"),
                    ["client_id_metadata_document_supported"] = Cimd,
                    ["authorization_response_iss_parameter_supported"] = IssParameterSupported,
                };
                if (Dcr)
                    meta["registration_endpoint"] = AuthUrl + "/register";
                if (S256)
                    meta["code_challenge_methods_supported"] = new JsonArray("S256");
                return Json(HttpStatusCode.OK, meta.ToJsonString());

            case "/register":
                RegisterBodies.Enqueue(body);
                int n;
                lock (_gate)
                    n = ++_clientN;
                var redirects = JsonNode.Parse(body)?["redirect_uris"]?.DeepClone() ?? new JsonArray();
                var registered = new JsonObject
                {
                    ["client_id"] = $"dcr-{n}",
                    ["client_secret_expires_at"] = SecretExpiresAt,
                    ["token_endpoint_auth_method"] = DcrAuthMethod,
                    ["redirect_uris"] = redirects,
                };
                if (DcrSecret is not null)
                    registered["client_secret"] = DcrSecret;
                return Json(HttpStatusCode.Created, registered.ToJsonString());

            case "/token":
                var form = Form(body);
                if (!form.ContainsKey("client_id") && request.Headers.Authorization is { Scheme: "Basic" } basic && basic.Parameter is { } b64)
                    form["client_id"] = Encoding.UTF8.GetString(Convert.FromBase64String(b64)).Split(':')[0];
                TokenForms.Enqueue(form);
                if (form.TryGetValue("client_id", out var cid) && RejectedClients.Contains(cid))
                    return Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}""");
                if (form.GetValueOrDefault("grant_type") == "refresh_token")
                {
                    if (RefreshFails)
                        return Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
                }
                else if (TokenErrorBody is not null)
                {
                    return Json(HttpStatusCode.BadRequest, TokenErrorBody);
                }
                else if (form.GetValueOrDefault("code") != "good-code" || string.IsNullOrEmpty(form.GetValueOrDefault("code_verifier")))
                {
                    return Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
                }

                int t;
                lock (_gate)
                {
                    t = ++_tokenN;
                    _valid.Add($"{AccessPrefix}{t}");
                }

                return Json(HttpStatusCode.OK,
                    $$"""{"access_token":"{{AccessPrefix}}{{t}}","refresh_token":"{{RefreshPrefix}}{{t}}","token_type":"Bearer","expires_in":{{ExpiresIn}}}""");

            case "/revoke":
                var revoke = Form(body);
                RevokeForms.Enqueue(revoke);
                if (RevokeStatus == 200)
                {
                    lock (_gate)
                        _valid.Clear();
                }

                return new HttpResponseMessage((HttpStatusCode)RevokeStatus);

            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static Dictionary<string, string> Form(string body)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            map[key] = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
        }

        return map;
    }
}

/// <summary>Pass-through repository that can fail chosen calls (error-path tests).</summary>
internal sealed class FaultyOAuthRepository(IDysonMcpOAuthCredentialRepository inner) : IDysonMcpOAuthCredentialRepository
{
    public bool FailGet { get; set; }
    public bool FailSetEndpoints { get; set; }
    public bool FailUpsert { get; set; }

    public Task<Result<DysonMcpOAuthCredentialEntity?, string>> GetAsync(string subjectId, Guid workDirectoryId, string serverId, CancellationToken cancellationToken = default) =>
        FailGet
            ? Task.FromResult(Result<DysonMcpOAuthCredentialEntity?, string>.AsError("injected get failure"))
            : inner.GetAsync(subjectId, workDirectoryId, serverId, cancellationToken);

    public Task<VoidResult<string>> UpsertAsync(string subjectId, Guid workDirectoryId, string serverId, string resourceUri, string authorizationServer, string? grantedScopes, DateTime? expiresUtc, byte[] protectedValue, CancellationToken cancellationToken = default) =>
        FailUpsert
            ? Task.FromResult(VoidResult<string>.AsError("injected upsert failure"))
            : inner.UpsertAsync(subjectId, workDirectoryId, serverId, resourceUri, authorizationServer, grantedScopes, expiresUtc, protectedValue, cancellationToken);

    public Task<VoidResult<string>> SetEndpointsAsync(string subjectId, Guid workDirectoryId, string serverId, string? revocationEndpoint, int? callbackPort, CancellationToken cancellationToken = default) =>
        FailSetEndpoints
            ? Task.FromResult(VoidResult<string>.AsError("injected endpoints failure"))
            : inner.SetEndpointsAsync(subjectId, workDirectoryId, serverId, revocationEndpoint, callbackPort, cancellationToken);

    public Task<VoidResult<string>> DeleteAsync(string subjectId, Guid workDirectoryId, string serverId, CancellationToken cancellationToken = default) =>
        inner.DeleteAsync(subjectId, workDirectoryId, serverId, cancellationToken);

    public Task<Result<int, string>> CountByAuthorizationServerAsync(string subjectId, string authorizationServer, CancellationToken cancellationToken = default) =>
        inner.CountByAuthorizationServerAsync(subjectId, authorizationServer, cancellationToken);

    public Task<Result<DysonMcpOAuthClientEntity?, string>> GetClientAsync(string subjectId, string issuer, CancellationToken cancellationToken = default) =>
        inner.GetClientAsync(subjectId, issuer, cancellationToken);

    public Task<VoidResult<string>> UpsertClientAsync(string subjectId, string issuer, string registrationEndpoint, string redirectUri, string tokenEndpointAuthMethod, DateTime? clientSecretExpiresUtc, byte[] protectedValue, CancellationToken cancellationToken = default) =>
        inner.UpsertClientAsync(subjectId, issuer, registrationEndpoint, redirectUri, tokenEndpointAuthMethod, clientSecretExpiresUtc, protectedValue, cancellationToken);

    public Task<VoidResult<string>> DeleteClientAsync(string subjectId, string issuer, CancellationToken cancellationToken = default) =>
        inner.DeleteClientAsync(subjectId, issuer, cancellationToken);
}

[Collection("DysonCustomMcpHostRegistry")]
public sealed class DysonMcpOAuthTests
{
    private const string Id = "srv";
    private const string PlainConfig = """{"url":"https://mcp.test/mcp"}""";

    private sealed class Env : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly string _dir = Path.Combine(Path.GetTempPath(), $"dyson-mcp-oauth-flow-{Guid.NewGuid():N}");

        private Env(DysonHostingMode mode)
        {
            Accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            Repository = new DysonMcpOAuthCredentialRepository(Accessor);
            Directory.CreateDirectory(Path.Combine(_dir, "key"));
            Protector = new DysonPluginVariableProtector(Path.Combine(_dir, "key", "variables.key"));
            Root = Path.Combine(_dir, "wd");
            Directory.CreateDirectory(Root);
            Faulty = new FaultyOAuthRepository(Repository);
            Service = new DysonMcpOAuthService(Faulty, Protector, mode)
            {
                HttpHandler = () => Server,
                OpenUrl = OpenAsync,
            };
        }

        public DysonDbAccessor Accessor { get; }
        public DysonMcpOAuthCredentialRepository Repository { get; }
        internal FaultyOAuthRepository Faulty { get; }
        public DysonPluginVariableProtector Protector { get; }
        public FakeMcpOAuthServer Server { get; } = new();
        public DysonMcpOAuthService Service { get; }
        public string Root { get; }
        public Guid WorkDir { get; private set; }
        public DysonCustomMcpHost Host { get; private set; } = null!;
        public ConcurrentQueue<string> Urls { get; } = new();

        /// <summary>What the "browser" does with the authorization URL. Default: redirects back with a good code.</summary>
        public Func<string, Task>? Browser { get; set; }

        public static async Task<Env> CreateAsync(
            string config = PlainConfig,
            DysonHostingMode mode = DysonHostingMode.Local,
            Action<FakeMcpOAuthServer>? configure = null)
        {
            var env = new Env(mode);
            configure?.Invoke(env.Server);
            var created = await DysonTempDb.WorkDirectories(env.Accessor, DysonTempDb.Subject()).CreateAsync(env.Root, "wd");
            Assert.False(created.IsError, created.IsError ? created.Error : null);
            env.WorkDir = created.Value;
            env.Host = new DysonCustomMcpHost(env.WorkDir, env.Root, true, null, env.Service);
            env.WriteConfig(config);
            return env;
        }

        public void WriteConfig(string json)
        {
            var written = DysonCustomMcpConfigLoader.Write(Root, Id, json);
            Assert.False(written.IsError, written.IsError ? written.Error : null);
        }

        private async Task<VoidResult<string>> OpenAsync(string url)
        {
            Urls.Enqueue(url);
            if (Browser is { } custom)
                await custom(url);
            else
                _ = Redirect(url, "good-code", null);
            return VoidResult<string>.Success;
        }

        /// <summary>Plays the browser: GET redirect_uri?code=..&amp;state=.. on the real loopback listener.</summary>
        public static Task Redirect(string authUrl, string code, string? stateOverride, string? issOverride = null)
        {
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(authUrl).Query);
            var redirect = query["redirect_uri"]!;
            var state = stateOverride ?? query["state"]!;
            var iss = issOverride ?? FakeMcpOAuthServer.AuthUrl;
            return Task.Run(async () =>
            {
                try
                {
                    using var http = new HttpClient();
                    using var _ = await http.GetAsync($"{redirect}?code={code}&state={Uri.EscapeDataString(state)}&iss={Uri.EscapeDataString(iss)}");
                }
                catch (HttpRequestException)
                {
                    // Listener already gone (cancelled / timed out).
                }
            });
        }

        private readonly List<DysonCustomMcpHost> _extraHosts = [];

        /// <summary>A second work directory (own folder and host) on the same service, repository and key.</summary>
        public async Task<(Guid WorkDir, DysonCustomMcpHost Host)> SecondWorkDirAsync(string serverId, string config)
        {
            var root = Path.Combine(_dir, "wd2");
            Directory.CreateDirectory(root);
            var created = await DysonTempDb.WorkDirectories(Accessor, DysonTempDb.Subject()).CreateAsync(root, "wd2");
            Assert.False(created.IsError, created.IsError ? created.Error : null);
            var host = new DysonCustomMcpHost(created.Value, root, true, null, Service);
            _extraHosts.Add(host);
            var written = DysonCustomMcpConfigLoader.Write(root, serverId, config);
            Assert.False(written.IsError, written.IsError ? written.Error : null);
            return (created.Value, host);
        }

        public DysonCustomMcpServerStatus Status() => Host.GetStatuses().Single(s => s.ServerId == Id);

        public async Task WaitStateAsync(DysonCustomMcpServerConnectionState state)
        {
            for (var i = 0; i < 200; i++)
            {
                if (Host.GetStatuses().Any(s => s.ServerId == Id && s.State == state))
                    return;
                await Task.Delay(50);
            }

            var last = Host.GetStatuses().FirstOrDefault(s => s.ServerId == Id);
            Assert.Fail($"Expected {state}, was {last?.State} ({last?.LastError}).");
        }

        public async Task WaitUrlAsync()
        {
            for (var i = 0; i < 200 && Urls.IsEmpty; i++)
                await Task.Delay(50);
            Assert.False(Urls.IsEmpty, "No authorization URL was opened.");
        }

        public async Task SignInAsync()
        {
            await Host.RefreshAsync();
            var result = await Service.AuthorizeAsync(Host, Id);
            Assert.False(result.IsError, result.IsError ? result.Error : null);
            await WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);
        }

        public async Task ReconnectAsync()
        {
            Host.RequestRestart(Id);
            await Host.PromptUpdater.RefreshAndWaitAsync(TimeSpan.FromSeconds(15));
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            foreach (var extra in _extraHosts)
                await extra.DisposeAsync();
            await _connection.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort temp cleanup */ }
        }
    }

    // ---- config ---------------------------------------------------------------------------------------------------

    [Fact]
    public void ExplicitAuthorizationHeader_DisablesOAuth()
    {
        var root = Path.GetTempPath();
        Assert.NotNull(DysonCustomMcpConfigLoader.Parse(root, Id, PlainConfig).Value.OAuth);
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"command":"x"}""").Value.OAuth);
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","oauth":false}""").Value.OAuth);
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","headers":{"authorization":"Bearer x"}}""").Value.OAuth);
    }

    [Fact]
    public void ConfigParse_OAuthBlock_And_FalseFlag()
    {
        var root = Path.GetTempPath();
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","oauth":false}""").Value.OAuth);
        Assert.NotNull(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","oauth":true}""").Value.OAuth);
        Assert.True(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","oauth":"yes"}""").IsError);
        var ok = DysonCustomMcpConfigLoader.Parse(root, Id,
            """{"url":"https://mcp.test/mcp","oauth":{"clientId":"abc","scopes":["a","b"],"callbackPort":8123,"clientMetadataUrl":"https://example.com/c.json"}}""").Value.OAuth!;
        Assert.Equal("abc", ok.ClientId);
        Assert.Equal(["a", "b"], ok.Scopes);
        Assert.Equal(8123, ok.CallbackPort);
        Assert.Equal("https://example.com/c.json", ok.ClientMetadataUrl);

        Assert.True(DysonCustomMcpConfigLoader.Parse(root, Id,
            """{"url":"https://mcp.test/mcp","oauth":{"clientMetadataUrl":"http://example.com/c.json"}}""").IsError);
        Assert.True(DysonCustomMcpConfigLoader.Parse(root, Id,
            """{"url":"https://mcp.test/mcp","oauth":{"callbackPort":70000}}""").IsError);

        // Plain http to a remote host: OAuth is off (a 401 is an ordinary error); http on localhost keeps it.
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"http://mcp.example.com/mcp"}""").Value.OAuth);
        Assert.NotNull(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"http://localhost:8080/mcp"}""").Value.OAuth);
        Assert.NotNull(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"http://127.0.0.1:8080/mcp"}""").Value.OAuth);
        // A header that is not Authorization leaves OAuth on, and the status says so.
        Assert.NotNull(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","headers":{"X-Api-Key":"k"}}""").Value.OAuth);
    }

    // ---- silent connects ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Connect_Unauthenticated_Silent_SetsNeedsAuthorization_NoBrowser()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = true; s.Dcr = true; });
        await env.Host.RefreshAsync();

        var status = env.Status();
        Assert.Equal(DysonCustomMcpServerConnectionState.NeedsAuthorization, status.State);
        Assert.Equal(DysonCustomMcpAuthKind.OAuth, status.Auth);
        Assert.Empty(env.Urls);
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
        Assert.Equal(0, env.Server.Count("POST auth.test/token"));
    }

    [Fact]
    public async Task Silent_DcrOnlyWithoutStoredClient_NeedsAuthorization_WithoutRegistering()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.Host.RefreshAsync();

        Assert.Equal(DysonCustomMcpServerConnectionState.NeedsAuthorization, env.Status().State);
        Assert.False(env.Status().NeedsClientId);
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
        Assert.Empty(env.Urls);
    }

    [Fact]
    public async Task Silent_NoCimdNoDcr_NeedsClientIdWithPasteHint()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = false; });
        await env.Host.RefreshAsync();

        var status = env.Status();
        Assert.Equal(DysonCustomMcpServerConnectionState.NeedsAuthorization, status.State);
        Assert.True(status.NeedsClientId);
        Assert.StartsWith($"{Id} can't sign in automatically:", status.LastError);
    }

    [Fact]
    public async Task HttpTransportError_And_HeaderAuth401_StayError_NotNeedsAuthorization()
    {
        // 500 from the MCP server.
        await using (var env = await Env.CreateAsync(configure: s => s.McpStatus = 500))
        {
            await env.Host.RefreshAsync();
            Assert.Equal(DysonCustomMcpServerConnectionState.Error, env.Status().State);
            Assert.Empty(env.Urls);
        }

        // Unreachable server / timeout.
        await using (var env = await Env.CreateAsync())
        {
            env.Service.HttpHandler = () => new ThrowingHandler(new HttpRequestException("boom"));
            await env.Host.RefreshAsync();
            Assert.Equal(DysonCustomMcpServerConnectionState.Error, env.Status().State);
        }

        await using (var env = await Env.CreateAsync())
        {
            env.Service.HttpHandler = () => new ThrowingHandler(new TaskCanceledException("timed out", new TimeoutException()));
            await env.Host.RefreshAsync();
            Assert.Equal(DysonCustomMcpServerConnectionState.Error, env.Status().State);
        }

        // 401 with an explicit Authorization header: OAuth is off, so it is a plain error and no sign-in is offered.
        await using (var env = await Env.CreateAsync("""{"url":"https://mcp.test/mcp","headers":{"Authorization":"Bearer nope"}}"""))
        {
            await env.Host.RefreshAsync();
            var status = env.Status();
            Assert.Equal(DysonCustomMcpServerConnectionState.Error, status.State);
            Assert.Equal(DysonCustomMcpAuthKind.Header, status.Auth);
            Assert.Empty(env.Urls);
            Assert.Equal(0, env.Server.Count("GET mcp.test/.well-known/oauth-protected-resource/mcp"));
        }

        // Missing PKCE S256.
        await using (var env = await Env.CreateAsync(configure: s => s.S256 = false))
        {
            await env.Host.RefreshAsync();
            var status = env.Status();
            Assert.Equal(DysonCustomMcpServerConnectionState.Error, status.State);
            Assert.Contains("S256", status.LastError);
        }
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw error;
    }

    // ---- interactive sign-in ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Authorize_Cimd_SendsClientIdUrl_Resource_PkceS256_State()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = true; s.Dcr = false; });
        await env.SignInAsync();

        // CIMD wins over DCR; the URL carries the client id URL, resource, PKCE S256 and state.
        var url = Assert.Single(env.Urls);
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
        Assert.Equal(DysonMcpOAuthDefaults.ClientMetadataUrl, query["client_id"]);
        Assert.Equal(FakeMcpOAuthServer.McpUrl, query["resource"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(query["state"]));
        Assert.StartsWith("http://127.0.0.1:", query["redirect_uri"]);
        Assert.EndsWith("/callback", query["redirect_uri"]);
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));

        var status = env.Status();
        Assert.NotNull(status.AuthorizedUntilUtc);
        Assert.Null(status.PendingAuthorizationUri);

        var row = (await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value;
        Assert.NotNull(row);
        var raw = Encoding.UTF8.GetString(row.ProtectedValue) + Convert.ToBase64String(row.ProtectedValue);
        Assert.DoesNotContain("AT-1", raw);
        Assert.DoesNotContain("RT-1", raw);
        Assert.Equal(AuthorizeRevocation, row.RevocationEndpoint);
    }

    private const string AuthorizeRevocation = "https://auth.test/revoke";

    [Fact]
    public async Task Authorize_PrefersCimd_WhenAdvertised_EvenIfDcrAvailable()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = true; s.Dcr = true; });
        await env.SignInAsync();

        var query = System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query);
        Assert.Equal(DysonMcpOAuthDefaults.ClientMetadataUrl, query["client_id"]);
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
    }

    [Fact]
    public async Task Authorize_UsesDcr_WhenNoCimd_RegistersLoopbackPortAndAuthNone_PersistsPerIssuer()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; s.DcrAuthMethod = "none"; });
        await env.SignInAsync();

        Assert.Equal(1, env.Server.Count("POST auth.test/register"));
        var body = JsonNode.Parse(Assert.Single(env.Server.RegisterBodies))!;
        var redirect = new Uri(body["redirect_uris"]![0]!.GetValue<string>());
        Assert.Equal("127.0.0.1", redirect.Host);
        Assert.True(redirect.Port > 0);
        Assert.Equal("/callback", redirect.AbsolutePath);

        // The method the AS assigned (none) is what is persisted, per issuer; the SDK itself asks for client_secret_post.
        var clients = new DysonMcpOAuthClientStore(env.Repository, env.Protector, DysonSubjects.Local);
        var stored = (await clients.GetAsync(FakeMcpOAuthServer.AuthUrl)).Value;
        Assert.NotNull(stored);
        Assert.Equal("dcr-1", stored.ClientId);
        Assert.Equal("none", stored.TokenEndpointAuthMethod);
        Assert.Equal(body["redirect_uris"]![0]!.GetValue<string>(), stored.RedirectUri);
        Assert.Null((await clients.GetAsync("https://other-issuer.test")).Value);
    }

    [Fact]
    public async Task Authorize_CustomMetadataUrl_IsUsedAsClientId()
    {
        await using var env = await Env.CreateAsync(
            """{"url":"https://mcp.test/mcp","oauth":{"clientMetadataUrl":"https://example.com/my-client.json"}}""");
        await env.SignInAsync();

        var query = System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query);
        Assert.Equal("https://example.com/my-client.json", query["client_id"]);
    }

    [Fact]
    public async Task Authorize_Dcr_RegistersOnce_AndReusesTheStoredClient()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        Assert.Equal(1, env.Server.Count("POST auth.test/register"));

        var signedOut = await env.Service.DisconnectAsync(env.WorkDir, Id);
        Assert.False(signedOut.IsError);
        await env.ReconnectAsync();
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.NeedsAuthorization);

        // Silent connects never register. Signing out dropped the issuer's client with the last credential that used it
        // (SR L7), so the next sign-in registers once more; reuse across servers is Dcr_ReusesStoredClient... below.
        Assert.Equal(1, env.Server.Count("POST auth.test/register"));
        var again = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(again.IsError, again.IsError ? again.Error : null);
        Assert.Equal(2, env.Server.Count("POST auth.test/register"));
        Assert.Equal("dcr-2", env.Server.TokenForms.Last()["client_id"]);
    }

    [Fact]
    public async Task Dcr_ExpiredSecret_ReRegistersBeforeAuthorize()
    {
        await using var env = await Env.CreateAsync(configure: s =>
        {
            s.Cimd = false;
            s.Dcr = true;
            s.SecretExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
        });
        await env.SignInAsync();
        await env.Service.DisconnectAsync(env.WorkDir, Id);
        await env.ReconnectAsync();

        var again = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(again.IsError, again.IsError ? again.Error : null);
        Assert.Equal(2, env.Server.Count("POST auth.test/register"));
    }

    [Fact]
    public async Task Dcr_InvalidClient_DeletesAndReRegistersOnce()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        // Only the credential goes (a Disconnect would also drop the issuer's client, and the retry path would never run).
        await env.Repository.DeleteAsync(DysonSubjects.Local, env.WorkDir, Id);
        await env.ReconnectAsync();
        env.Server.RejectedClients.Add("dcr-1");

        var again = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(again.IsError, again.IsError ? again.Error : null);
        Assert.Equal(2, env.Server.Count("POST auth.test/register"));
        Assert.Equal("dcr-2", env.Server.TokenForms.Last()["client_id"]);
    }

    [Fact]
    public async Task Dcr_InvalidClient_ReRegistrationReallyRunsAfterTheStoredClientIsRejected()
    {
        // Same flow, asserting the retry itself: the stored client dcr-1 is kept, rejected, deleted, and dcr-2 is registered.
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        await env.Repository.DeleteAsync(DysonSubjects.Local, env.WorkDir, Id);
        await env.ReconnectAsync();
        env.Server.RejectedClients.Add("dcr-1");

        var again = await env.Service.AuthorizeAsync(env.Host, Id);

        Assert.False(again.IsError, again.IsError ? again.Error : null);
        Assert.Contains(env.Server.TokenForms, f => f["client_id"] == "dcr-1"); // the stored client was tried first
        Assert.Equal(2, env.Server.Count("POST auth.test/register"));
    }

    [Fact]
    public async Task Dcr_BusyStoredPort_ReRegistersOnNewEphemeralPort()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        var firstPort = new Uri(System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query)["redirect_uri"]!).Port;
        // Only the credential goes (a Disconnect would also drop the issuer's client); the registered client stays bound to its port.
        await env.Repository.DeleteAsync(DysonSubjects.Local, env.WorkDir, Id);
        await env.ReconnectAsync();

        var squatter = new TcpListener(IPAddress.Loopback, firstPort);
        try
        {
            squatter.Start();
        }
        catch (SocketException)
        {
            return; // the OS handed the port to someone else already; nothing to prove
        }

        try
        {
            var again = await env.Service.AuthorizeAsync(env.Host, Id);
            Assert.False(again.IsError, again.IsError ? again.Error : null);
            Assert.Equal(2, env.Server.Count("POST auth.test/register"));
        }
        finally
        {
            squatter.Stop();
        }
    }

    [Fact]
    public async Task NoCimdNoDcr_FailsBeforeBrowser_WithPasteHint()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = false; });
        await env.Host.RefreshAsync();
        Assert.True(env.Status().NeedsClientId);

        var failed = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.True(failed.IsError);
        Assert.StartsWith($"{Id} can't sign in automatically:", failed.Error);
        Assert.Contains("Paste a pre-registered client ID", failed.Error);
        Assert.True(env.Status().NeedsClientId);
        Assert.Empty(env.Urls);
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
    }

    [Fact]
    public async Task PastedClientId_UsedWhenNoCimdNoDcr()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = false; });
        await env.Host.RefreshAsync();
        Assert.True(env.Status().NeedsClientId);

        var saved = await env.Service.SetClientIdAsync(env.Host, Id, "pre-registered", CancellationToken.None);
        Assert.False(saved.IsError, saved.IsError ? saved.Error : null);
        Assert.Equal("pre-registered", DysonCustomMcpConfigLoader.LoadOne(env.Root, Id).Value.OAuth!.ClientId);
        await env.Host.PromptUpdater.RefreshAndWaitAsync(TimeSpan.FromSeconds(15));
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.NeedsAuthorization);
        Assert.False(env.Status().NeedsClientId);

        var ok = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(ok.IsError, ok.IsError ? ok.Error : null);
        Assert.Equal("pre-registered", System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query)["client_id"]);
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);
    }

    [Fact]
    public async Task Authorize_StateMismatch_Fails()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = url =>
        {
            _ = Env.Redirect(url, "good-code", "forged-state");
            return Task.CompletedTask;
        };
        // A forged redirect gets a 400 and is ignored: the sign-in keeps waiting for the real one, then times out.
        env.Service.SignInTimeout = TimeSpan.FromMilliseconds(500);
        await env.Host.RefreshAsync();

        var result = await env.Service.AuthorizeAsync(env.Host, Id).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.IsError);
        Assert.Empty(env.Server.TokenForms);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
        Assert.False(env.Service.IsAuthorizing(env.WorkDir, Id));
        Assert.NotNull(env.Status().LastError);
    }

    [Fact]
    public async Task Authorize_IssMismatch_Fails()
    {
        await using var env = await Env.CreateAsync(configure: s => s.IssParameterSupported = true);
        env.Browser = url =>
        {
            _ = Env.Redirect(url, "good-code", null, "https://evil.test");
            return Task.CompletedTask;
        };
        await env.Host.RefreshAsync();

        var result = await env.Service.AuthorizeAsync(env.Host, Id);

        Assert.True(result.IsError);
        Assert.Empty(env.Server.TokenForms);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
        Assert.False(env.Service.IsAuthorizing(env.WorkDir, Id));
    }

    [Fact]
    public async Task Authorize_RefusesWhenS256Missing()
    {
        await using var env = await Env.CreateAsync(configure: s => s.S256 = false);
        await env.Host.RefreshAsync();

        var result = await env.Service.AuthorizeAsync(env.Host, Id);

        Assert.True(result.IsError);
        Assert.Contains("S256", result.Error);
        Assert.Empty(env.Urls);
        Assert.Empty(env.Server.TokenForms);
        Assert.False(env.Service.IsAuthorizing(env.WorkDir, Id));
    }

    [Fact]
    public async Task PasteBack_RejectsForeignHostOrPath()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = _ => Task.CompletedTask;
        await env.Host.RefreshAsync();

        var task = env.Service.AuthorizeAsync(env.Host, Id);
        await env.WaitUrlAsync();
        var query = System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query);
        var state = Uri.EscapeDataString(query["state"]!);

        // The pending URL is published through the status for the UI.
        Assert.Equal(env.Urls.Single(), env.Status().PendingAuthorizationUri);
        Assert.Equal(DysonCustomMcpServerConnectionState.Authorizing, env.Status().State);

        var wrongPath = env.Service.SubmitRedirectUrl(env.WorkDir, Id, $"http://127.0.0.1:1/other?code=good-code&state={state}");
        Assert.True(wrongPath.IsError);
        var wrongHost = env.Service.SubmitRedirectUrl(env.WorkDir, Id, $"http://evil.test/callback?code=good-code&state={state}");
        Assert.True(wrongHost.IsError);

        var pasted = env.Service.SubmitRedirectUrl(env.WorkDir, Id, $"http://127.0.0.1:1/callback?code=good-code&state={state}&iss={Uri.EscapeDataString(FakeMcpOAuthServer.AuthUrl)}");
        Assert.False(pasted.IsError, pasted.IsError ? pasted.Error : null);
        var result = await task;
        Assert.False(result.IsError, result.IsError ? result.Error : null);
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);
    }

    [Fact]
    public async Task Authorize_Cancel_EndsThePendingSignIn()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = _ => Task.CompletedTask;
        await env.Host.RefreshAsync();

        var task = env.Service.AuthorizeAsync(env.Host, Id);
        await env.WaitUrlAsync();
        Assert.True(env.Service.IsAuthorizing(env.WorkDir, Id));
        env.Service.CancelAuthorize(env.WorkDir, Id);

        var result = await task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(result.IsError);
        Assert.Contains("cancel", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.False(env.Service.IsAuthorizing(env.WorkDir, Id));
        Assert.NotEqual(DysonCustomMcpServerConnectionState.Authorizing, env.Status().State);
        Assert.Null(env.Status().LastError); // the user's own cancel clears the overlay, it is not an error to show
    }

    [Fact]
    public async Task Authorize_Timeout_Fails()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = _ => Task.CompletedTask;
        env.Service.SignInTimeout = TimeSpan.FromMilliseconds(300);
        await env.Host.RefreshAsync();

        var result = await env.Service.AuthorizeAsync(env.Host, Id).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.True(result.IsError);
        Assert.Contains("timed out", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Authorize_SecondConcurrentSignIn_IsRefused()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = _ => Task.CompletedTask;
        await env.Host.RefreshAsync();

        var first = env.Service.AuthorizeAsync(env.Host, Id);
        await env.WaitUrlAsync();
        var second = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.True(second.IsError);

        env.Service.CancelAuthorize(env.WorkDir, Id);
        await first.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Authorize_DoesNotChangeCatalogOrMode()
    {
        await using var env = await Env.CreateAsync();
        env.Host.SetMcpActive(true);
        await env.SignInAsync();

        Assert.True(env.Host.McpActive);
        Assert.Empty(env.Host.AttachedSessions);
        Assert.Contains(env.Host.ToolMap.ByCatalog.Keys, k => k.StartsWith(Id + "__", StringComparison.Ordinal));
    }

    // ---- refresh / revoke ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Refresh_OnExpiry_UsesRefreshTokenAndResource()
    {
        await using var env = await Env.CreateAsync(configure: s => s.ExpiresIn = 1);
        await env.SignInAsync();
        await Task.Delay(1500);

        await env.ReconnectAsync();
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);

        var refresh = env.Server.TokenForms.Single(f => f["grant_type"] == "refresh_token");
        Assert.Equal("RT-1", refresh["refresh_token"]);
        Assert.Equal(FakeMcpOAuthServer.McpUrl, refresh["resource"]);
        Assert.Empty(env.Urls.Skip(1));
    }

    [Fact]
    public async Task RefreshFailure_SetsNeedsAuthorization_CallToolReturnsSignInMessage()
    {
        await using var env = await Env.CreateAsync(configure: s => s.ExpiresIn = 1);
        await env.SignInAsync();
        Assert.True(env.Host.IsCustomTool($"{Id}__echo"));
        await Task.Delay(1500);
        env.Server.RefreshFails = true;

        await env.ReconnectAsync();
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.NeedsAuthorization);

        var call = await env.Host.CallToolAsync($"{Id}__echo", "{}");
        Assert.True(call.IsError);
        Assert.Contains("needs sign-in", call.Error);
        Assert.Contains("Sign in", call.Error);
        Assert.Single(env.Urls); // the refresh never opened a browser
    }

    [Fact]
    public async Task Disconnect_RevokesThenDeletes()
    {
        await using var env = await Env.CreateAsync();
        await env.SignInAsync();

        var result = await env.Service.DisconnectAsync(env.WorkDir, Id);

        Assert.False(result.IsError);
        Assert.Null(result.Value);
        var revoked = env.Server.RevokeForms.Select(f => f["token"]).ToList();
        Assert.Equal(["RT-1", "AT-1"], revoked);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
        // The test host is not in the registry, so the service's own restart request had no host to reach.
        await env.ReconnectAsync();
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.NeedsAuthorization);
    }

    [Fact]
    public async Task Disconnect_RevokeFails_StillDeletes_ReturnsWarning()
    {
        await using var env = await Env.CreateAsync(configure: s => s.RevokeStatus = 500);
        await env.SignInAsync();

        var result = await env.Service.DisconnectAsync(env.WorkDir, Id);

        Assert.False(result.IsError);
        Assert.Equal(DysonMcpOAuthService.SignedOutLocally, result.Value);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
    }

    [Fact]
    public async Task DeleteServer_SignsOutThenRemovesTheConfig()
    {
        await using var env = await Env.CreateAsync();
        await env.SignInAsync();

        var result = await env.Service.DeleteServerAsync(env.WorkDir, env.Root, Id);

        Assert.False(result.IsError, result.IsError ? result.Error : null);
        Assert.NotEmpty(env.Server.RevokeForms);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
        Assert.True(DysonCustomMcpConfigLoader.LoadOne(env.Root, Id).IsError);
    }

    // ---- cloud ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cloud_SignInIsUnavailable_AndA401ExplainsIt()
    {
        await using var env = await Env.CreateAsync(mode: DysonHostingMode.Cloud);
        await env.Host.RefreshAsync();

        var status = env.Status();
        Assert.Equal(DysonCustomMcpServerConnectionState.Error, status.State);
        Assert.Contains("not available in cloud mode", status.LastError);

        var result = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.True(result.IsError);
        Assert.Contains("cloud mode", result.Error);
        Assert.Empty(env.Urls);
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
    }

    // ---- pure pieces ----------------------------------------------------------------------------------------------------

    private static DysonCustomMcpServerStatus Row(string id, DysonCustomMcpServerConnectionState state, DysonCustomMcpAuthKind auth = DysonCustomMcpAuthKind.OAuth, bool disabled = false) =>
        new() { ServerId = id, State = state, Auth = auth, Disabled = disabled };

    private static DysonCustomMcpServerStatus[] PromptRows() =>
    [
        Row("a", DysonCustomMcpServerConnectionState.NeedsAuthorization),
        Row("b", DysonCustomMcpServerConnectionState.NeedsAuthorization),
        Row("c", DysonCustomMcpServerConnectionState.Connected),
        Row("d", DysonCustomMcpServerConnectionState.NeedsAuthorization, DysonCustomMcpAuthKind.Header),
        Row("e", DysonCustomMcpServerConnectionState.NeedsAuthorization, disabled: true),
        Row("g", DysonCustomMcpServerConnectionState.Error),
    ];

    [Fact]
    public void SignInPrompt_Candidates_OnlyNeedsAuthorization()
    {
        var state = new DysonMcpSignInPromptState();
        var wd = Guid.NewGuid();
        var rows = PromptRows();

        Assert.Empty(state.Candidates(wd, true, rows)); // no visit yet
        state.BeginVisit(wd);
        Assert.Equal(["a", "b"], state.Candidates(wd, true, rows).Select(r => r.ServerId));
        Assert.Empty(state.Candidates(wd, false, rows)); // MCP off for the work directory
        Assert.Empty(state.Candidates(Guid.NewGuid(), true, rows)); // stale id
    }

    [Fact]
    public void SignInPrompt_Dismiss_SuppressesForVisit_NewServerStillPrompts()
    {
        var state = new DysonMcpSignInPromptState();
        var wd = Guid.NewGuid();
        state.BeginVisit(wd);
        var rows = PromptRows();

        state.Dismiss(["a", "b"]);
        Assert.Empty(state.Candidates(wd, true, rows));

        // A server that newly needs sign-in is not part of the dismissal.
        var withNew = rows.Append(Row("f", DysonCustomMcpServerConnectionState.NeedsAuthorization)).ToArray();
        Assert.Equal(["f"], state.Candidates(wd, true, withNew).Select(r => r.ServerId));

        // A remote detour (null id) hides the prompt but keeps the dismissed set.
        state.BeginVisit(null);
        Assert.Empty(state.Candidates(wd, true, withNew));
        state.BeginVisit(wd);
        Assert.Equal(["f"], state.Candidates(wd, true, withNew).Select(r => r.ServerId));
    }

    [Fact]
    public void SignInPrompt_SwitchWorkDir_ResetsVisit_NoStaleCandidates()
    {
        var state = new DysonMcpSignInPromptState();
        var wd = Guid.NewGuid();
        var other = Guid.NewGuid();
        var rows = PromptRows();
        state.BeginVisit(wd);
        state.Dismiss(["a"]);

        state.BeginVisit(other);
        Assert.Empty(state.Candidates(wd, true, rows)); // the old directory is stale now
        Assert.Equal(["a", "b"], state.Candidates(other, true, rows).Select(r => r.ServerId)); // new visit, nothing dismissed

        state.BeginVisit(wd);
        Assert.Equal(["a", "b"], state.Candidates(wd, true, rows).Select(r => r.ServerId)); // dismissal did not survive
    }

    [Fact]
    public void ClientMetadataUrl_MeetsCimdUrlRules()
    {
        var uri = new Uri(DysonMcpOAuthDefaults.ClientMetadataUrl);
        Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
        Assert.NotEqual("/", uri.AbsolutePath);
        Assert.Equal("", uri.Query);
        Assert.Equal("", uri.Fragment);
        Assert.Equal("", uri.UserInfo);
        Assert.DoesNotContain("/./", uri.AbsolutePath);
        Assert.DoesNotContain("/../", uri.AbsolutePath);
    }

    [Fact]
    public async Task NoBrowserLaunchedWithoutAuthorize()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = true; s.Dcr = true; });
        var prompt = new DysonMcpSignInPromptState();

        await env.Host.RefreshAsync();
        prompt.BeginVisit(env.WorkDir);
        var candidates = prompt.Candidates(env.WorkDir, true, env.Host.GetStatuses());
        Assert.Equal([Id], candidates.Select(c => c.ServerId));
        prompt.Dismiss(candidates.Select(c => c.ServerId));
        await env.ReconnectAsync();
        await env.Host.RefreshAsync();
        prompt.BeginVisit(null);
        prompt.BeginVisit(env.WorkDir);
        Assert.Empty(prompt.Candidates(env.WorkDir, true, env.Host.GetStatuses()));

        Assert.Equal(0, env.Urls.Count); // the launcher was never called
        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
        Assert.Equal(0, env.Server.Count("POST auth.test/token"));
    }

    [Fact]
    public async Task Dcr_ReusesStoredClientForSameIssuer_AcrossServersAndWorkDirs()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        Assert.Equal(1, env.Server.Count("POST auth.test/register"));

        var (workDir, host) = await env.SecondWorkDirAsync("other", PlainConfig);
        await host.RefreshAsync();
        Assert.Contains(host.GetStatuses(), s => s.ServerId == "other" && s.State == DysonCustomMcpServerConnectionState.NeedsAuthorization);

        var result = await env.Service.AuthorizeAsync(host, "other");
        Assert.False(result.IsError, result.IsError ? result.Error : null);
        Assert.NotEqual(env.WorkDir, workDir);
        Assert.Equal(1, env.Server.Count("POST auth.test/register"));
        Assert.All(env.Server.TokenForms, f => Assert.Equal("dcr-1", f["client_id"]));
        Assert.Equal(2, env.Server.TokenForms.Count);
    }

    [Fact]
    public async Task Secrets_NeverAppearInStatusOrErrors()
    {
        const string access = "ACCESS-SENTINEL-";
        const string refresh = "REFRESH-SENTINEL-";
        const string clientSecret = "CLIENT-SECRET-SENTINEL";
        await using var env = await Env.CreateAsync(configure: s =>
        {
            s.Cimd = false;
            s.Dcr = true;
            s.DcrAuthMethod = "client_secret_post";
            s.DcrSecret = clientSecret;
            s.AccessPrefix = access;
            s.RefreshPrefix = refresh;
            s.ExpiresIn = 1;
            s.RevokeStatus = 500;
        });
        var seen = new List<string>();
        void Snapshot() => seen.AddRange(env.Host.GetStatuses().Select(s => System.Text.Json.JsonSerializer.Serialize(s)));

        await env.Host.RefreshAsync();
        Snapshot();
        env.Browser = _ => Task.CompletedTask;
        var pending = env.Service.AuthorizeAsync(env.Host, Id);
        await env.WaitUrlAsync();
        Snapshot(); // PendingAuthorizationUri is visible here
        env.Service.CancelAuthorize(env.WorkDir, Id);
        seen.Add((await pending).Error ?? "");
        Snapshot();

        env.Browser = null;
        await env.Host.RefreshAsync();
        seen.Add((await env.Service.AuthorizeAsync(env.Host, Id)).Error ?? "");
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);
        Snapshot();
        Assert.Contains(env.Server.TokenForms, f => f.Values.Any(v => v.StartsWith(access, StringComparison.Ordinal) || v.StartsWith(refresh, StringComparison.Ordinal)) || f.ContainsKey("code"));

        // Refresh after expiry, then a refresh that fails.
        await Task.Delay(1500);
        await env.ReconnectAsync();
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);
        Assert.Contains(env.Server.TokenForms, f => f["grant_type"] == "refresh_token" && f["refresh_token"].StartsWith(refresh, StringComparison.Ordinal));
        Snapshot();
        await Task.Delay(1500);
        env.Server.RefreshFails = true;
        await env.ReconnectAsync();
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.NeedsAuthorization);
        Snapshot();
        seen.Add((await env.Host.CallToolAsync($"{Id}__echo", "{}")).Error ?? "");

        // Sign-in again, then sign out with a failing revoke (the warning is the only text).
        env.Server.RefreshFails = false;
        env.Server.ExpiresIn = 3600;
        seen.Add((await env.Service.AuthorizeAsync(env.Host, Id)).Error ?? "");
        await env.WaitStateAsync(DysonCustomMcpServerConnectionState.Connected);
        Snapshot();
        var disconnect = await env.Service.DisconnectAsync(env.WorkDir, Id);
        seen.Add(disconnect.IsError ? disconnect.Error : disconnect.Value ?? "");
        Assert.NotEmpty(env.Server.RevokeForms); // the secrets did go over the wire
        await env.ReconnectAsync();
        Snapshot();
        seen.Add((await env.Host.CallToolAsync($"{Id}__echo", "{}")).Error ?? "");

        Assert.NotEmpty(env.Server.TokenForms);
        foreach (var text in seen)
        {
            Assert.DoesNotContain(access, text);
            Assert.DoesNotContain(refresh, text);
            Assert.DoesNotContain(clientSecret, text);
        }
    }

    [Fact]
    public void WorkDirectoryFocus_ActiveChanged_FiresOnlyOnChange()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using (connection)
        {
            var focus = new DysonWorkDirectoryFocus(DysonTempDb.WorkDirectories(accessor, DysonTempDb.Subject()));
            var seen = new List<Guid?>();
            focus.ActiveChanged += seen.Add;
            var a = Guid.NewGuid();

            focus.SetActive(a);
            focus.SetActive(a);
            focus.SetActive(Guid.Empty);
            focus.SetActive(null);

            Assert.Equal([a, (Guid?)null], seen);
        }
    }

    [Fact]
    public async Task LoopbackCallback_ParsesCodeStateIss_IgnoresOtherPaths_DoesNotEchoQuery()
    {
        await using var callback = new DysonLoopbackOAuthCallback(0, "/callback", "MCP");
        Assert.True(callback.Start().IsSuccess);
        var port = callback.BoundPort;
        Assert.True(port > 0);

        Assert.Contains("404", await RawGetAsync(port, "/other?code=x&state=y"));
        var okPage = await RawGetAsync(port, "/callback?code=c0de&state=st4te&iss=https%3A%2F%2Fauth.test");
        Assert.Contains("200 OK", okPage);
        Assert.DoesNotContain("c0de", okPage);
        Assert.DoesNotContain("st4te", okPage);

        var result = await callback.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.True(result.Ok);
        Assert.Equal("c0de", result.Code);
        Assert.Equal("st4te", result.State);
        Assert.Equal("https://auth.test", result.Iss);

        // One shot: a late callback is refused and cannot replace the result.
        Assert.Contains("410", await RawGetAsync(port, "/callback?code=late&state=late").WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("c0de", (await callback.WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None)).Code);
    }

    [Fact]
    public async Task LoopbackCallback_ErrorAndTimeout()
    {
        await using var callback = new DysonLoopbackOAuthCallback(0, "/callback", "MCP");
        callback.Start();
        var page = await RawGetAsync(callback.BoundPort, "/callback?error=access_denied&state=s");
        Assert.Contains("400", page);
        Assert.DoesNotContain("access_denied", page);
        var denied = await callback.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.False(denied.Ok);
        Assert.Equal("access_denied", denied.Error);

        await using var idle = new DysonLoopbackOAuthCallback(0, "/callback", "MCP");
        idle.Start();
        var timedOut = await idle.WaitAsync(TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.Equal("timed out", timedOut.Error);
    }

    // ---- plan 546 review fixes ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Silent_NeverRegisters_OnAnyPath()
    {
        // Cold CIMD AS, cold DCR-only AS, AS advertising CIMD+DCR, and a probe that answers 2xx before initialize says 401.
        foreach (var (cimd, dcr, probeOk) in new[] { (true, false, false), (false, true, false), (true, true, false), (false, true, true) })
        {
            await using var env = await Env.CreateAsync(configure: s => { s.Cimd = cimd; s.Dcr = dcr; s.ProbeWithoutAuth = probeOk; });
            await env.Host.RefreshAsync();
            await env.ReconnectAsync();
            Assert.Equal(DysonCustomMcpServerConnectionState.NeedsAuthorization, env.Status().State);
            Assert.Equal(0, env.Server.Count("POST auth.test/register"));
            Assert.Empty(env.Urls);
        }
    }

    [Fact]
    public async Task Silent_CredentialWithoutClientId_NeverRegisters()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        var cache = new DysonMcpOAuthTokenCache(env.Repository, env.Protector, DysonSubjects.Local, env.WorkDir, Id, FakeMcpOAuthServer.McpUrl);
        await cache.StoreTokensAsync(new ModelContextProtocol.Authentication.TokenContainer
        {
            TokenType = "Bearer", AccessToken = "stale", RefreshToken = "RT-old", ExpiresIn = 1,
            ObtainedAt = DateTimeOffset.UtcNow.AddHours(-1), AuthorizationServer = FakeMcpOAuthServer.AuthUrl,
        }, CancellationToken.None);

        await env.Host.RefreshAsync();

        Assert.Equal(0, env.Server.Count("POST auth.test/register"));
        Assert.Empty(env.Urls);
        Assert.True(env.Status().HasCredential);
    }

    [Fact]
    public async Task Silent_CachedRefresh_UsesTokensClientId_EvenWhenConfigClientIdDiffers()
    {
        await using var env = await Env.CreateAsync(configure: s => s.ExpiresIn = 1);
        await env.SignInAsync();
        await Task.Delay(1500);
        env.WriteConfig("""{"url":"https://mcp.test/mcp","oauth":{"clientId":"other-client"}}""");

        await env.ReconnectAsync();

        var refresh = env.Server.TokenForms.Single(f => f["grant_type"] == "refresh_token");
        Assert.Equal(DysonMcpOAuthDefaults.ClientMetadataUrl, refresh["client_id"]);
    }

    [Fact]
    public async Task PingRejected_RedirectProbe_And_ApiKeyHeader_StillSignIn()
    {
        // 405 for ping only.
        await using (var env = await Env.CreateAsync(configure: s => s.PingStatus = 405))
            await env.SignInAsync();

        // The probe is redirected /mcp -> /mcp/ (same origin).
        await using (var env = await Env.CreateAsync(configure: s => s.RedirectProbeTo = "/mcp/"))
            await env.SignInAsync();

        // An API-key server: probes without the header get 400, so the pre-flight must send the configured headers.
        await using (var env = await Env.CreateAsync(
            """{"url":"https://mcp.test/mcp","headers":{"X-Api-Key":"k"}}""", configure: s => s.RequiredHeader = "X-Api-Key"))
        {
            await env.Host.RefreshAsync();
            Assert.Equal(DysonCustomMcpAuthKind.OAuth, env.Status().Auth);
            Assert.Equal(DysonCustomMcpServerConnectionState.NeedsAuthorization, env.Status().State);
            await env.SignInAsync();
        }
    }

    [Fact]
    public async Task Preflight_RefusesForeignIssuer_NonHttpsAuthServer_AndDropsInsecureRevocation()
    {
        await using (var env = await Env.CreateAsync(configure: s => s.MetadataIssuer = "https://evil.test"))
        {
            await env.Host.RefreshAsync();
            var result = await env.Service.AuthorizeAsync(env.Host, Id);
            Assert.True(result.IsError);
            Assert.Contains("different issuer", result.Error);
            Assert.Empty(env.Urls);
        }

        await using (var env = await Env.CreateAsync(configure: s => s.PrmAuthServer = "http://auth.test"))
        {
            await env.Host.RefreshAsync();
            var result = await env.Service.AuthorizeAsync(env.Host, Id);
            Assert.True(result.IsError);
            Assert.Contains("not https", result.Error);
            Assert.Empty(env.Urls);
        }

        await using (var env = await Env.CreateAsync(configure: s => s.RevocationEndpointOverride = "http://auth.test/revoke"))
        {
            await env.SignInAsync();
            var row = (await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value!;
            Assert.Null(row.RevocationEndpoint);
        }
    }

    [Fact]
    public async Task Revoke_OnlyPostsToTheRecordedAuthorizationServerHost()
    {
        await using var env = await Env.CreateAsync();
        await env.SignInAsync();
        await env.Repository.SetEndpointsAsync(DysonSubjects.Local, env.WorkDir, Id, "https://evil.test/revoke", null);

        var result = await env.Service.DisconnectAsync(env.WorkDir, Id);

        Assert.False(result.IsError);
        Assert.Equal(DysonMcpOAuthService.SignedOutLocally, result.Value);
        Assert.Equal(0, env.Server.Count("POST evil.test/revoke"));
        Assert.Empty(env.Server.RevokeForms);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
    }

    [Fact]
    public async Task TokenEndpointErrorBody_NeverReachesTheStatus()
    {
        const string sentinel = "BODY-SENTINEL-4471";
        await using var env = await Env.CreateAsync(configure: s =>
            s.TokenErrorBody = $"{{\"error\":\"invalid_request\",\"error_description\":\"{sentinel}\"}}");
        await env.Host.RefreshAsync();

        var result = await env.Service.AuthorizeAsync(env.Host, Id);

        Assert.True(result.IsError);
        Assert.DoesNotContain(sentinel, result.Error);
        Assert.True(result.Error.Length <= 260);
        Assert.DoesNotContain(sentinel, System.Text.Json.JsonSerializer.Serialize(env.Status()));
    }

    [Fact]
    public void SanitizeMessage_StripsBodiesAndCaps()
    {
        Assert.Equal("Token request failed", DysonMcpOAuthService.SanitizeMessage("Token request failed: {\"secret\":1}"));
        Assert.Equal(200, DysonMcpOAuthService.SanitizeMessage(new string('x', 500)).Length);
        Assert.Equal("Sign-in failed.", DysonMcpOAuthService.SanitizeMessage("<html>"));
    }

    [Fact]
    public async Task SignIn_FailsWhenTheCredentialCannotBeSaved()
    {
        await using (var env = await Env.CreateAsync())
        {
            env.Faulty.FailSetEndpoints = true;
            await env.Host.RefreshAsync();
            var result = await env.Service.AuthorizeAsync(env.Host, Id);
            Assert.True(result.IsError);
            Assert.Contains("could not be saved", result.Error);
        }

        await using (var env = await Env.CreateAsync())
        {
            env.Faulty.FailUpsert = true;
            await env.Host.RefreshAsync();
            var result = await env.Service.AuthorizeAsync(env.Host, Id);
            Assert.True(result.IsError);
            Assert.Contains("could not be saved", result.Error);
        }
    }

    [Fact]
    public async Task DeleteServer_KeepsTheConfig_WhenSignOutFails()
    {
        await using var env = await Env.CreateAsync();
        await env.SignInAsync();
        env.Faulty.FailGet = true;

        var result = await env.Service.DeleteServerAsync(env.WorkDir, env.Root, Id);

        Assert.True(result.IsError);
        Assert.False(DysonCustomMcpConfigLoader.LoadOne(env.Root, Id).IsError);
    }

    [Fact]
    public async Task Disconnect_DropsTheDcrClient_WithTheLastCredentialOfThatIssuer()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        var (otherDir, otherHost) = await env.SecondWorkDirAsync("other", PlainConfig);
        await otherHost.RefreshAsync();
        Assert.False((await env.Service.AuthorizeAsync(otherHost, "other")).IsError);
        var clients = new DysonMcpOAuthClientStore(env.Repository, env.Protector, DysonSubjects.Local);

        await env.Service.DisconnectAsync(env.WorkDir, Id);
        Assert.NotNull((await clients.GetAsync(FakeMcpOAuthServer.AuthUrl)).Value); // another server still uses the issuer

        await env.Service.DisconnectAsync(otherDir, "other");
        Assert.Null((await clients.GetAsync(FakeMcpOAuthServer.AuthUrl)).Value);
    }

    [Fact]
    public async Task StatusFields_HasCredential_And_Hosts()
    {
        await using var env = await Env.CreateAsync();
        await env.Host.RefreshAsync();
        var cold = env.Status();
        Assert.False(cold.HasCredential);
        Assert.Equal("mcp.test", cold.EndpointHost);
        Assert.Equal("auth.test", cold.AuthorizationServerHost);

        await env.SignInAsync();
        var signed = env.Status();
        Assert.True(signed.HasCredential);
        Assert.Equal("mcp.test", signed.EndpointHost);
        Assert.Equal("auth.test", signed.AuthorizationServerHost);
    }

    [Fact]
    public async Task Registry_ConcurrentReleaseToZero_NeverHandsOutADisposedHost()
    {
        var id = Guid.NewGuid();
        var root = Path.Combine(Path.GetTempPath(), $"dyson-registry-{id:N}");
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 200; i++)
            {
                DysonCustomMcpHostRegistry.Retain(id, root, mcpActive: false);
                var release = DysonCustomMcpHostRegistry.ReleaseAsync(id);
                var retain = Task.Run(() => DysonCustomMcpHostRegistry.Retain(id, root, mcpActive: false));
                await release;
                var host = await retain;
                Assert.False(host.RequestRestart().IsError, "the registry returned a disposed host");
                await DysonCustomMcpHostRegistry.ReleaseAsync(id);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task DotNetHttpClient_DropsAuthorizationHeader_OnRedirect()
    {
        // Why the SDK keeps following redirects on the MCP transport: a redirect never carries our bearer to the new target.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var seen = new ConcurrentQueue<string>();
        var serve = Task.Run(async () =>
        {
            for (var n = 0; n < 2; n++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = await stream.ReadAsync(buffer);
                var head = Encoding.ASCII.GetString(buffer, 0, read);
                seen.Enqueue(head);
                var reply = n == 0
                    ? $"HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:{port}/b\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(reply));
            }
        });
        try
        {
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/a");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "SECRET-TOKEN");
            using var response = await http.SendAsync(request);
            await serve.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, seen.Count);
            Assert.Contains("SECRET-TOKEN", seen.First());
            Assert.DoesNotContain("SECRET-TOKEN", seen.Last());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task LoopbackCallback_ExpectedState_RefusesForeignRequests_AndKeepsWaiting()
    {
        await using var callback = new DysonLoopbackOAuthCallback(0, "/callback", "MCP") { ExpectedState = "good-state" };
        callback.Start();
        var port = callback.BoundPort;

        Assert.Contains("400", await RawGetAsync(port, "/callback?code=c&state=forged"));
        Assert.Contains("400", await RawGetAsync(port, "/callback?error=access_denied&state=forged"));
        Assert.Contains("400", await RawGetAsync(port, "/callback?code=c"));
        var pending = callback.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.Equal("timed out", (await pending).Error);

        Assert.Contains("200 OK", await RawGetAsync(port, "/callback?code=c&state=good-state"));
        Assert.True((await callback.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).Ok);
    }

    // ---- plan 546 second-round review fixes --------------------------------------------------------------------------

    [Fact]
    public async Task Gate_RefusesNonHttpsResourceMetadata_FromTheSdk()
    {
        await using var env = await Env.CreateAsync(configure: s => s.ResourceMetadataUrl = "http://mcp.test/.well-known/oauth-protected-resource/mcp");

        await env.Host.RefreshAsync();

        // The SDK's own fetch went through the gate: the plain-http metadata url never reached the server.
        Assert.DoesNotContain(env.Server.Seen, s => s.Uri.StartsWith("http://", StringComparison.Ordinal));
        Assert.NotEqual(DysonCustomMcpServerConnectionState.Connected, env.Status().State);
    }

    [Fact]
    public async Task Gate_CrossOriginRedirect_NeverReachesTheOtherOrigin_WithTheApiKey()
    {
        await using var env = await Env.CreateAsync(
            """{"url":"https://mcp.test/mcp","headers":{"X-Api-Key":"k"}}""", configure: s => s.RedirectPostsTo = "https://other.test/mcp");

        await env.Host.RefreshAsync();

        Assert.DoesNotContain(env.Server.Seen, s => s.Uri.Contains("other.test", StringComparison.Ordinal));
        Assert.Contains(env.Server.Seen, s => s.Uri == "https://mcp.test/mcp" && s.ApiKey);
        Assert.NotEqual(DysonCustomMcpServerConnectionState.Connected, env.Status().State);
    }

    [Fact]
    public async Task Gate_SameOriginRedirect_StillWorks_AndKeepsTheHeaders()
    {
        await using var env = await Env.CreateAsync(
            """{"url":"https://mcp.test/mcp","headers":{"X-Api-Key":"k"}}""", configure: s => s.RedirectPostsTo = "https://mcp.test/mcp/");

        await env.SignInAsync();

        Assert.Contains(env.Server.Seen, s => s.Uri == "https://mcp.test/mcp/" && s.ApiKey);
    }

    [Fact]
    public async Task SelectIssuer_MatchesAPinWithUppercaseHostAndExplicitPort()
    {
        const string issuer = "https://AUTH.test:443";
        await using var env = await Env.CreateAsync(configure: s => { s.PrmAuthServer = issuer; s.MetadataIssuer = issuer; });
        env.Browser = url => Env.Redirect(url, "good-code", null, issuer); // the SDK compares iss with the metadata issuer verbatim

        await env.SignInAsync();

        Assert.NotNull((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
        Assert.Equal("auth.test", env.Status().AuthorizationServerHost);
    }

    [Fact]
    public async Task LoopbackCallback_RequireState_RefusesEverythingUntilTheStateIsSet()
    {
        await using var callback = new DysonLoopbackOAuthCallback(0, "/callback", "MCP") { RequireState = true };
        callback.Start();
        var port = callback.BoundPort;

        // A forged callback that arrives before the state is known gets a 400 and does not complete the wait.
        Assert.Contains("400", await RawGetAsync(port, "/callback?code=forged&state=anything"));
        Assert.Contains("400", await RawGetAsync(port, "/callback?error=access_denied"));
        Assert.Equal("timed out", (await callback.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None)).Error);

        callback.ExpectedState = "real";
        Assert.Contains("400", await RawGetAsync(port, "/callback?code=forged&state=anything"));
        Assert.Contains("200 OK", await RawGetAsync(port, "/callback?code=c&state=real"));
        Assert.Equal("c", (await callback.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None)).Code);
    }

    [Fact]
    public async Task PasteBack_IsRefusedWhileTheStateIsUnset()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = _ => Task.CompletedTask;
        await env.Host.RefreshAsync();

        var task = env.Service.AuthorizeAsync(env.Host, Id);
        await env.WaitUrlAsync();
        var state = Uri.EscapeDataString(System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query)["state"]!);

        // Wrong state is refused; the right one (the state of this transaction) is accepted.
        Assert.True(env.Service.SubmitRedirectUrl(env.WorkDir, Id, "http://127.0.0.1:1/callback?code=good-code&state=other").IsError);
        Assert.False(env.Service.SubmitRedirectUrl(env.WorkDir, Id, $"http://127.0.0.1:1/callback?code=good-code&state={state}&iss={Uri.EscapeDataString(FakeMcpOAuthServer.AuthUrl)}").IsError);
        Assert.False((await task).IsError);
    }

    [Fact]
    public async Task Hosts_AreShownAsPunycode_NotAsALookAlikeUnicodeHost()
    {
        const string cyrillic = "https://\u0430pple.test"; // U+0430 CYRILLIC SMALL LETTER A
        var punycode = new Uri(cyrillic).IdnHost;
        Assert.StartsWith("xn--", punycode);

        Assert.Equal(punycode, DysonMcpOAuthService.HostOf(cyrillic));
        Assert.Equal(punycode, new DysonCustomMcpServerStatus { ServerId = "x", PendingAuthorizationUri = cyrillic + "/authorize?state=s" }.PendingAuthorizationHost);

        await using var env = await Env.CreateAsync($$"""{"url":"{{cyrillic}}/mcp"}""");
        await env.Host.RefreshAsync();
        Assert.Equal(punycode, env.Status().EndpointHost);
    }

    [Fact]
    public async Task Authorize_RefusesWhenTheAuthorizationServerChangedSinceItWasShown()
    {
        await using var env = await Env.CreateAsync();
        await env.Host.RefreshAsync();
        Assert.Equal("auth.test", env.Status().AuthorizationServerHost);

        // The PRM now names another server: the user saw auth.test, so no browser opens for auth2.test.
        env.Server.PrmAuthServer = "https://auth2.test";
        env.Server.MetadataIssuer = "https://auth2.test";
        var result = await env.Service.AuthorizeAsync(env.Host, Id);

        Assert.True(result.IsError);
        Assert.Equal("The sign-in server changed to auth2.test. Check it and click Sign in again.", result.Error);
        Assert.Empty(env.Urls);
        Assert.Equal("auth2.test", env.Status().AuthorizationServerHost);
    }

    [Fact]
    public async Task Authorize_KeepsTheOldCredential_UntilTheNewTokensAreStored()
    {
        await using var env = await Env.CreateAsync();
        await env.SignInAsync();
        var before = (await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value!;
        var oldValue = before.ProtectedValue.ToArray();

        // A second sign-in that is cancelled loses nothing.
        env.Browser = _ => Task.CompletedTask;
        var task = env.Service.AuthorizeAsync(env.Host, Id);
        for (var i = 0; i < 200 && env.Urls.Count < 2; i++)
            await Task.Delay(50);
        Assert.Equal(2, env.Urls.Count);
        env.Service.CancelAuthorize(env.WorkDir, Id);
        Assert.True((await task.WaitAsync(TimeSpan.FromSeconds(15))).IsError);
        var kept = (await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value;
        Assert.NotNull(kept);
        Assert.Equal(oldValue, kept.ProtectedValue);

        // A completed one replaces the row.
        env.Browser = null;
        var again = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(again.IsError, again.IsError ? again.Error : null);
        var replaced = (await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value!;
        Assert.NotEqual(oldValue, replaced.ProtectedValue.ToArray());
    }

    [Fact]
    public void SanitizeMessage_CutsBodiesAtTheirMarkers_StripsBidi_AndMapsOnlyTheSdksPkceText()
    {
        const string sentinel = "BODY-SENTINEL-9913";
        // text/plain bodies after the SDK's markers.
        Assert.DoesNotContain(sentinel, DysonMcpOAuthService.SanitizeMessage($"Token exchange failed with status 400 (BadRequest). {sentinel}"));
        Assert.DoesNotContain(sentinel, DysonMcpOAuthService.SanitizeMessage($"Dynamic client registration failed with status 400: {sentinel}"));
        Assert.DoesNotContain(sentinel, DysonMcpOAuthService.SanitizeMessage($"Response status code does not indicate success: 401 (Unauthorized). Response body: {sentinel}"));
        Assert.Contains("failed with status 400", DysonMcpOAuthService.SanitizeMessage($"Token exchange failed with status 400 (BadRequest) {sentinel}"));
        Assert.DoesNotContain(sentinel, DysonMcpOAuthService.SanitizeMessage($"Token exchange failed with status 400 (BadRequest) {sentinel}"));

        // Bidi and control characters never reach the UI.
        Assert.Equal("abcdef", DysonMcpOAuthService.SanitizeMessage("abc\u202Edef\u0007\u200F"));

        // Only the SDK's exact missing-methods / no-S256 texts mean "no PKCE S256".
        Assert.Equal(
            "The authorization server does not advertise PKCE S256, so sign-in is refused.",
            DysonMcpOAuthService.SanitizeMessage("Authorization server metadata 'https://a.test' does not include 'code_challenge_methods_supported'. MCP clients require PKCE support and must refuse to proceed."));
        Assert.Equal("PKCE verifier mismatch", DysonMcpOAuthService.SanitizeMessage("PKCE verifier mismatch"));
        Assert.Equal("S256 is a hash", DysonMcpOAuthService.SanitizeMessage("S256 is a hash"));
    }

    [Fact]
    public void SafeError_AnchorsAtTheEndOfTheString()
    {
        Assert.Equal("unknown", DysonLoopbackOAuthCallback.SafeError("access_denied\n"));
        Assert.Equal("access_denied", DysonLoopbackOAuthCallback.SafeError("access_denied"));
    }

    [Fact]
    public async Task LoopbackCallback_OversizedRequest_IsRefused()
    {
        await using var callback = new DysonLoopbackOAuthCallback(0, "/callback", "MCP");
        callback.Start();
        var big = new string('a', 10_000);
        try
        {
            Assert.Contains("400", await RawGetAsync(callback.BoundPort, $"/callback?code=c&state=s&pad={big}"));
        }
        catch (IOException)
        {
            // The listener closed the connection while the rest of the oversized request was still unread: also a refusal.
        }

        Assert.Equal("timed out", (await callback.WaitAsync(TimeSpan.FromMilliseconds(200), CancellationToken.None)).Error);
    }

    [Fact]
    public void Loopback_SafeError_And_PlusStaysPlus()
    {
        Assert.Equal("access_denied", DysonLoopbackOAuthCallback.SafeError("access_denied"));
        Assert.Equal("unknown", DysonLoopbackOAuthCallback.SafeError("<script>alert(1)</script>"));
        Assert.Equal("unknown", DysonLoopbackOAuthCallback.SafeError(new string('a', 41)));
        Assert.Equal("unknown", DysonLoopbackOAuthCallback.ParseQuery("?error=Bad%20Value&state=s").Error);
        Assert.Equal("a+b", DysonLoopbackOAuthCallback.ParseQuery("?code=a+b&state=s").Code);
    }

    private static async Task<string> RawGetAsync(int port, string target)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }
}
