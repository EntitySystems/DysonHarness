using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using DysonHarness;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Harness.UI.Remote;

/// <summary>
/// Failed-bearer limiter: 10 failures per minute per remote IP, then 429 until the window ends.
/// ponytail: ceiling = in-memory fixed window per process, entries pruned lazily; upgrade path = the ASP.NET limiter.
/// </summary>
public sealed class DysonFailedBearerLimiter
{
    private const int MaxFailures = 10;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, (DateTime Start, int Count)> _entries = new();

    public bool IsBlocked(string ip) =>
        _entries.TryGetValue(ip, out var e) && DateTime.UtcNow - e.Start < Window && e.Count >= MaxFailures;

    public void RecordFailure(string ip)
    {
        var now = DateTime.UtcNow;
        if (_entries.Count > 1000)
        {
            foreach (var (key, entry) in _entries)
            {
                if (now - entry.Start >= Window)
                    _entries.TryRemove(key, out _);
            }
        }

        _entries.AddOrUpdate(
            ip,
            _ => (now, 1),
            (_, e) => now - e.Start >= Window ? (now, 1) : (e.Start, e.Count + 1));
    }
}

/// <summary>
/// Bearer handler for paired devices. <c>Authorization: Bearer</c> first; <c>access_token</c> query only under
/// <c>/hubs/remote</c> (clients that cannot set upgrade headers). A failed challenge is a readable
/// <c>401 application/problem+json</c> titled <c>invalid_token</c> or <c>revoked</c>. Never logs tokens.
/// </summary>
public sealed class DysonDeviceAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "DysonDevice";
    private const string FailureKey = "dyson.remote.auth.failure";
    private const string RateLimited = "rate_limited";
    private const string Unauthorized = "unauthorized";
    private const string DeviceIdClaim = "deviceId";
    private const string NameClaim = "name";
    private const string PlatformClaim = "platform";
    private const string CreatedUtcClaim = "createdUtc";

    private readonly DysonRemoteAccessService _access;
    private readonly DysonFailedBearerLimiter _limiter;

    public DysonDeviceAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        DysonRemoteAccessService access,
        DysonFailedBearerLimiter limiter)
        : base(options, logger, encoder)
    {
        _access = access;
        _limiter = limiter;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken();
        if (token is null)
            return AuthenticateResult.NoResult();

        var ip = DysonRemoteAccessHost.RemoteIp(Context);
        if (_limiter.IsBlocked(ip))
        {
            Context.Items[FailureKey] = RateLimited;
            return AuthenticateResult.Fail(RateLimited);
        }

        var identity = await _access.ValidateTokenAsync(token, Context.RequestAborted).ConfigureAwait(false);
        if (identity.IsError)
        {
            _limiter.RecordFailure(ip);
            var code = identity.Error == DysonRemoteErrors.Revoked ? DysonRemoteErrors.Revoked : DysonRemoteErrors.InvalidToken;
            Context.Items[FailureKey] = code;
            return AuthenticateResult.Fail(code);
        }

        return AuthenticateResult.Success(new AuthenticationTicket(ToPrincipal(identity.Value), SchemeName));
    }

    /// <summary>The one place a paired device becomes claims; <see cref="ReadCaller"/> is the inverse.</summary>
    internal static ClaimsPrincipal ToPrincipal(DysonRemoteDeviceIdentity device)
    {
        var deviceId = device.DeviceId.ToString("D");
        var claims = new[]
        {
            new Claim(DeviceIdClaim, deviceId),
            new Claim(NameClaim, device.Name),
            new Claim(PlatformClaim, device.Platform),
            new Claim(CreatedUtcClaim, DateTime.SpecifyKind(device.CreatedUtc, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.NameIdentifier, deviceId),
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
    }

    /// <summary>The calling device from an authenticated principal; <c>unauthorized</c> when the device claim is missing or unusable.</summary>
    public static Result<DysonRemoteDeviceIdentity, string> ReadCaller(ClaimsPrincipal? user)
    {
        if (!Guid.TryParse(user?.FindFirst(DeviceIdClaim)?.Value, out var deviceId))
            return Result<DysonRemoteDeviceIdentity, string>.AsError(Unauthorized);
        var created = DateTime.TryParse(
            user?.FindFirst(CreatedUtcClaim)?.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var c)
            ? c
            : default;
        return Result<DysonRemoteDeviceIdentity, string>.AsValue(new DysonRemoteDeviceIdentity(
            deviceId,
            user?.FindFirst(NameClaim)?.Value ?? "",
            user?.FindFirst(PlatformClaim)?.Value ?? "",
            DateTime.SpecifyKind(created, DateTimeKind.Utc)));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var code = Context.Items[FailureKey] as string ?? DysonRemoteErrors.InvalidToken;
        var limited = code == RateLimited;
        var status = limited ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
        Response.StatusCode = status;
        if (limited)
            Response.Headers.RetryAfter = "60";
        else
            Response.Headers.WWWAuthenticate = "Bearer";
        await Response.WriteAsJsonAsync(
            new
            {
                type = "about:blank",
                title = code,
                status,
                detail = limited ? "Too many failed attempts." : "A valid device token is required.",
            },
            (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json", Context.RequestAborted).ConfigureAwait(false);
    }

    private string? ReadToken()
    {
        var header = Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var bearer = header["Bearer ".Length..].Trim();
            return bearer.Length > 0 ? bearer : null;
        }

        if (Request.Path.StartsWithSegments("/hubs/remote", StringComparison.OrdinalIgnoreCase))
        {
            var query = Request.Query["access_token"].ToString();
            return query.Length > 0 ? query : null;
        }

        return null;
    }
}
