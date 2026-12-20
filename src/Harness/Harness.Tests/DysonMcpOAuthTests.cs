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
        return uri.Host switch
        {
            "mcp.test" => HandleMcp(request, uri, body),
            "auth.test" => HandleAuth(request, uri, body),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private HttpResponseMessage HandleMcp(HttpRequestMessage request, Uri uri, string body)
    {
        if (uri.AbsolutePath.StartsWith("/.well-known/oauth-protected-resource", StringComparison.Ordinal))
            return Json(HttpStatusCode.OK, $$"""{"resource":"{{McpUrl}}","authorization_servers":["{{AuthUrl}}"],"scopes_supported":["read"]}""");

        if (McpStatus != 0)
            return new HttpResponseMessage((HttpStatusCode)McpStatus);
        if (request.Method != HttpMethod.Post)
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

        var bearer = request.Headers.Authorization?.ToString();
        bool ok;
        lock (_gate)
            ok = bearer is not null && bearer.StartsWith("Bearer ", StringComparison.Ordinal) && _valid.Contains(bearer[7..]);
        if (!ok)
        {
            var denied = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            denied.Headers.TryAddWithoutValidation(
                "WWW-Authenticate",
                "Bearer resource_metadata=\"https://mcp.test/.well-known/oauth-protected-resource/mcp\"");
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
                    ["issuer"] = AuthUrl,
                    ["authorization_endpoint"] = AuthUrl + "/authorize",
                    ["token_endpoint"] = AuthUrl + "/token",
                    ["revocation_endpoint"] = AuthUrl + "/revoke",
                    ["response_types_supported"] = new JsonArray("code"),
                    ["grant_types_supported"] = new JsonArray("authorization_code", "refresh_token"),
                    ["token_endpoint_auth_methods_supported"] = new JsonArray("none", "client_secret_post"),
                    ["client_id_metadata_document_supported"] = Cimd,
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
                return Json(HttpStatusCode.Created, new JsonObject
                {
                    ["client_id"] = $"dcr-{n}",
                    ["client_secret"] = $"dcr-secret-{n}",
                    ["client_secret_expires_at"] = SecretExpiresAt,
                    ["token_endpoint_auth_method"] = "client_secret_post",
                    ["redirect_uris"] = redirects,
                }.ToJsonString());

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
                else if (form.GetValueOrDefault("code") != "good-code" || string.IsNullOrEmpty(form.GetValueOrDefault("code_verifier")))
                {
                    return Json(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""");
                }

                int t;
                lock (_gate)
                {
                    t = ++_tokenN;
                    _valid.Add($"AT-{t}");
                }

                return Json(HttpStatusCode.OK,
                    $$"""{"access_token":"AT-{{t}}","refresh_token":"RT-{{t}}","token_type":"Bearer","expires_in":{{ExpiresIn}}}""");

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
            Service = new DysonMcpOAuthService(Repository, Protector, mode)
            {
                HttpHandler = () => Server,
                OpenUrl = OpenAsync,
            };
        }

        public DysonDbAccessor Accessor { get; }
        public DysonMcpOAuthCredentialRepository Repository { get; }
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
                Redirect(url, "good-code", null);
            return VoidResult<string>.Success;
        }

        /// <summary>Plays the browser: GET redirect_uri?code=..&amp;state=.. on the real loopback listener.</summary>
        public static void Redirect(string authUrl, string code, string? stateOverride)
        {
            var query = System.Web.HttpUtility.ParseQueryString(new Uri(authUrl).Query);
            var redirect = query["redirect_uri"]!;
            var state = stateOverride ?? query["state"]!;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var http = new HttpClient();
                    using var _ = await http.GetAsync($"{redirect}?code={code}&state={Uri.EscapeDataString(state)}");
                }
                catch (HttpRequestException)
                {
                    // Listener already gone (cancelled / timed out).
                }
            });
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
            await _connection.DisposeAsync();
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort temp cleanup */ }
        }
    }

    // ---- config ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Config_OAuthIsOnByDefaultForHttpAndOffForStdioHeaderAndFalse()
    {
        var root = Path.GetTempPath();
        Assert.NotNull(DysonCustomMcpConfigLoader.Parse(root, Id, PlainConfig).Value.OAuth);
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"command":"x"}""").Value.OAuth);
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","oauth":false}""").Value.OAuth);
        Assert.Null(DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp","headers":{"authorization":"Bearer x"}}""").Value.OAuth);
    }

    [Fact]
    public void Config_OAuthBlockAndMetadataUrlRules()
    {
        var root = Path.GetTempPath();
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

        var slash = DysonCustomMcpConfigLoader.Parse(root, Id, """{"url":"https://mcp.test/mcp/"}""").Value;
        Assert.NotEmpty(slash.Warnings);
    }

    // ---- silent connects ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Silent_ColdCimdServer_NeedsAuthorization_NoBrowser_NoRegistration()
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
    public async Task Silent_NoPkceS256_IsAnOrdinaryError()
    {
        await using var env = await Env.CreateAsync(configure: s => s.S256 = false);
        await env.Host.RefreshAsync();

        var status = env.Status();
        Assert.Equal(DysonCustomMcpServerConnectionState.Error, status.State);
        Assert.Contains("S256", status.LastError);
    }

    [Fact]
    public async Task Silent_Server500_StaysError()
    {
        await using var env = await Env.CreateAsync(configure: s => s.McpStatus = 500);
        await env.Host.RefreshAsync();

        Assert.Equal(DysonCustomMcpServerConnectionState.Error, env.Status().State);
        Assert.Empty(env.Urls);
    }

    [Fact]
    public async Task Silent_UnreachableServer_StaysError()
    {
        await using var env = await Env.CreateAsync();
        env.Service.HttpHandler = () => new ThrowingHandler();
        await env.Host.RefreshAsync();

        Assert.Equal(DysonCustomMcpServerConnectionState.Error, env.Status().State);
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("boom");
    }

    // ---- interactive sign-in ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Authorize_Cimd_StoresEncryptedTokens_AndConnects()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = true; s.Dcr = true; });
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

        // The client is known now: silent connects do not register, and a second sign-in reuses it.
        Assert.Equal(1, env.Server.Count("POST auth.test/register"));
        var again = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(again.IsError, again.IsError ? again.Error : null);
        Assert.Equal(1, env.Server.Count("POST auth.test/register"));
        Assert.All(env.Server.TokenForms, f => Assert.Equal("dcr-1", f["client_id"]));
    }

    [Fact]
    public async Task Authorize_Dcr_ExpiredClientSecret_RegistersAgain()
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
    public async Task Authorize_Dcr_InvalidClient_DropsTheStoredClientAndRetriesOnce()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        await env.Service.DisconnectAsync(env.WorkDir, Id);
        await env.ReconnectAsync();
        env.Server.RejectedClients.Add("dcr-1");

        var again = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.False(again.IsError, again.IsError ? again.Error : null);
        Assert.Equal(2, env.Server.Count("POST auth.test/register"));
        Assert.Equal("dcr-2", env.Server.TokenForms.Last()["client_id"]);
    }

    [Fact]
    public async Task Authorize_Dcr_BusyStoredPort_RegistersOnANewPort()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = true; });
        await env.SignInAsync();
        var firstPort = new Uri(System.Web.HttpUtility.ParseQueryString(new Uri(env.Urls.Single()).Query)["redirect_uri"]!).Port;
        await env.Service.DisconnectAsync(env.WorkDir, Id);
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
    public async Task Authorize_NoCimdNoDcr_PastedClientId_Works()
    {
        await using var env = await Env.CreateAsync(configure: s => { s.Cimd = false; s.Dcr = false; });
        await env.Host.RefreshAsync();
        Assert.True(env.Status().NeedsClientId);

        var failed = await env.Service.AuthorizeAsync(env.Host, Id);
        Assert.True(failed.IsError);
        Assert.StartsWith($"{Id} can't sign in automatically:", failed.Error);
        Assert.True(env.Status().NeedsClientId);
        Assert.Empty(env.Urls);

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
    public async Task Authorize_StateMismatch_Fails_NoTokens()
    {
        await using var env = await Env.CreateAsync();
        env.Browser = url =>
        {
            Env.Redirect(url, "good-code", "forged-state");
            return Task.CompletedTask;
        };
        await env.Host.RefreshAsync();

        var result = await env.Service.AuthorizeAsync(env.Host, Id);

        Assert.True(result.IsError);
        Assert.Empty(env.Server.TokenForms);
        Assert.Null((await env.Repository.GetAsync(DysonSubjects.Local, env.WorkDir, Id)).Value);
        Assert.False(env.Service.IsAuthorizing(env.WorkDir, Id));
        Assert.NotNull(env.Status().LastError);
    }

    [Fact]
    public async Task Authorize_PasteBack_ChecksPathAndIgnoresPort()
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

        var pasted = env.Service.SubmitRedirectUrl(env.WorkDir, Id, $"http://127.0.0.1:1/callback?code=good-code&state={state}");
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
    public async Task Authorize_DoesNotTouchCatalogOrMode()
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
    public async Task Refresh_UsesTheRefreshTokenAndResource()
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
    public async Task Refresh_Failure_BecomesNeedsAuthorization_AndToolCallsSaySo()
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
    public async Task Disconnect_RevokesAtTheDiscoveredEndpoint_DeletesTheRow_AndNeedsSignIn()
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
    public async Task Disconnect_FailedRevoke_StillDeletesAndWarns()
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

    [Fact]
    public void SignInPrompt_OffersOnlyOAuthServersThatNeedSignIn_PerVisit()
    {
        var state = new DysonMcpSignInPromptState();
        var wd = Guid.NewGuid();
        var rows = new[]
        {
            Row("a", DysonCustomMcpServerConnectionState.NeedsAuthorization),
            Row("b", DysonCustomMcpServerConnectionState.NeedsAuthorization),
            Row("c", DysonCustomMcpServerConnectionState.Connected),
            Row("d", DysonCustomMcpServerConnectionState.NeedsAuthorization, DysonCustomMcpAuthKind.Header),
            Row("e", DysonCustomMcpServerConnectionState.NeedsAuthorization, disabled: true),
        };

        Assert.Empty(state.Candidates(wd, true, rows)); // no visit yet
        state.BeginVisit(wd);
        Assert.Equal(["a", "b"], state.Candidates(wd, true, rows).Select(r => r.ServerId));
        Assert.Empty(state.Candidates(wd, false, rows)); // MCP off for the work directory
        Assert.Empty(state.Candidates(Guid.NewGuid(), true, rows)); // stale id

        state.Dismiss(["a"]);
        Assert.Equal(["b"], state.Candidates(wd, true, rows).Select(r => r.ServerId));

        // A remote detour hides the prompt but keeps the dismissed set; coming back to the same directory is the same visit.
        state.BeginVisit(null);
        Assert.Empty(state.Candidates(wd, true, rows));
        state.BeginVisit(wd);
        Assert.Equal(["b"], state.Candidates(wd, true, rows).Select(r => r.ServerId));

        // Another work directory starts a new visit and clears the dismissals.
        var other = Guid.NewGuid();
        state.BeginVisit(other);
        state.BeginVisit(wd);
        Assert.Equal(["a", "b"], state.Candidates(wd, true, rows).Select(r => r.ServerId));
    }

    [Fact]
    public void WorkDirectoryFocus_RaisesActiveChangedOnlyOnChange()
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
    public async Task LoopbackCallback_AnswersFixedPages_AndIsOneShot()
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
