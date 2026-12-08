using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;

namespace DysonHarness;

/// <summary>Error codes the remote controllers map to HTTP statuses. Any other error string is a 400.</summary>
public static class DysonRemoteErrors
{
    public const string NotFound = "not_found";
    public const string TooManyPending = "too_many_pending";
    public const string InvalidToken = "invalid_token";
    public const string Revoked = "revoked";
}

/// <summary>Response of <see cref="DysonRemoteAccessService.CreateRequestAsync"/> (contract <c>201</c> body).</summary>
public sealed record DysonRemotePairingTicket(string TicketId, string PairingCode, int PollAfterMs, int ExpiresInMs);

/// <summary>Response of a poll (contract <c>200</c> body). <c>Status</c> is pending / denied / expired / accepted.</summary>
public sealed record DysonRemotePollResult(string Status, int? RetryAfterMs = null, string? Token = null, Guid? DeviceId = null);

/// <summary>A paired device that presented a valid bearer token.</summary>
public sealed record DysonRemoteDeviceIdentity(Guid DeviceId, string Name, string Platform, DateTime CreatedUtc);

/// <summary>
/// Remote Device Access domain logic (Local subject only): pairing tickets, the poll state machine, Allow/Deny,
/// one-shot token delivery, token validation, revoke. Publishes <see cref="DysonRemoteAccessChangedEvent"/> on
/// <c>DysonBusScopes.Subject("local")</c> after every change. Never logs tickets, tokens or secrets.
/// </summary>
public sealed class DysonRemoteAccessService
{
    public const int PollAfterMs = 2000;
    public const int MaxPendingRequests = 3;
    public static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LastSeenInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly DysonMessageBus? _bus;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _createGate = new(1, 1);

    public DysonRemoteAccessService(IServiceScopeFactory scopes, DysonMessageBus? bus = null, TimeProvider? time = null)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _bus = bus;
        _time = time ?? TimeProvider.System;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<Result<DysonRemotePairingTicket, string>> CreateRequestAsync(
        string? deviceName,
        string? platform,
        string? appVersion,
        string remoteAddress,
        CancellationToken cancellationToken = default)
    {
        var input = ValidateRequest(deviceName, platform, appVersion);
        if (input.IsError)
            return Result<DysonRemotePairingTicket, string>.AsError(input.Error);

        // Serialized so two concurrent requests cannot both pass the pending cap.
        await _createGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var repo = Repo(scope);
            var now = Now;
            var swept = await repo.ExpireStalePairingRequestsAsync(now, cancellationToken).ConfigureAwait(false);
            if (swept.IsError)
                return Result<DysonRemotePairingTicket, string>.AsError(swept.Error);
            var pending = await repo.ListPendingPairingRequestsAsync(cancellationToken).ConfigureAwait(false);
            if (pending.IsError)
                return Result<DysonRemotePairingTicket, string>.AsError(pending.Error);
            if (pending.Value.Count >= MaxPendingRequests)
                return Result<DysonRemotePairingTicket, string>.AsError(DysonRemoteErrors.TooManyPending);

            var (ticket, ticketHash) = DysonRemoteToken.NewTicket();
            var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
            var added = await repo.AddPairingRequestAsync(new DysonRemotePairingRequestEntity
            {
                Id = Guid.NewGuid(),
                TicketHash = ticketHash,
                DeviceName = input.Value.Name,
                Platform = input.Value.Platform,
                AppVersion = input.Value.AppVersion,
                PairingCode = code,
                RemoteAddress = remoteAddress ?? "",
                Status = DysonRemotePairingStatus.Pending,
                CreatedUtc = now,
                ExpiresUtc = now + TicketLifetime,
            }, cancellationToken).ConfigureAwait(false);
            if (added.IsError)
                return Result<DysonRemotePairingTicket, string>.AsError(added.Error);

            Publish();
            return Result<DysonRemotePairingTicket, string>.AsValue(new DysonRemotePairingTicket(
                ticket, code, PollAfterMs, (int)TicketLifetime.TotalMilliseconds));
        }
        finally
        {
            _createGate.Release();
        }
    }

    /// <summary>
    /// Poll state machine. <see cref="DysonRemoteErrors.NotFound"/> for unknown, cancelled or already-delivered
    /// tickets. An accepted ticket mints the token on this call and returns it exactly once.
    /// </summary>
    public async Task<Result<DysonRemotePollResult, string>> PollAsync(
        string? ticket,
        CancellationToken cancellationToken = default)
    {
        var hash = DysonRemoteToken.HashTicket(ticket);
        if (hash.IsError)
            return Result<DysonRemotePollResult, string>.AsError(DysonRemoteErrors.NotFound);

        await using var scope = _scopes.CreateAsyncScope();
        var repo = Repo(scope);
        var swept = await repo.ExpireStalePairingRequestsAsync(Now, cancellationToken).ConfigureAwait(false);
        if (swept.IsError)
            return Result<DysonRemotePollResult, string>.AsError(swept.Error);
        if (swept.Value > 0)
            Publish();

        var row = await repo.GetPairingRequestByTicketHashAsync(hash.Value, cancellationToken).ConfigureAwait(false);
        if (row.IsError)
            return Result<DysonRemotePollResult, string>.AsError(row.Error);
        if (row.Value is not { } request)
            return Result<DysonRemotePollResult, string>.AsError(DysonRemoteErrors.NotFound);

        switch (request.Status)
        {
            case DysonRemotePairingStatus.Pending:
                return Result<DysonRemotePollResult, string>.AsValue(new DysonRemotePollResult("pending", PollAfterMs));
            case DysonRemotePairingStatus.Denied:
                return Result<DysonRemotePollResult, string>.AsValue(new DysonRemotePollResult("denied"));
            case DysonRemotePairingStatus.Expired:
                return Result<DysonRemotePollResult, string>.AsValue(new DysonRemotePollResult("expired"));
            case DysonRemotePairingStatus.Accepted:
                break;
            default:
                return Result<DysonRemotePollResult, string>.AsError(DysonRemoteErrors.NotFound);
        }

        var minted = DysonRemoteToken.Mint();
        var device = new DysonRemoteDeviceEntity
        {
            Id = Guid.NewGuid(),
            Name = request.DeviceName,
            Platform = request.Platform,
            AppVersion = request.AppVersion,
            TokenId = minted.TokenId,
            SecretHash = minted.SecretHash,
            CreatedUtc = Now,
        };
        var collected = await repo.TryCollectPairingRequestAsync(request.Id, device, cancellationToken).ConfigureAwait(false);
        if (collected.IsError)
            return Result<DysonRemotePollResult, string>.AsError(collected.Error);
        if (!collected.Value)
            return Result<DysonRemotePollResult, string>.AsError(DysonRemoteErrors.NotFound);

        Publish();
        return Result<DysonRemotePollResult, string>.AsValue(
            new DysonRemotePollResult("accepted", Token: minted.Token, DeviceId: device.Id));
    }

    /// <summary>The phone cancels its own pending request. <see cref="DysonRemoteErrors.NotFound"/> when unknown or terminal.</summary>
    public async Task<VoidResult<string>> CancelAsync(string? ticket, CancellationToken cancellationToken = default)
    {
        var hash = DysonRemoteToken.HashTicket(ticket);
        if (hash.IsError)
            return VoidResult<string>.AsError(DysonRemoteErrors.NotFound);

        await using var scope = _scopes.CreateAsyncScope();
        var repo = Repo(scope);
        var swept = await repo.ExpireStalePairingRequestsAsync(Now, cancellationToken).ConfigureAwait(false);
        if (swept.IsError)
            return VoidResult<string>.AsError(swept.Error);
        var row = await repo.GetPairingRequestByTicketHashAsync(hash.Value, cancellationToken).ConfigureAwait(false);
        if (row.IsError)
            return VoidResult<string>.AsError(row.Error);
        if (row.Value is not { Status: DysonRemotePairingStatus.Pending } request)
            return VoidResult<string>.AsError(DysonRemoteErrors.NotFound);

        var moved = await repo.TryTransitionPairingRequestAsync(
            request.Id, DysonRemotePairingStatus.Pending, DysonRemotePairingStatus.Cancelled, Now,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (moved.IsError)
            return VoidResult<string>.AsError(moved.Error);
        if (!moved.Value)
            return VoidResult<string>.AsError(DysonRemoteErrors.NotFound);

        Publish();
        return VoidResult<string>.Success;
    }

    /// <summary>Desktop Allow/Deny. First answer wins; a second decision is an error.</summary>
    public async Task<VoidResult<string>> DecideAsync(Guid requestId, bool allow, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var repo = Repo(scope);
        var now = Now;
        var swept = await repo.ExpireStalePairingRequestsAsync(now, cancellationToken).ConfigureAwait(false);
        if (swept.IsError)
            return VoidResult<string>.AsError(swept.Error);

        // Accepted restarts the clock: the phone has 5 minutes to collect the token.
        var moved = await repo.TryTransitionPairingRequestAsync(
            requestId,
            DysonRemotePairingStatus.Pending,
            allow ? DysonRemotePairingStatus.Accepted : DysonRemotePairingStatus.Denied,
            now,
            allow ? now + TicketLifetime : null,
            cancellationToken).ConfigureAwait(false);
        if (moved.IsError)
            return VoidResult<string>.AsError(moved.Error);

        Publish();
        return moved.Value
            ? VoidResult<string>.Success
            : VoidResult<string>.AsError("This request was already answered, cancelled or has expired.");
    }

    /// <summary>Pending requests, oldest first (after an expiry sweep).</summary>
    public async Task<Result<IReadOnlyList<DysonRemotePairingRequestEntity>, string>> ListPendingRequestsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var repo = Repo(scope);
        var swept = await repo.ExpireStalePairingRequestsAsync(Now, cancellationToken).ConfigureAwait(false);
        if (swept.IsError)
            return Result<IReadOnlyList<DysonRemotePairingRequestEntity>, string>.AsError(swept.Error);
        return await repo.ListPendingPairingRequestsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Startup sweep: Pending/Accepted rows past expiry become Expired.</summary>
    public async Task<Result<int, string>> ExpireStaleAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await Repo(scope).ExpireStalePairingRequestsAsync(Now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Bearer validation: <see cref="DysonRemoteErrors.InvalidToken"/> (missing, malformed, unknown, wrong secret)
    /// or <see cref="DysonRemoteErrors.Revoked"/>. Writes <c>LastSeenUtc</c> at most once a minute.
    /// </summary>
    public async Task<Result<DysonRemoteDeviceIdentity, string>> ValidateTokenAsync(
        string? token,
        CancellationToken cancellationToken = default)
    {
        var parsed = DysonRemoteToken.Parse(token);
        if (parsed.IsError)
            return Result<DysonRemoteDeviceIdentity, string>.AsError(DysonRemoteErrors.InvalidToken);

        await using var scope = _scopes.CreateAsyncScope();
        var repo = Repo(scope);
        var row = await repo.GetDeviceByTokenIdAsync(parsed.Value.TokenId, cancellationToken).ConfigureAwait(false);
        if (row.IsError)
            return Result<DysonRemoteDeviceIdentity, string>.AsError(row.Error);
        if (row.Value is not { } device || !DysonRemoteToken.VerifySecret(parsed.Value.Secret, device.SecretHash))
            return Result<DysonRemoteDeviceIdentity, string>.AsError(DysonRemoteErrors.InvalidToken);
        if (device.RevokedUtc is not null)
            return Result<DysonRemoteDeviceIdentity, string>.AsError(DysonRemoteErrors.Revoked);

        var now = Now;
        if (device.LastSeenUtc is not { } seen || now - seen >= LastSeenInterval)
            await repo.TouchDeviceAsync(device.Id, now, cancellationToken).ConfigureAwait(false);

        return Result<DysonRemoteDeviceIdentity, string>.AsValue(
            new DysonRemoteDeviceIdentity(device.Id, device.Name, device.Platform, device.CreatedUtc));
    }

    public async Task<Result<IReadOnlyList<DysonRemoteDeviceEntity>, string>> ListDevicesAsync(
        bool includeRevoked,
        CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        return await Repo(scope).ListDevicesAsync(includeRevoked, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes a device (desktop Revoke or the device's own <c>DELETE /api/remote/me</c>).</summary>
    public async Task<VoidResult<string>> RevokeAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var revoked = await Repo(scope).RevokeDeviceAsync(deviceId, Now, cancellationToken).ConfigureAwait(false);
        if (revoked.IsError)
            return VoidResult<string>.AsError(revoked.Error);
        if (!revoked.Value)
            return VoidResult<string>.AsError(DysonRemoteErrors.NotFound);
        Publish([deviceId]);
        return VoidResult<string>.Success;
    }

    /// <summary>Revokes every active device (certificate regenerated: they pinned the old one).</summary>
    public async Task<Result<int, string>> RevokeAllAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var revoked = await Repo(scope).RevokeAllDevicesAsync(Now, cancellationToken).ConfigureAwait(false);
        if (revoked.IsError)
            return Result<int, string>.AsError(revoked.Error);
        Publish(revoked.Value);
        return Result<int, string>.AsValue(revoked.Value.Count);
    }

    /// <summary>Hard delete of a revoked device row. Active devices must be revoked first.</summary>
    public async Task<VoidResult<string>> RemoveRevokedDeviceAsync(Guid deviceId, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var repo = Repo(scope);
        var row = await repo.GetDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (row.IsError)
            return VoidResult<string>.AsError(row.Error);
        if (row.Value is not { } device)
            return VoidResult<string>.AsError(DysonRemoteErrors.NotFound);
        if (device.RevokedUtc is null)
            return VoidResult<string>.AsError("Revoke the device before removing it.");
        var deleted = await repo.DeleteDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (deleted.IsError)
            return VoidResult<string>.AsError(deleted.Error);
        Publish();
        return VoidResult<string>.Success;
    }

    /// <summary>Contract input rules for <c>POST /api/remote/auth/requests</c>.</summary>
    public static Result<(string Name, string Platform, string AppVersion), string> ValidateRequest(
        string? deviceName,
        string? platform,
        string? appVersion)
    {
        var name = deviceName?.Trim() ?? "";
        if (name.Length is < 1 or > 64)
            return Result<(string, string, string), string>.AsError("deviceName must be 1-64 characters.");
        if (HasUnsafeChars(name))
            return Result<(string, string, string), string>.AsError("deviceName contains control or bidi characters.");
        if (platform is not ("android" or "ios" or "desktop"))
            return Result<(string, string, string), string>.AsError("platform must be \"android\", \"ios\" or \"desktop\".");
        var version = appVersion?.Trim() ?? "";
        if (version.Length > 32 || HasUnsafeChars(version))
            return Result<(string, string, string), string>.AsError("appVersion must be at most 32 printable characters.");
        return Result<(string, string, string), string>.AsValue((name, platform, version));
    }

    private static bool HasUnsafeChars(string text) =>
        text.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069');

    private static IDysonRemoteDeviceRepository Repo(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDysonRemoteDeviceRepository>();

    private void Publish(IReadOnlyList<Guid>? revoked = null) =>
        _bus?.Publish(DysonBusScopes.Subject(DysonSubjects.Local), new DysonRemoteAccessChangedEvent(DysonSubjects.Local, revoked));
}
