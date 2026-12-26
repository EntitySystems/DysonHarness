using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using DysonHarness;
using Harness.UI.Remote;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>Real loopback Kestrel on port 0 with a temp certificate; the client pins the certificate SHA-256.</summary>
public partial class DysonRemoteHostTests
{
    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly DysonRemoteServiceFixture _service;
        private readonly string _certDir;

        private HostFixture(string certDir, WebApplication app, HttpClient client, string fingerprint, DysonRemoteServiceFixture service)
        {
            _certDir = certDir;
            App = app;
            Client = client;
            Fingerprint = fingerprint;
            _service = service;
        }

        private System.Security.Cryptography.X509Certificates.X509Certificate2? _cert;
        private DysonSessionRuntimeRegistry? _registry;
        private string? _workDir;

        public const string SeedWorkDirectoryName = "Seed WD";

        public Guid WorkDirectoryId { get; private set; }
        public Guid SessionId { get; private set; }
        public Guid MetaSessionId { get; private set; }
        public string WorkDir => _workDir!;
        public int Port => Client.BaseAddress!.Port;

        /// <summary>The live session instance the facade subscribes to (the runtime caches loaded sessions).</summary>
        public async Task<DysonAgentSession> LoadLiveAsync(Guid sessionId)
        {
            var runtime = await _registry!.GetOrCreateAsync(DysonSubjects.Local);
            var loaded = await runtime.Value.LoadSessionAsync(sessionId);
            Assert.True(loaded.IsSuccess, loaded.IsError ? loaded.Error : null);
            return loaded.Value;
        }

        public WebApplication App { get; }
        public HttpClient Client { get; }
        public string Fingerprint { get; }
        public DysonRemoteAccessService Service => _service.Service;
        public DysonDbAccessor Accessor => _service.Accessor;
        public DysonMessageBus Bus => _service.Bus;
        public Task<(string Token, Guid DeviceId)> PairAsync(string name = "Pixel") => _service.PairAsync(name);
        public Task<(string Ticket, Guid RequestId)> CreateAsync(string name = "Pixel") => _service.CreateAsync(name);

        /// <param name="withSessions">Also seeds a work directory + session and forwards a session facade over a stub runtime.</param>
        public static async Task<HostFixture> StartAsync(bool withSessions = false, bool withMeta = false)
        {
            var (dir, protector) = DysonRemoteCertificateTests.TempStore();
            var service = new DysonRemoteServiceFixture();
            // Kept alive for the fixture's lifetime: Kestrel serves with this instance.
            var cert = DysonRemoteCertificate.LoadOrCreate(dir, protector, "Dyson test").Value;
            var fingerprint = DysonRemoteCertificate.Fingerprint(cert);

            var staging = new DysonRemoteUploadStaging(Path.Combine(dir, "uploads"), null);
            var forwardServices = new ServiceCollection()
                .AddSingleton(service.Service)
                .AddSingleton(service.Bus)
                .AddSingleton(staging);
            DysonSessionRuntimeRegistry? registry = null;
            string? workDir = null;
            Guid workDirectoryId = default;
            Guid sessionId = default;
            Guid metaSessionId = default;
            if (withSessions)
            {
                registry = new DysonSessionRuntimeRegistry(
                    new StubScopeFactory(DysonTempDb.Sessions(service.Accessor), service.Bus));
                workDir = Path.Combine(Path.GetTempPath(), "dyson-hub-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(workDir);
                var wd = await DysonTempDb.WorkDirectories(service.Accessor).CreateAsync(workDir, SeedWorkDirectoryName);
                Assert.True(wd.IsSuccess, wd.IsError ? wd.Error : null);
                workDirectoryId = wd.Value;
                var runtime = await registry.GetOrCreateAsync(DysonSubjects.Local);
                Assert.True(runtime.IsSuccess, runtime.IsError ? runtime.Error : null);
                var created = await runtime.Value.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
                {
                    RuntimeId = 0,
                    AgentMode = DysonAgentModes.Work,
                    WorkDirectoryId = workDirectoryId,
                    Title = "Hub test session",
                    SystemPromptSnapshot = "test",
                });
                Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
                sessionId = created.Value;
                if (withMeta)
                {
                    var meta = await runtime.Value.Sessions.CreateSessionAsync(DysonMetaAgentRootsTests.MetaRequest(workDirectoryId));
                    Assert.True(meta.IsSuccess, meta.IsError ? meta.Error : null);
                    metaSessionId = meta.Value;
                }

                forwardServices.AddSingleton(new DysonRemoteSessionFacade(
                    service.Services.GetRequiredService<IServiceScopeFactory>(), registry, service.Bus, staging));
            }

            var forward = forwardServices.BuildServiceProvider();
            var built = await DysonRemoteAccessHost.BuildAppAsync(
                new DysonRemoteHostConfig(0, "Test Desktop", Guid.NewGuid().ToString("D"), LoopbackOnly: true), cert, forward);
            Assert.True(built.IsSuccess, built.IsError ? built.Error : null);

            var address = built.Value.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, presented, _, _) =>
                    presented is not null && Convert.ToHexStringLower(SHA256.HashData(presented.RawData)) == fingerprint,
            };
            var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            return new HostFixture(dir, built.Value, client, fingerprint, service)
            {
                _cert = cert,
                _registry = registry,
                _workDir = workDir,
                WorkDirectoryId = workDirectoryId,
                SessionId = sessionId,
                MetaSessionId = metaSessionId,
            };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.DisposeAsync();
            if (_registry is not null)
                await _registry.DisposeAsync();
            _service.Dispose();
            _cert?.Dispose();
            if (_workDir is not null && Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
            if (Directory.Exists(_certDir))
                Directory.Delete(_certDir, recursive: true);
        }
    }

    private static readonly object NewRequest = new { deviceName = "Pixel 9", platform = "android", appVersion = "1.0" };

    [Fact]
    public async Task Http_pairing_round_trip()
    {
        await using var host = await HostFixture.StartAsync();
        var http = host.Client;

        var info = await http.GetFromJsonAsync<JsonElement>("/api/remote/info");
        Assert.Equal(1, info.GetProperty("api").GetInt32());
        Assert.Equal(host.Fingerprint, info.GetProperty("fingerprint").GetString());

        var created = await http.PostAsJsonAsync("/api/remote/auth/requests", NewRequest);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticket = await created.Content.ReadFromJsonAsync<JsonElement>();
        var ticketId = ticket.GetProperty("ticketId").GetString()!;
        Assert.Equal(43, ticketId.Length);
        Assert.Equal(6, ticket.GetProperty("pairingCode").GetString()!.Length);

        var pending = await http.GetFromJsonAsync<JsonElement>("/api/remote/auth/requests/" + ticketId);
        Assert.Equal("pending", pending.GetProperty("status").GetString());
        Assert.False(pending.TryGetProperty("token", out _));

        var requestId = (await host.Service.ListPendingRequestsAsync()).Value.Single().Id;
        Assert.True((await host.Service.DecideAsync(requestId, allow: true)).IsSuccess);

        await Task.Delay(1100); // poll limit: 1 per second per ticket
        var accepted = await http.GetFromJsonAsync<JsonElement>("/api/remote/auth/requests/" + ticketId);
        Assert.Equal("accepted", accepted.GetProperty("status").GetString());
        var token = accepted.GetProperty("token").GetString()!;

        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/remote/auth/requests/" + ticketId)).StatusCode);

        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/remote/me");
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var meResponse = await http.SendAsync(me);
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        var body = await meResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pixel 9", body.GetProperty("name").GetString());
        Assert.Equal("android", body.GetProperty("platform").GetString());
    }

    [Fact]
    public async Task Revoked_token_gets_401()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, deviceId) = await host.PairAsync();
        Assert.True((await host.Service.RevokeAsync(deviceId)).IsSuccess);

        var response = await Get(host.Client, "/api/remote/me", token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("revoked", problem.GetProperty("title").GetString());
        Assert.Equal(401, problem.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task Invalid_or_missing_bearer_gets_401_invalid_token()
    {
        await using var host = await HostFixture.StartAsync();

        var bad = await Get(host.Client, "/api/remote/me", "dyson1.AAAAAAAAAAAAAAAAAAAAAA.not-a-secret");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal("invalid_token", (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());

        var none = await Get(host.Client, "/api/remote/me", null);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("invalid_token", (await none.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Delete_me_revokes_own_token()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, _) = await host.PairAsync();

        using var delete = new HttpRequestMessage(HttpMethod.Delete, "/api/remote/me");
        delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.SendAsync(delete)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Get(host.Client, "/api/remote/me", token)).StatusCode);
    }

    private static async Task<HttpResponseMessage> PostUpload(HttpClient http, string? token, HttpContent body, string query = "?fileName=report.pdf")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/remote/uploads" + query) { Content = body };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(request);
    }

    [Fact]
    public async Task Upload_without_token_is_401()
    {
        await using var host = await HostFixture.StartAsync();

        var response = await PostUpload(host.Client, null, new ByteArrayContent([1, 2, 3]));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Upload_streams_past_the_global_64KB_body_limit_and_returns_201()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, _) = await host.PairAsync();
        var bytes = new byte[200 * 1024]; // > Kestrel's global 64 KB: [RequestSizeLimit] must override it

        var response = await PostUpload(host.Client, token, new ByteArrayContent(bytes));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(Guid.Empty, body.GetProperty("uploadId").GetGuid());
        Assert.Equal("report.pdf", body.GetProperty("fileName").GetString());
        Assert.Equal(bytes.Length, body.GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Upload_over_max_raw_bytes_is_413()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, _) = await host.PairAsync();

        // Non-seekable stream => chunked, no Content-Length: the limit is enforced while reading, not from the header.
        var response = await PostUpload(
            host.Client, token, new StreamContent(new ZeroStream(DysonComposerUploads.MaxRawBytes + 1L)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    /// <summary>Non-seekable read-only stream of <c>length</c> zero bytes (a counted generator, no big allocation).</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        private long _left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, _left);
            Array.Clear(buffer, offset, n);
            _left -= n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Upload_without_file_name_or_empty_body_is_400()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, _) = await host.PairAsync();

        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await PostUpload(host.Client, token, new ByteArrayContent([1]), query: "")).StatusCode);
        Assert.Equal(
            HttpStatusCode.BadRequest,
            (await PostUpload(host.Client, token, new ByteArrayContent([]))).StatusCode);
    }

    [Fact]
    public async Task Ninth_staged_upload_for_a_device_is_201_and_evicts_the_first()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, deviceId) = await host.PairAsync();

        Guid first = default;
        for (var i = 0; i < DysonRemoteUploadStaging.MaxPerDevice; i++)
        {
            var created = await PostUpload(host.Client, token, new ByteArrayContent([1]));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            if (i == 0)
                first = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("uploadId").GetGuid();
            await Task.Delay(5); // distinct StagedUtc so "oldest" is deterministic
        }

        Assert.Equal(HttpStatusCode.Created, (await PostUpload(host.Client, token, new ByteArrayContent([1]))).StatusCode);
        var staging = host.App.Services.GetRequiredService<DysonRemoteUploadStaging>();
        Assert.Equal(DysonRemoteUploadStaging.NotFound, staging.Claim(deviceId, [first]).Error);
    }

    [Fact]
    public async Task Hub_max_receive_message_size_is_50_MB()
    {
        await using var host = await HostFixture.StartAsync();

        var options = host.App.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.SignalR.HubOptions>>().Value;

        Assert.Equal(50 * 1024 * 1024, DysonRemoteAccessHost.HubMaxReceiveMessageBytes);
        Assert.Equal(50 * 1024 * 1024, options.MaximumReceiveMessageSize);
    }

    [Fact]
    public async Task Remote_host_does_not_serve_blazor_or_file_preview()
    {
        await using var host = await HostFixture.StartAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/__dyson/file-preview/x")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/_framework/blazor.web.js")).StatusCode);
    }

    [Fact]
    public async Task Fourth_pending_request_gets_429_with_retry_after()
    {
        await using var host = await HostFixture.StartAsync();

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Created, (await host.Client.PostAsJsonAsync("/api/remote/auth/requests", NewRequest)).StatusCode);

        var fourth = await host.Client.PostAsJsonAsync("/api/remote/auth/requests", NewRequest);
        Assert.Equal(HttpStatusCode.TooManyRequests, fourth.StatusCode);
        Assert.True(fourth.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Invalid_pairing_input_is_400_problem()
    {
        await using var host = await HostFixture.StartAsync();

        var response = await host.Client.PostAsJsonAsync(
            "/api/remote/auth/requests", new { deviceName = "", platform = "android", appVersion = "1" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Cancel_pending_ticket_returns_204_then_poll_404()
    {
        await using var host = await HostFixture.StartAsync();
        var created = await host.Client.PostAsJsonAsync("/api/remote/auth/requests", NewRequest);
        var ticketId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticketId").GetString()!;

        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.DeleteAsync("/api/remote/auth/requests/" + ticketId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("/api/remote/auth/requests/" + ticketId)).StatusCode);
    }

    // ---- Hub -------------------------------------------------------------------------------

    [Fact]
    public async Task Hub_rejects_missing_token()
    {
        await using var host = await HostFixture.StartAsync();

        var negotiate = await host.Client.PostAsync("/hubs/remote/negotiate?negotiateVersion=1", content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, negotiate.StatusCode);
        Assert.Equal("invalid_token", (await negotiate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());

        await Assert.ThrowsAsync<WebSocketException>(() => HubClient.ConnectAsync(host, token: null));
    }

    [Fact]
    public async Task Hub_negotiate_and_upgrade_with_revoked_token_return_401_revoked_problem()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, deviceId) = await host.PairAsync();
        Assert.True((await host.Service.RevokeAsync(deviceId)).IsSuccess);

        using var negotiate = new HttpRequestMessage(HttpMethod.Post, "/hubs/remote/negotiate?negotiateVersion=1");
        negotiate.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var negotiated = await host.Client.SendAsync(negotiate);
        Assert.Equal(HttpStatusCode.Unauthorized, negotiated.StatusCode);
        Assert.Equal("application/problem+json", negotiated.Content.Headers.ContentType?.MediaType);
        Assert.Equal("revoked", (await negotiated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());

        var upgrade = await Get(host.Client, "/hubs/remote", token);
        Assert.Equal(HttpStatusCode.Unauthorized, upgrade.StatusCode);
        Assert.Equal("revoked", (await upgrade.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Hub_accepts_skipNegotiation_websocket_with_bearer_header()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);

        var info = await hub.InvokeAsync("GetServerInfo");

        Assert.False(info.TryGetProperty("error", out _));
        var result = info.GetProperty("result");
        Assert.Equal("Test Desktop", result.GetProperty("name").GetString());
        Assert.Equal(1, result.GetProperty("api").GetInt32());
        Assert.False(result.TryGetProperty("fingerprint", out _));
    }

    [Fact]
    public async Task Hub_accepts_valid_token_and_ListWorkDirectories_works()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);

        var listed = await hub.InvokeAsync("ListWorkDirectories");

        var rows = listed.GetProperty("result");
        Assert.Equal(JsonValueKind.Array, rows.ValueKind);
        var row = Assert.Single(rows.EnumerateArray());
        Assert.Equal(HostFixture.SeedWorkDirectoryName, row.GetProperty("name").GetString());
        Assert.Equal(host.WorkDirectoryId, row.GetProperty("id").GetGuid());

        var sessions = await hub.InvokeAsync("ListSessions", host.WorkDirectoryId);
        var session = Assert.Single(sessions.GetProperty("result").EnumerateArray());
        Assert.Equal(host.SessionId, session.GetProperty("id").GetGuid());
        Assert.False(session.GetProperty("isMetaAgent").GetBoolean());
    }

    [Fact]
    public async Task SendPrompt_echoes_clientMessageId_on_TurnUpserted_and_GetConversation()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);
        Assert.False((await hub.InvokeAsync("Subscribe", host.SessionId)).TryGetProperty("error", out _));

        var sent = await hub.InvokeAsync("SendPrompt", host.SessionId, "hello from phone", "cid-123");
        Assert.False(sent.TryGetProperty("error", out _), sent.ToString());
        var turnId = sent.GetProperty("result").GetProperty("turnId").GetGuid();
        Assert.Equal("cid-123", sent.GetProperty("result").GetProperty("clientMessageId").GetString());

        var push = await hub.NextAsync(m =>
            m.TryGetProperty("target", out var t) && t.GetString() == "TurnUpserted"
            && m.GetProperty("arguments")[1].GetProperty("id").GetGuid() == turnId);
        Assert.Equal(host.SessionId, push.GetProperty("arguments")[0].GetGuid());
        Assert.Equal("cid-123", push.GetProperty("arguments")[1].GetProperty("clientMessageId").GetString());
        Assert.Equal("hello from phone", push.GetProperty("arguments")[1].GetProperty("instruction").GetString());

        var turn = await hub.WaitForTurnAsync(host.SessionId, turnId);
        Assert.Equal("cid-123", turn.GetProperty("clientMessageId").GetString());
    }

    [Fact]
    public async Task SendPrompt_accepts_max_length_non_ascii_prompt()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);

        var sent = await hub.InvokeAsync("SendPrompt", host.SessionId, new string('中', 20_000), null);
        Assert.False(sent.TryGetProperty("error", out _), sent.ToString());
        Assert.False((await hub.InvokeAsync("GetServerInfo")).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task GetConversation_sinceTurnId_is_inclusive_and_unknown_id_errors()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var sent = await hub.InvokeAsync("SendPrompt", host.SessionId, "prompt " + i, null);
            var id = sent.GetProperty("result").GetProperty("turnId").GetGuid();
            await hub.WaitForTurnAsync(host.SessionId, id);
            ids.Add(id);
        }

        var since = await hub.InvokeAsync("GetConversation", host.SessionId, null, ids[1], 50);
        var turns = since.GetProperty("result").GetProperty("turns").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()).ToList();
        Assert.Equal(ids.Skip(1), turns);
        Assert.False(since.GetProperty("result").GetProperty("hasMore").GetBoolean());

        var unknown = await hub.InvokeAsync("GetConversation", host.SessionId, null, Guid.NewGuid(), 50);
        Assert.Contains(DysonRemoteSessionFacade.UnknownTurnError, unknown.GetProperty("error").GetString());
    }

    [Fact]
    public async Task GetToolCall_hub_method_answers_and_errors_for_an_unknown_call()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);
        var sent = await hub.InvokeAsync("SendPrompt", host.SessionId, "with tool call", null);
        var turnId = sent.GetProperty("result").GetProperty("turnId").GetGuid();
        var turn = await hub.WaitForTurnAsync(host.SessionId, turnId);
        Assert.Equal("hub1", turn.GetProperty("toolCalls")[0].GetProperty("callId").GetString());

        var detail = (await hub.InvokeAsync("GetToolCall", host.SessionId, turnId, "hub1")).GetProperty("result");
        Assert.Equal("file body", detail.GetProperty("result").GetString());
        Assert.Equal("Completed", detail.GetProperty("status").GetString());
        var missing = await hub.InvokeAsync("GetToolCall", host.SessionId, turnId, "nope");
        Assert.Contains(DysonRemoteSessionFacade.UnknownToolCallError, missing.GetProperty("error").GetString());
        var badTurn = await hub.InvokeAsync("GetToolCall", host.SessionId, Guid.NewGuid(), "nope");
        Assert.Contains(DysonRemoteSessionFacade.UnknownTurnError, badTurn.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Meta_root_subscribe_pushes_PlansChanged_and_panel_methods_answer()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true, withMeta: true);
        var (token, _) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);

        var agents = await hub.InvokeAsync("ListMetaAgents", host.MetaSessionId);
        Assert.Empty(agents.GetProperty("result").GetProperty("agents").EnumerateArray());
        var notMeta = await hub.InvokeAsync("ListMetaAgents", host.SessionId);
        Assert.Contains(DysonRemoteSessionFacade.NotMetaSessionError, notMeta.GetProperty("error").GetString());

        var created = await DysonTempDb.Plans(host.Accessor).CreateAsync(
            host.WorkDirectoryId, DysonPlanKind.MetaPlan, "Hub plan", "# hub", null);
        Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
        var plans = await hub.InvokeAsync("ListPlans", host.WorkDirectoryId);
        Assert.Equal(created.Value, Assert.Single(plans.GetProperty("result").EnumerateArray()).GetProperty("id").GetInt64());
        var plan = await hub.InvokeAsync("GetPlan", host.WorkDirectoryId, created.Value);
        Assert.Equal("# hub", plan.GetProperty("result").GetProperty("markdown").GetString());
        var missing = await hub.InvokeAsync("GetPlan", host.WorkDirectoryId, created.Value + 1000);
        Assert.Contains(DysonRemoteSessionFacade.UnknownPlanError, missing.GetProperty("error").GetString());

        Assert.False((await hub.InvokeAsync("Subscribe", host.MetaSessionId)).TryGetProperty("error", out _));
        host.Bus.Publish(
            DysonBusScopes.WorkDirectory(host.WorkDirectoryId),
            new DysonPlansChangedEvent(host.WorkDirectoryId, created.Value));

        var push = await hub.NextAsync(m => m.TryGetProperty("target", out var t) && t.GetString() == "PlansChanged");
        Assert.Equal(host.WorkDirectoryId, push.GetProperty("arguments")[0].GetGuid());
        Assert.Equal(created.Value, Assert.Single(push.GetProperty("arguments")[1].EnumerateArray()).GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task Fourth_hub_connection_of_a_device_is_closed()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, _) = await host.PairAsync();
        var open = new List<HubClient>();
        try
        {
            for (var i = 0; i < DysonRemoteConnections.MaxConnectionsPerDevice; i++)
            {
                var hub = await HubClient.ConnectAsync(host, token);
                open.Add(hub);
                await hub.InvokeAsync("GetServerInfo"); // registered once OnConnectedAsync ran
            }

            await using var fourth = await HubClient.ConnectAsync(host, token);
            await fourth.WaitClosedAsync();

            Assert.False((await open[0].InvokeAsync("GetServerInfo")).TryGetProperty("error", out _));
        }
        finally
        {
            foreach (var hub in open)
                await hub.DisposeAsync();
        }
    }

    [Fact]
    public async Task Revoke_aborts_open_hub_connection()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var (token, deviceId) = await host.PairAsync();
        await using var hub = await HubClient.ConnectAsync(host, token);
        await hub.InvokeAsync("GetServerInfo");

        Assert.True((await host.Service.RevokeAsync(deviceId)).IsSuccess);

        var revoked = await hub.NextAsync(m => m.TryGetProperty("target", out var t) && t.GetString() == "Revoked");
        Assert.Equal(1, revoked.GetProperty("type").GetInt32());
        await hub.WaitClosedAsync();
    }

    /// <summary>Raw SignalR JSON-protocol client over a pinned wss socket (skip-negotiation path).</summary>
    private sealed class HubClient : IAsyncDisposable
    {
        private const char Separator = '\u001e';
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        private readonly ClientWebSocket _socket;
        private readonly List<JsonElement> _buffer = [];
        private readonly Queue<string> _frames = new();
        private int _nextId;
        private bool _closed;

        private HubClient(ClientWebSocket socket) => _socket = socket;

        public static async Task<HubClient> ConnectAsync(HostFixture host, string? token)
        {
            var socket = new ClientWebSocket();
            socket.Options.RemoteCertificateValidationCallback = (_, presented, _, _) =>
                presented is not null && Convert.ToHexStringLower(SHA256.HashData(presented.GetRawCertData())) == host.Fingerprint;
            if (token is not null)
                socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
            using var cts = new CancellationTokenSource(Timeout);
            try
            {
                await socket.ConnectAsync(new Uri($"wss://127.0.0.1:{host.Port}/hubs/remote"), cts.Token);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var client = new HubClient(socket);
            await client.SendRawAsync("{\"protocol\":\"json\",\"version\":1}");
            // The handshake response is the only frame without a "type".
            await client.NextAsync(m => !m.TryGetProperty("type", out _), failIfClosed: false);
            return client;
        }

        public async Task<JsonElement> InvokeAsync(string target, params object?[] args)
        {
            var id = Interlocked.Increment(ref _nextId).ToString();
            await SendRawAsync(JsonSerializer.Serialize(new { type = 1, invocationId = id, target, arguments = args }));
            return await NextAsync(m => m.TryGetProperty("type", out var t) && t.GetInt32() == 3
                && m.TryGetProperty("invocationId", out var i) && i.GetString() == id);
        }

        /// <summary>Polls GetConversation until the turn shows up (the stub session adds it on the drain thread).</summary>
        public async Task<JsonElement> WaitForTurnAsync(Guid sessionId, Guid turnId)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (DateTime.UtcNow < deadline)
            {
                var conversation = await InvokeAsync("GetConversation", sessionId, null, null, 200);
                if (conversation.TryGetProperty("result", out var result))
                {
                    foreach (var turn in result.GetProperty("turns").EnumerateArray())
                    {
                        if (turn.GetProperty("id").GetGuid() == turnId)
                            return turn;
                    }
                }

                await Task.Delay(50);
            }

            throw new TimeoutException("Turn never appeared in GetConversation.");
        }

        /// <summary>Next message matching <paramref name="match"/>; others stay buffered for later calls.</summary>
        public async Task<JsonElement> NextAsync(Func<JsonElement, bool> match, bool failIfClosed = true)
        {
            while (true)
            {
                for (var i = 0; i < _buffer.Count; i++)
                {
                    if (match(_buffer[i]))
                    {
                        var found = _buffer[i];
                        _buffer.RemoveAt(i);
                        return found;
                    }
                }

                if (!await ReadFrameAsync())
                {
                    if (failIfClosed)
                        throw new InvalidOperationException("Socket closed before the expected message.");
                    return default;
                }
            }
        }

        /// <summary>Reads until the server closes or aborts the socket.</summary>
        public async Task WaitClosedAsync()
        {
            while (await ReadFrameAsync())
            {
            }
        }

        private async Task SendRawAsync(string json) =>
            await _socket.SendAsync(
                Encoding.UTF8.GetBytes(json + Separator),
                WebSocketMessageType.Text,
                endOfMessage: true,
                new CancellationTokenSource(Timeout).Token);

        // False once the socket is closed or aborted. Pings (type 6) are dropped.
        private async Task<bool> ReadFrameAsync()
        {
            while (_frames.Count == 0)
            {
                if (_closed)
                    return false;
                var buffer = new byte[8192];
                using var message = new MemoryStream();
                using var cts = new CancellationTokenSource(Timeout);
                try
                {
                    WebSocketReceiveResult received;
                    do
                    {
                        received = await _socket.ReceiveAsync(buffer, cts.Token);
                        if (received.MessageType == WebSocketMessageType.Close)
                        {
                            _closed = true;
                            return false;
                        }

                        message.Write(buffer, 0, received.Count);
                    }
                    while (!received.EndOfMessage);
                }
                catch (WebSocketException)
                {
                    _closed = true; // aborted without a close frame
                    return false;
                }

                foreach (var part in Encoding.UTF8.GetString(message.ToArray()).Split(Separator, StringSplitOptions.RemoveEmptyEntries))
                    _frames.Enqueue(part);
            }

            var json = JsonDocument.Parse(_frames.Dequeue()).RootElement.Clone();
            if (!(json.TryGetProperty("type", out var type) && type.GetInt32() == 6))
                _buffer.Add(json);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_socket.State == WebSocketState.Open)
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
            catch (WebSocketException)
            {
                // Already gone.
            }

            _socket.Dispose();
        }
    }

    // ---- Stub runtime (facade needs a live session; no model, no UI) ---------------------

    private sealed class StubScopeFactory(IDysonSessionRepository sessions, DysonMessageBus bus) : IDysonSessionRuntimeScopeFactory
    {
        public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            var runtime = new DysonSessionRuntime(
                new DysonTempDb.MutableSubjectContext(subjectId), sessions, new LoadingFactory(sessions, bus));
            return Task.FromResult(Result<RuntimeScopeLease, string>.AsValue(new RuntimeScopeLease(subjectId, runtime)));
        }
    }

    private sealed class LoadingFactory(IDysonSessionRepository sessions, DysonMessageBus bus) : IDysonAgentSessionRuntimeFactory
    {
        public Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
            DysonAgentSessionRuntimeCreateRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
            Guid sessionId,
            CancellationToken cancellationToken = default)
        {
            var full = await sessions.GetFullSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            if (full.IsError)
                return Result<DysonAgentSessionRuntimeLease, string>.AsError(full.Error);

            var session = new StubSession(full.Value.Session.AgentMode, new DysonAgentSessionConfig { Bus = bus });
            session.BindStore(sessions);
            session.RestoreForTest(full.Value);
            return Result<DysonAgentSessionRuntimeLease, string>.AsValue(
                new DysonAgentSessionRuntimeLease(session, static () => ValueTask.CompletedTask));
        }
    }

    private sealed class StubProvider : DysonAgentProvider;

    /// <summary>A prompt just records the turn as completed (no model call).</summary>
    private sealed class StubSession(string mode, DysonAgentSessionConfig config)
        : DysonAgentSession(mode, config, new StubProvider())
    {
        public void BindStore(IDysonSessionRepository store) => SessionStore = store;

        public void RestoreForTest(DysonPersistedSession state) => RestoreFromPersisted(state);

        public override Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
            string agentMode,
            string task,
            string? context = null,
            IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
            string? modelSlug = null,
            string? reasoningEffort = null,
            IReadOnlyList<string>? contextFiles = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(string prompt, CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
        {
            turn.AssistantText = "ok";
            turn.CompletedUtc = DateTime.UtcNow;
            if (turn.Instruction == "with tool call")
            {
                var call = new DysonToolCall { CallId = "hub1", ToolName = "ReadFile", Stage = 1, ArgumentsJson = """{"path":"a.txt"}""" };
                turn.ToolCalls.Add(call);
                turn.PrepareAdditionalTrackedCalls();
                turn.TrackedToolCalls[0].SetWorking();
                turn.TrackedToolCalls[0].SetCompleted(new DysonToolCallResult { CallId = "hub1", ToolName = "ReadFile", Stage = 1, Content = "file body" });
            }

            AddTurn(turn);
            return Task.FromResult(VoidResult<string>.Success);
        }

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static Task<HttpResponseMessage> Get(HttpClient http, string path, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http.SendAsync(request);
    }
}
