using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using DysonHarness;
using Harness.UI.Remote.Mdns;
using Harness.UI.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Harness.UI.Remote;

/// <summary>What the remote app serves on <c>GET /api/remote/info</c> (contract: id, name, ver, api, fingerprint).</summary>
public sealed record DysonRemoteServerInfo(string Id, string Name, string Ver, int Api, string Fingerprint);

/// <summary>Listen configuration for the remote app. <paramref name="LoopbackOnly"/> is a test seam.</summary>
internal sealed record DysonRemoteHostConfig(int Port, string DisplayName, string InstallId, bool LoopbackOnly = false);

/// <summary>
/// Second Kestrel <see cref="WebApplication"/> (LAN, HTTPS with a pinned self-signed certificate) serving only the
/// remote controllers (and later the hub). No Razor, static files, antiforgery or file preview, so enabling remote
/// access can never expose the Blazor UI. Singleton + <see cref="IHostedService"/>; Local hosting mode only.
/// </summary>
public sealed class DysonRemoteAccessHost : IHostedService, IDisposable
{
    public const int DefaultPort = 47100;
    internal const string CreatePolicy = "dyson-remote-create";
    internal const string PollPolicy = "dyson-remote-poll";
    internal const string UploadPolicy = "dyson-remote-upload";

    /// <summary>SignalR <c>MaximumReceiveMessageSize</c>; over it the connection drops instead of returning an error.</summary>
    public const int HubMaxReceiveMessageBytes = 50 * 1024 * 1024;

    private readonly IServiceProvider _main;
    private readonly DysonRemoteAccessService _access;
    private readonly DysonMdnsAdvertiser _mdns = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _state = new();

    private WebApplication? _app;
    private X509Certificate2? _cert;
    private bool _running;
    private bool _stopped; // guarded by _gate: set at host shutdown so a late ApplyAsync never starts a listener
    private string? _status;
    private string? _lastError;
    private string? _fingerprint;
    private int? _port;

    public DysonRemoteAccessHost(IServiceProvider main, DysonRemoteAccessService access)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _access = access ?? throw new ArgumentNullException(nameof(access));
    }

    /// <summary>Registers the access service and this host. Local hosting mode only (Cloud never exposes a LAN port).</summary>
    public static void Register(IServiceCollection services, DysonHostingMode mode)
    {
        if (mode != DysonHostingMode.Local)
            return;

        services.AddSingleton(sp => new DysonRemoteAccessService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetService<DysonMessageBus>()));
        services.AddSingleton<DysonRemoteUploadStaging>();
        services.AddSingleton<DysonRemoteMediaTokens>();
        services.AddSingleton(sp => new DysonRemoteWorkFiles(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<DysonRemoteMediaTokens>()));
        services.AddSingleton<DysonRemoteSessionFacade>();
        services.AddSingleton<DysonRemoteAccessHost>();
        services.AddHostedService(sp => sp.GetRequiredService<DysonRemoteAccessHost>());
    }

    public bool IsRunning
    {
        get { lock (_state) return _running; }
    }

    /// <summary>"Listening on https://192.168.1.10:47100 · advertised as _dysonharness._tcp", or the error.</summary>
    public string? Status
    {
        get { lock (_state) return _status; }
    }

    public string? LastError
    {
        get { lock (_state) return _lastError; }
    }

    /// <summary>Lowercase hex SHA-256 of the serving certificate while running.</summary>
    public string? Fingerprint
    {
        get { lock (_state) return _fingerprint; }
    }

    public int? Port
    {
        get { lock (_state) return _port; }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Never block app start: sweep + (maybe) listen happen on the thread pool.
        _ = Task.Run(async () =>
        {
            await _access.ExpireStaleAsync().ConfigureAwait(false);
            var settings = await ReadSettingsAsync().ConfigureAwait(false);
            if (settings.IsSuccess && settings.Value.Enabled)
                await ApplyAsync().ConfigureAwait(false);
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopped = true;
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _mdns.Dispose();

    /// <summary>Stops the running app + advertiser, then starts again with the current settings when enabled.</summary>
    public async Task<VoidResult<string>> ApplyAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopped)
                return VoidResult<string>.AsError("The app is shutting down.");
            await StopLockedAsync().ConfigureAwait(false);
            var settings = await ReadSettingsAsync().ConfigureAwait(false);
            if (settings.IsError)
                return Fail(settings.Error);
            lock (_state)
            {
                _lastError = null;
                _status = settings.Value.Enabled ? null : "Remote access is off.";
            }

            return settings.Value.Enabled
                ? await StartLockedAsync(settings.Value).ConfigureAwait(false)
                : VoidResult<string>.Success;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Revokes every device (they pinned the old certificate), deletes the certificate and restarts.</summary>
    public async Task<VoidResult<string>> RegenerateCertificateAsync()
    {
        var revoked = await _access.RevokeAllAsync().ConfigureAwait(false);
        if (revoked.IsError)
            return Fail(revoked.Error);
        var deleted = DysonRemoteCertificate.Delete(DysonRemoteCertificate.GetDirectory(DysonBuildInfo.Current));
        if (deleted.IsError)
            return Fail(deleted.Error);
        return await ApplyAsync().ConfigureAwait(false);
    }

    private async Task<VoidResult<string>> StartLockedAsync(DysonRemoteSettings settings)
    {
        var installId = settings.InstallId;
        if (string.IsNullOrWhiteSpace(installId))
        {
            installId = Guid.NewGuid().ToString("D");
            await using var scope = _main.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var saved = await scope.ServiceProvider.GetRequiredService<IDysonSubjectSettingsRepository>()
                .SetSettingAsync(DysonAppSettingKeys.RemoteInstallId, installId).ConfigureAwait(false);
            if (saved.IsError)
                return Fail(saved.Error);
        }

        var cert = DysonRemoteCertificate.LoadOrCreate(
            DysonRemoteCertificate.GetDirectory(DysonBuildInfo.Current),
            DysonPluginVariableProtector.ForMode(DysonBuildInfo.Current),
            "Dyson " + installId);
        if (cert.IsError)
            return Fail(cert.Error);

        var built = await BuildAppAsync(
            new DysonRemoteHostConfig(settings.Port, settings.DisplayName, installId), cert.Value, _main).ConfigureAwait(false);
        if (built.IsError)
        {
            cert.Value.Dispose();
            return Fail(built.Error);
        }

        var fingerprint = DysonRemoteCertificate.Fingerprint(cert.Value);
        var advertised = StartAdvertiser(installId, settings, fingerprint);
        var host = FirstPrivateIPv4() ?? Environment.MachineName;
        lock (_state)
        {
            _app = built.Value;
            _cert = cert.Value;
            _running = true;
            _fingerprint = fingerprint;
            _port = settings.Port;
            _lastError = null;
            _status = $"Listening on https://{host}:{settings.Port} · {advertised}";
        }

        return VoidResult<string>.Success;
    }

    // An advertiser failure never fails the server: phones can still connect by manual address.
    private string StartAdvertiser(string installId, DysonRemoteSettings settings, string fingerprint)
    {
        var txt = DysonRemoteTxtRecord.Build(installId, settings.DisplayName, DysonAppVersionInfo.Local.Version, fingerprint);
        if (txt.IsError)
            return "mDNS: " + txt.Error;
        var started = _mdns.Start(settings.DisplayName, settings.Port, txt.Value);
        if (started.IsError)
            return "mDNS failed: " + started.Error;
        return _mdns.IsAdvertising ? $"advertised as {DysonRemoteTxtRecord.ServiceType}" : "mDNS: " + _mdns.Status;
    }

    private async Task StopLockedAsync()
    {
        _mdns.Stop();
        WebApplication? app;
        X509Certificate2? cert;
        lock (_state)
        {
            app = _app;
            cert = _cert;
            _app = null;
            _cert = null;
            _running = false;
            _status = null;
            _fingerprint = null;
            _port = null;
        }

        if (app is not null)
        {
            try
            {
                // Bounded: open hub WebSockets would otherwise hold Save for the host shutdown timeout.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await app.StopAsync(timeout.Token).ConfigureAwait(false);
                await app.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // Shutdown is best effort: the listener is gone either way.
            }
        }

        cert?.Dispose();
    }

    private VoidResult<string> Fail(string error)
    {
        lock (_state)
        {
            _lastError = error;
            _status = error;
        }

        return VoidResult<string>.AsError(error);
    }

    private sealed record DysonRemoteSettings(bool Enabled, int Port, string DisplayName, string? InstallId);

    private async Task<Result<DysonRemoteSettings, string>> ReadSettingsAsync()
    {
        await using var scope = _main.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IDysonSubjectSettingsRepository>();
        var enabled = await repo.GetSettingAsync(DysonAppSettingKeys.RemoteAccessEnabled).ConfigureAwait(false);
        var port = await repo.GetSettingAsync(DysonAppSettingKeys.RemoteAccessPort).ConfigureAwait(false);
        var name = await repo.GetSettingAsync(DysonAppSettingKeys.RemoteAccessDisplayName).ConfigureAwait(false);
        var install = await repo.GetSettingAsync(DysonAppSettingKeys.RemoteInstallId).ConfigureAwait(false);
        foreach (var read in new[] { enabled, port, name, install })
        {
            if (read.IsError)
                return Result<DysonRemoteSettings, string>.AsError(read.Error);
        }

        var parsedPort = int.TryParse(port.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535
            ? p
            : DefaultPort;
        return Result<DysonRemoteSettings, string>.AsValue(new DysonRemoteSettings(
            string.Equals(enabled.Value, "true", StringComparison.OrdinalIgnoreCase),
            parsedPort,
            string.IsNullOrWhiteSpace(name.Value) ? Environment.MachineName : name.Value.Trim(),
            install.Value));
    }

    /// <summary>
    /// Builds and starts the remote app. Also the test seam: tests pass <see cref="DysonRemoteHostConfig.LoopbackOnly"/>
    /// and a provider holding <see cref="DysonRemoteAccessService"/> (+ optional <see cref="DysonMessageBus"/>).
    /// A port in use is an error result; there is no fallback port (phones remember it).
    /// </summary>
    internal static async Task<Result<WebApplication, string>> BuildAppAsync(
        DysonRemoteHostConfig cfg,
        X509Certificate2 cert,
        IServiceProvider forwardFrom)
    {
        WebApplication? app = null;
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = typeof(DysonRemoteAccessHost).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o =>
            {
                o.AddServerHeader = false;
                o.Limits.MaxRequestBodySize = 64 * 1024;
                if (cfg.LoopbackOnly)
                    o.Listen(IPAddress.Loopback, cfg.Port, l => l.UseHttps(cert));
                else
                    o.ListenAnyIP(cfg.Port, l => l.UseHttps(cert));
            });

            var services = builder.Services;
            // Shared singletons come from the UI app's provider (instances: this app never disposes them).
            services.AddSingleton(forwardFrom.GetRequiredService<DysonRemoteAccessService>());
            if (forwardFrom.GetService<DysonMessageBus>() is { } bus)
                services.AddSingleton(bus);
            // Desktop focus (C46): the UI circuits report into the main provider's instance; the hub pushes its changes.
            if (forwardFrom.GetService<DysonDesktopPresence>() is { } presence)
                services.AddSingleton(presence);
            // Optional so host tests without a session facade still start; the hub needs it on first use.
            var facade = forwardFrom.GetService<DysonRemoteSessionFacade>();
            if (facade is not null)
                services.AddSingleton(facade);
            // The upload controller and the facade must share one staging instance (ids staged by HTTP are claimed by the hub).
            if (forwardFrom.GetService<DysonRemoteUploadStaging>() is { } uploads)
                services.AddSingleton(uploads);
            // Media endpoint (C32): the facade's file reads and token store, or a standalone one (host tests).
            var workFiles = forwardFrom.GetService<DysonRemoteWorkFiles>() ?? facade?.WorkFiles;
            if (workFiles is not null)
                services.AddSingleton(workFiles);
            // JSON hub protocol, default keep-alive (15 s) and client timeout (30 s); nulls omitted like the HTTP API.
            // 20,000-char prompts can exceed the 32 KB default as JSON (non-ASCII/escapes), and SendPromptWithImages
            // carries up to 4 base64 images; over the limit SignalR drops the whole connection instead of returning
            // an error. Only paired, authenticated devices reach the hub. Clients downscale images first (C23).
            // 50 MB leaves headroom for image batches; files go through POST /api/remote/uploads instead.
            services.AddSignalR(o => o.MaximumReceiveMessageSize = HubMaxReceiveMessageBytes)
                .AddJsonProtocol(o => o.PayloadSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
            services.AddSingleton(sp => new DysonRemoteConnections(sp.GetService<DysonMessageBus>(), sp.GetService<DysonDesktopPresence>()));
            services.AddSingleton(new DysonRemoteServerInfo(
                cfg.InstallId,
                cfg.DisplayName,
                DysonAppVersionInfo.Local.Version,
                DysonRemoteTxtRecord.ApiVersion,
                DysonRemoteCertificate.Fingerprint(cert)));
            // Only with a facade (host tests start without one); the hub then answers "unavailable" on first use.
            if (facade is not null)
            {
                services.AddSingleton(sp => new DysonRemoteDispatcher(
                    facade,
                    sp.GetRequiredService<DysonRemoteConnections>(),
                    new ServerInfo(
                        cfg.InstallId,
                        cfg.DisplayName,
                        DysonAppVersionInfo.Local.Version,
                        DysonRemoteTxtRecord.ApiVersion)));
            }

            services.AddSingleton<DysonFailedBearerLimiter>();

            services.AddControllers()
                .ConfigureApplicationPartManager(m => DysonControllerNamespaceFilter.Apply(m, "Harness.UI.Remote.Controllers"))
                .AddJsonOptions(o => o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
            services.AddAuthentication(DysonDeviceAuthHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, DysonDeviceAuthHandler>(DysonDeviceAuthHandler.SchemeName, null);
            services.AddAuthorization();
            services.AddRateLimiter(ConfigureRateLimiter);

            app = builder.Build();
            // Authentication first: the upload policy partitions by the authenticated deviceId claim.
            app.UseAuthentication();
            app.UseRateLimiter();
            app.UseAuthorization();
            app.MapControllers();
            // [Authorize] on the hub => negotiate and the upgrade both get the DysonDeviceAuthHandler 401 challenge.
            app.MapHub<DysonRemoteHub>("/hubs/remote", o => o.Transports = HttpTransportType.WebSockets);
            // Resolve now so the revocation subscription exists before the first connection (and fails the start, not a request).
            app.Services.GetRequiredService<DysonRemoteConnections>();
            await app.StartAsync().ConfigureAwait(false);
            return Result<WebApplication, string>.AsValue(app);
        }
        catch (Exception ex)
        {
            // Kestrel surfaces "port in use" (and cert/bind failures) as exceptions from StartAsync: boundary -> Result.
            if (app is not null)
                await app.DisposeAsync().ConfigureAwait(false);
            return Result<WebApplication, string>.AsError(
                $"Remote access could not listen on port {cfg.Port}: {ex.Message}", ex);
        }
    }

    private static void ConfigureRateLimiter(Microsoft.AspNetCore.RateLimiting.RateLimiterOptions o)
    {
        o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        o.OnRejected = async (ctx, ct) =>
        {
            var retry = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? (int)Math.Ceiling(after.TotalSeconds) : 1;
            var response = ctx.HttpContext.Response;
            response.StatusCode = StatusCodes.Status429TooManyRequests;
            response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
            await response.WriteAsJsonAsync(
                new { type = "about:blank", title = "rate_limited", status = 429, detail = "Too many requests." },
                (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json", ct).ConfigureAwait(false);
        };

        // POST auth requests: 5 per minute per remote IP.
        o.AddPolicy(CreatePolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
            RemoteIp(ctx),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        // Polls: 1 per second per ticket (partition = ip + ticket).
        o.AddPolicy(PollPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
            RemoteIp(ctx) + "|" + ctx.Request.RouteValues["ticketId"],
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 1, Window = TimeSpan.FromSeconds(1), QueueLimit = 0 }));
        // ponytail: simple fixed window, 30 uploads/min per device (remote IP when unauthenticated); upgrade to a token bucket if bursts of shares matter.
        o.AddPolicy(UploadPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
            DysonDeviceAuthHandler.ReadCaller(ctx.User) is { IsSuccess: true } caller
                ? caller.Value.DeviceId.ToString("D")
                : RemoteIp(ctx),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        // Failed bearer auth (10/min per IP) lives in DysonFailedBearerLimiter, because it counts auth outcomes.
    }

    internal static string RemoteIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress is { } ip
        ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString()
        : "unknown";

    internal static string? FirstPrivateIPv4()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(unicast.Address))
                        return unicast.Address.ToString();
                }
            }
        }
        catch (NetworkInformationException)
        {
            // No usable interface info: the status line falls back to the machine name.
        }

        return null;
    }

    private static bool IsPrivate(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}
