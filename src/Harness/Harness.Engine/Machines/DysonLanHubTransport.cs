using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace DysonHarness;

/// <summary>
/// <c>lan-https-signalr</c>: HTTPS + the SignalR hub over WebSockets (skipNegotiation, bearer header), like the iOS client.
/// Every connection checks SHA-256(leaf DER) against the pin before any byte is sent; the pin replaces CA and host name
/// validation. A mismatch is <see cref="IdentityChangedError"/> and is never retried or replaced silently. The token is
/// only handed to the SignalR access-token provider (a header); it is never logged and never in a URL.
/// </summary>
public sealed class DysonLanHubTransport : IDysonPeerTransport
{
    public const string TransportName = DysonLanMdnsDiscovery.TransportName;
    public const string IdentityChangedError = "identity_changed";
    public const string UnreachableError = "unreachable";
    public const string UnauthorizedError = "unauthorized";
    public const string UnsupportedApiError = "unsupported_api";

    private static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(30);

    public string Name => TransportName;

    public bool CanReach(DysonPeerEndpoint endpoint) =>
        endpoint is not null && string.Equals(endpoint.Transport, TransportName, StringComparison.Ordinal);

    /// <summary>Lowercase hex SHA-256 of the certificate's DER.</summary>
    public static string FingerprintOf(X509Certificate certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.GetRawCertData()));

    public static Uri BaseAddress(DysonPeerEndpoint endpoint) =>
        new UriBuilder(Uri.UriSchemeHttps, endpoint.Host, endpoint.Port).Uri;

    public async Task<Result<DysonPeerInfo, string>> ProbeAsync(
        DysonPeerEndpoint endpoint, string? expectedPin, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var pin = new PinCheck(expectedPin);
        using var http = new HttpClient(NewHandler(pin)) { Timeout = HttpTimeout };
        try
        {
            using var response = await http.GetAsync(new Uri(BaseAddress(endpoint), "/api/remote/info"), ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Result<DysonPeerInfo, string>.AsError(UnreachableError);

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id) || !root.TryGetProperty("api", out var apiEl) || !apiEl.TryGetInt32(out var api))
                return Result<DysonPeerInfo, string>.AsError("invalid_info");

            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
            var ver = root.TryGetProperty("ver", out var verEl) ? verEl.GetString() ?? "" : "";
            // The presented certificate is the identity, never the (self-declared) body field.
            var fingerprint = pin.Presented ?? "";
            return Result<DysonPeerInfo, string>.AsValue(new DysonPeerInfo(id, name, ver, api, fingerprint));
        }
        catch (Exception ex) when ((ex is HttpRequestException or JsonException or IOException or TaskCanceledException)
                                   && !ct.IsCancellationRequested)
        {
            return Result<DysonPeerInfo, string>.AsError(pin.Mismatch ? IdentityChangedError : UnreachableError);
        }
    }

    public HttpMessageInvoker CreateHttp(DysonPeerEndpoint endpoint, string pin)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        return new HttpClient(NewHandler(new PinCheck(pin)), disposeHandler: true)
        {
            BaseAddress = BaseAddress(endpoint),
            Timeout = HttpTimeout,
        };
    }

    public async Task<Result<IDysonPeerChannel, string>> ConnectAsync(
        DysonPeerEndpoint endpoint, string pin, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(pin);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);

        var check = new PinCheck(pin);
        var policy = new ReconnectPolicy { Check = check };
        var url = new UriBuilder(Uri.UriSchemeHttps, endpoint.Host, endpoint.Port, "/hubs/remote").Uri;
        var connection = new HubConnectionBuilder()
            .WithUrl(url, options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                // Sent as the Authorization header on the WebSocket upgrade (never as a query string on desktop).
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                options.WebSocketConfiguration = socket => socket.RemoteCertificateValidationCallback = check.Validate;
                options.HttpMessageHandlerFactory = _ => NewHandler(check);
            })
            .WithAutomaticReconnect(policy)
            .Build();

        var channel = new DysonHubPeerChannel(connection, policy);
        try
        {
            await connection.StartAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            return Result<IDysonPeerChannel, string>.AsError(
                check.Mismatch ? IdentityChangedError
                : IsUnauthorized(ex) ? UnauthorizedError
                : UnreachableError);
        }

        channel.MarkConnected();
        return Result<IDysonPeerChannel, string>.AsValue(channel);
    }

    /// <summary>A 401 from the peer: the typed status when the failure carries one, else the message (the WebSocket upgrade only reports it as text).</summary>
    internal static bool IsUnauthorized(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized })
                return true;
        }

        return ex?.Message.Contains("401", StringComparison.Ordinal) == true;
    }

    private static SocketsHttpHandler NewHandler(PinCheck pin) => new()
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = pin.Validate },
    };

    /// <summary>Certificate pin: with a pin the presented leaf must match it; without one the presented fingerprint is only recorded.</summary>
    internal sealed class PinCheck(string? expected)
    {
        public string? Presented { get; private set; }

        public bool Mismatch { get; private set; }

        public bool Validate(object? sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
        {
            if (certificate is null)
                return false;
            Presented = FingerprintOf(certificate);
            if (expected is null)
                return true;
            var ok = string.Equals(Presented, expected.Trim(), StringComparison.OrdinalIgnoreCase);
            if (!ok)
                Mismatch = true;
            return ok;
        }
    }

    /// <summary>1 / 2 / 5 / 10 / 30 s, then every 30 s, until the peer rejects the token or the channel is disposed.</summary>
    internal sealed class ReconnectPolicy : IRetryPolicy
    {
        private static readonly TimeSpan[] Delays =
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

        public volatile bool AuthRejected;
        public volatile bool Stopped;
        public PinCheck? Check;

        public TimeSpan? NextRetryDelay(RetryContext retryContext)
        {
            if (IsUnauthorized(retryContext.RetryReason))
                AuthRejected = true;
            if (AuthRejected || Stopped || Check?.Mismatch == true)
                return null;
            return Delays[Math.Min(retryContext.PreviousRetryCount, Delays.Length - 1)];
        }
    }
}

/// <summary>A live SignalR connection as an <see cref="IDysonPeerChannel"/>. Server errors surface as the hub's own message.</summary>
internal sealed class DysonHubPeerChannel : IDysonPeerChannel
{
    private const string HubErrorMarker = "HubException: ";

    private readonly HubConnection _connection;
    private readonly DysonLanHubTransport.ReconnectPolicy _policy;
    private int _state = (int)DysonPeerChannelState.Connecting;

    public DysonHubPeerChannel(HubConnection connection, DysonLanHubTransport.ReconnectPolicy policy)
    {
        _connection = connection;
        _policy = policy;
        _connection.Reconnecting += _ =>
        {
            Set(DysonPeerChannelState.Reconnecting);
            return Task.CompletedTask;
        };
        _connection.Reconnected += _ =>
        {
            Set(DysonPeerChannelState.Connected);
            return Task.CompletedTask;
        };
        _connection.Closed += _ =>
        {
            Set(DysonPeerChannelState.Closed);
            return Task.CompletedTask;
        };
        // Revoked() is followed by a server abort; never retry with a dead token.
        _connection.On("Revoked", () => _policy.AuthRejected = true);
    }

    public DysonPeerChannelState State => (DysonPeerChannelState)Volatile.Read(ref _state);

    public event Action<DysonPeerChannelState>? StateChanged;

    public bool AuthRejected => _policy.AuthRejected;

    public bool IdentityChanged => _policy.Check?.Mismatch == true;

    internal void MarkConnected() => Set(DysonPeerChannelState.Connected);

    public async Task<Result<T, string>> InvokeAsync<T>(string method, object?[] args, CancellationToken ct)
    {
        try
        {
            var value = await _connection.InvokeCoreAsync<T>(method, args, ct).ConfigureAwait(false);
            return Result<T, string>.AsValue(value!);
        }
        catch (HubException ex)
        {
            return Result<T, string>.AsError(StripHubError(ex.Message));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or WebSocketException
                                       or ObjectDisposedException or HttpRequestException)
        {
            return Result<T, string>.AsError("connection_lost");
        }
    }

    public IDisposable On(string eventName, Type[] argTypes, Func<object?[], Task> handler) =>
        _connection.On(eventName, argTypes, handler);

    public async ValueTask DisposeAsync()
    {
        _policy.Stopped = true;
        try
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            Set(DysonPeerChannelState.Closed);
        }
    }

    // "An unexpected error occurred invoking 'X' on the server. HubException: unknown_work_directory" -> "unknown_work_directory".
    internal static string StripHubError(string message)
    {
        var at = message.IndexOf(HubErrorMarker, StringComparison.Ordinal);
        return at < 0 ? message : message[(at + HubErrorMarker.Length)..];
    }

    private void Set(DysonPeerChannelState state)
    {
        if (Interlocked.Exchange(ref _state, (int)state) != (int)state)
            StateChanged?.Invoke(state);
    }
}
