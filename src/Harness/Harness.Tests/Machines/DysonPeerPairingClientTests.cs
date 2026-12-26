using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using DysonHarness;

namespace Harness.Tests;

/// <summary>A peer transport whose only working member is <c>CreateHttp</c> (pairing, uploads); the rest is never reached.</summary>
internal sealed class ScriptedPeerTransport(Func<HttpMessageInvoker>? http = null) : IDysonPeerTransport
{
    public string Name => "stub";

    public bool CanReach(DysonPeerEndpoint endpoint) => true;

    public Task<Result<DysonPeerInfo, string>> ProbeAsync(DysonPeerEndpoint endpoint, string? expectedPin, CancellationToken ct) =>
        throw new NotSupportedException();

    public HttpMessageInvoker CreateHttp(DysonPeerEndpoint endpoint, string pin) =>
        http?.Invoke() ?? throw new NotSupportedException();

    public Task<Result<IDysonPeerChannel, string>> ConnectAsync(
        DysonPeerEndpoint endpoint, string pin, string token, CancellationToken ct) =>
        throw new NotSupportedException();
}

/// <summary>Plan 468 3B: <see cref="DysonPeerPairingClient"/> against a scripted HTTP handler, using the <c>auth-poll-*</c> contract fixtures.</summary>
public sealed class DysonPeerPairingClientTests
{
    private const string Created = """{"ticketId":"t1","pairingCode":"048213","pollAfterMs":1,"expiresInMs":60000}""";

    private static readonly DysonPeerEndpoint Endpoint = new("stub", "127.0.0.1", 1, "peer");

    private sealed class ScriptHandler(Func<HttpResponseMessage> create, Queue<Func<HttpResponseMessage>> polls) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
                Requests.Add(request.Method + " " + request.RequestUri!.OriginalString);
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(create());
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(polls.Dequeue()());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Func<HttpResponseMessage> Fixture(string file) =>
        () => Json(HttpStatusCode.OK, DysonRemoteToolCallsTests.Parse(file).ToJsonString());

    private static Func<HttpResponseMessage> Pending() =>
        () => Json(HttpStatusCode.OK, """{"status":"pending","retryAfterMs":1}""");

    private static async Task<(Result<DysonPairingGrant, string> Result, ScriptHandler Handler, DysonPairingTicket? Ticket)> RunAsync(
        Func<HttpResponseMessage>? create = null, params Func<HttpResponseMessage>[] polls)
    {
        var handler = new ScriptHandler(create ?? (() => Json(HttpStatusCode.Created, Created)), new Queue<Func<HttpResponseMessage>>(polls));
        var client = new DysonPeerPairingClient(new ScriptedPeerTransport(() => new HttpMessageInvoker(handler)));
        DysonPairingTicket? ticket = null;
        var result = await client.PairAsync(Endpoint, new string('a', 64), "Studio PC", "1.0", t => ticket = t, CancellationToken.None);
        return (result, handler, ticket);
    }

    [Fact]
    public async Task Pending_then_accepted_returns_the_grant_and_reports_the_ticket()
    {
        var (result, handler, ticket) = await RunAsync(null, Pending(), Fixture("auth-poll-accepted.json"));

        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
        Assert.Equal(Guid.Parse("5e0b6a1c-3f42-4d7a-8c19-b2e4f7a96d03"), result.Value.DeviceId);
        Assert.StartsWith("dyson1.", result.Value.Token);
        Assert.Equal("048213", ticket!.PairingCode);
        Assert.Equal(
            ["POST /api/remote/auth/requests", "GET /api/remote/auth/requests/t1", "GET /api/remote/auth/requests/t1"],
            handler.Requests);
    }

    [Fact]
    public async Task Denied_poll_is_denied()
    {
        var (result, _, _) = await RunAsync(null, Fixture("auth-poll-denied.json"));

        Assert.Equal(DysonPeerPairingClient.DeniedError, result.Error);
    }

    [Fact]
    public async Task Expired_poll_is_expired()
    {
        var (result, _, _) = await RunAsync(null, Fixture("auth-poll-expired.json"));

        Assert.Equal(DysonPeerPairingClient.ExpiredError, result.Error);
    }

    [Fact]
    public async Task A_404_poll_is_ticket_lost()
    {
        var (result, _, _) = await RunAsync(null, () => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Equal(DysonPeerPairingClient.TicketLostError, result.Error);
    }

    [Fact]
    public async Task A_429_poll_waits_the_Retry_After_then_polls_again()
    {
        var limited = () =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return response;
        };
        var clock = Stopwatch.StartNew();

        var (result, handler, _) = await RunAsync(null, limited, Fixture("auth-poll-accepted.json"));

        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(900), $"waited only {clock.Elapsed}");
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task Hostile_poll_and_expiry_values_are_clamped()
    {
        var hostile = () => Json(HttpStatusCode.Created, """{"ticketId":"t1","pairingCode":"048213","pollAfterMs":0,"expiresInMs":2000000000}""");
        var clock = Stopwatch.StartNew();

        var (result, _, ticket) = await RunAsync(hostile, Fixture("auth-poll-accepted.json"));

        Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
        Assert.Equal(600_000, ticket!.ExpiresInMs);
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(450), $"polled after only {clock.Elapsed}");
        Assert.Equal(500, DysonPeerPairingClient.ClampDelay(-5));
        Assert.Equal(30_000, DysonPeerPairingClient.ClampDelay(int.MaxValue));
    }

    [Fact]
    public async Task A_429_create_is_too_many_pending_and_polls_nothing()
    {
        var (result, handler, ticket) = await RunAsync(() => new HttpResponseMessage(HttpStatusCode.TooManyRequests));

        Assert.Equal(DysonPeerPairingClient.TooManyPendingError, result.Error);
        Assert.Null(ticket);
        Assert.Single(handler.Requests);
    }

    [Theory]
    // The exact body a 2026.12.211 host (pre-C39) returns for platform "desktop".
    [InlineData("""{"title":"invalid_request","status":400,"detail":"platform must be \"android\" or \"ios\"."}""", DysonPeerPairingClient.DesktopUnsupportedError)]
    [InlineData("""{"title":"invalid_request","status":400,"detail":"deviceName must be 1-64 characters."}""", DysonPeerPairingClient.InvalidRequestError)]
    [InlineData("not json", DysonPeerPairingClient.InvalidRequestError)]
    public async Task A_400_create_names_an_old_host_by_its_platform_detail(string body, string expected)
    {
        var (result, _, _) = await RunAsync(() => Json(HttpStatusCode.BadRequest, body));

        Assert.Equal(expected, result.Error);
    }
}
