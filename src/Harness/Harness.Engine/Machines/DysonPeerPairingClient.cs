using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DysonHarness;

/// <summary>The pairing code the user compares with the peer's approval prompt.</summary>
public sealed record DysonPairingTicket(string TicketId, string PairingCode, int ExpiresInMs);

/// <summary>The bearer token the peer minted for this client. <see cref="ToString"/> never prints the token.</summary>
public sealed class DysonPairingGrant(string token, Guid deviceId)
{
    public string Token { get; } = token;

    public Guid DeviceId { get; } = deviceId;

    public override string ToString() => $"DysonPairingGrant(DeviceId={DeviceId})";
}

/// <summary>
/// Client half of the pairing handshake (<c>POST /api/remote/auth/requests</c>, poll, <c>DELETE</c> on cancel), over the
/// transport's pinned HTTP. Errors: <c>denied</c>, <c>expired</c>, <c>cancelled</c>, <c>too_many_pending</c>,
/// <c>ticket_lost</c> (the peer forgot the ticket: start over, never retry the same one), <c>unreachable</c>, <c>invalid_request</c>,
/// <c>desktop_unsupported</c> (a host older than C39 answers <c>400 invalid_request</c> with a <c>platform</c> detail).
/// </summary>
public sealed class DysonPeerPairingClient(IDysonPeerTransport transport)
{
    public const string DeniedError = "denied";
    public const string ExpiredError = "expired";
    public const string CancelledError = "cancelled";
    public const string TooManyPendingError = "too_many_pending";
    public const string TicketLostError = "ticket_lost";
    public const string UnreachableError = "unreachable";
    public const string InvalidRequestError = "invalid_request";
    public const string DesktopUnsupportedError = "desktop_unsupported";

    private const int MaxTransientPollFailures = 3;
    private static readonly TimeSpan MaxPollDelay = TimeSpan.FromSeconds(30);
    private const int MinPollDelayMs = 500;
    private const int MaxExpiresMs = 600_000;

    private readonly IDysonPeerTransport _transport = transport ?? throw new ArgumentNullException(nameof(transport));

    /// <param name="onTicket">Called once with the pairing code, before polling starts.</param>
    public async Task<Result<DysonPairingGrant, string>> PairAsync(
        DysonPeerEndpoint endpoint,
        string pin,
        string deviceName,
        string appVersion,
        Action<DysonPairingTicket>? onTicket,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);

        using var http = _transport.CreateHttp(endpoint, pin);
        string? ticketId = null;
        var finished = false;
        try
        {
            var created = await CreateAsync(http, deviceName, appVersion, ct).ConfigureAwait(false);
            if (created.IsError)
                return Result<DysonPairingGrant, string>.AsError(created.Error);

            var ticket = created.Value.Ticket;
            ticketId = ticket.TicketId;
            onTicket?.Invoke(ticket);

            var deadline = DateTime.UtcNow.AddMilliseconds(ticket.ExpiresInMs);
            var delay = TimeSpan.FromMilliseconds(created.Value.PollAfterMs);
            var failures = 0;
            while (true)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                if (DateTime.UtcNow > deadline)
                {
                    finished = true;
                    return Result<DysonPairingGrant, string>.AsError(ExpiredError);
                }

                var polled = await PollAsync(http, ticketId, ct).ConfigureAwait(false);
                if (polled.IsError)
                {
                    if (polled.Error == UnreachableError && ++failures < MaxTransientPollFailures)
                        continue;
                    finished = polled.Error != UnreachableError;
                    return Result<DysonPairingGrant, string>.AsError(polled.Error);
                }

                failures = 0;
                var step = polled.Value;
                if (step.Grant is not null)
                {
                    finished = true;
                    return Result<DysonPairingGrant, string>.AsValue(step.Grant);
                }

                if (step.Terminal is not null)
                {
                    finished = true;
                    return Result<DysonPairingGrant, string>.AsError(step.Terminal);
                }

                delay = step.Delay;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (ticketId is not null && !finished)
                await CancelTicketAsync(http, ticketId).ConfigureAwait(false);
            return Result<DysonPairingGrant, string>.AsError(CancelledError);
        }
    }

    private static async Task<Result<(DysonPairingTicket Ticket, int PollAfterMs), string>> CreateAsync(
        HttpMessageInvoker http, string deviceName, string appVersion, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { deviceName, platform = "desktop", appVersion });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/remote/auth/requests")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

        try
        {
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return Fail<(DysonPairingTicket, int)>(TooManyPendingError);
            if (response.StatusCode == HttpStatusCode.BadRequest)
                return Fail<(DysonPairingTicket, int)>(await BadRequestErrorAsync(response, ct).ConfigureAwait(false));
            if (response.StatusCode != HttpStatusCode.Created)
                return Fail<(DysonPairingTicket, int)>(UnreachableError);

            using var doc = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var id = Str(root, "ticketId");
            var code = Str(root, "pairingCode");
            if (id is null || code is null)
                return Fail<(DysonPairingTicket, int)>(UnreachableError);

            var pollAfter = Int(root, "pollAfterMs") ?? 2000;
            // A hostile peer must not make us spin (tiny poll delay) or wait forever (huge expiry).
            var expires = Math.Clamp(Int(root, "expiresInMs") ?? 300_000, 1, MaxExpiresMs);
            return Result<(DysonPairingTicket, int), string>.AsValue((new DysonPairingTicket(id, code, expires), ClampDelay(pollAfter)));
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            return Fail<(DysonPairingTicket, int)>(UnreachableError);
        }
    }

    // A pre-C39 host (2026.12.211 and older) answers {"title":"invalid_request","detail":"platform must be \"android\" or \"ios\"."}.
    private static async Task<string> BadRequestErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var doc = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            return Str(doc.RootElement, "detail")?.StartsWith("platform", StringComparison.Ordinal) == true
                ? DesktopUnsupportedError
                : InvalidRequestError;
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            return InvalidRequestError;
        }
    }

    private sealed record PollStep(DysonPairingGrant? Grant, string? Terminal, TimeSpan Delay);

    private static async Task<Result<PollStep, string>> PollAsync(HttpMessageInvoker http, string ticketId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/remote/auth/requests/" + Uri.EscapeDataString(ticketId));
        try
        {
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return Fail<PollStep>(TicketLostError);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                return Result<PollStep, string>.AsValue(new PollStep(null, null, RetryAfter(response) ?? TimeSpan.FromSeconds(2)));
            if (!response.IsSuccessStatusCode)
                return Fail<PollStep>(UnreachableError);

            using var doc = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            switch (Str(root, "status"))
            {
                case "pending":
                    return Result<PollStep, string>.AsValue(new PollStep(null, null, TimeSpan.FromMilliseconds(ClampDelay(Int(root, "retryAfterMs") ?? 2000))));
                case "denied":
                    return Result<PollStep, string>.AsValue(new PollStep(null, DeniedError, TimeSpan.Zero));
                case "expired":
                    return Result<PollStep, string>.AsValue(new PollStep(null, ExpiredError, TimeSpan.Zero));
                case "accepted":
                    var token = Str(root, "token");
                    if (token is null || !Guid.TryParse(Str(root, "deviceId"), out var deviceId))
                        return Fail<PollStep>(UnreachableError);
                    return Result<PollStep, string>.AsValue(new PollStep(new DysonPairingGrant(token, deviceId), null, TimeSpan.Zero));
                default:
                    return Fail<PollStep>(UnreachableError);
            }
        }
        catch (Exception ex) when (IsTransient(ex, ct))
        {
            return Fail<PollStep>(UnreachableError);
        }
    }

    // Best effort: the ticket expires on its own.
    private static async Task CancelTicketAsync(HttpMessageInvoker http, string ticketId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/remote/auth/requests/" + Uri.EscapeDataString(ticketId));
            using var _ = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct) =>
        await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);

    private static bool IsTransient(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException or JsonException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

    private static Result<T, string> Fail<T>(string error) => Result<T, string>.AsError(error);

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta)
            return TimeSpan.FromMilliseconds(ClampDelay((int)Math.Min(delta.TotalMilliseconds, int.MaxValue)));
        return null;
    }

    internal static int ClampDelay(int ms) => (int)Math.Clamp(ms, MinPollDelayMs, (long)MaxPollDelay.TotalMilliseconds);

    private static string? Str(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? Int(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var el) && el.TryGetInt32(out var v)
            ? v
            : null;
}
