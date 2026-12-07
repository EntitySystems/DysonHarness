using DysonHarness;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>Mutable clock for expiry tests.</summary>
internal sealed class DysonManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Service over a fresh in-memory DB. Dispose closes the connection.</summary>
internal sealed class DysonRemoteServiceFixture : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly ServiceProvider _provider;

    public DysonRemoteServiceFixture()
    {
        Accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
        var services = new ServiceCollection();
        var accessor = Accessor;
        services.AddScoped<IDysonRemoteDeviceRepository>(_ => DysonTempDb.RemoteDevices(accessor));
        // The session facade resolves these per call (hub tests).
        services.AddScoped<IDysonWorkDirectoryRepository>(_ => DysonTempDb.WorkDirectories(accessor));
        services.AddScoped<IDysonSessionRepository>(_ => DysonTempDb.Sessions(accessor));
        services.AddScoped<IDysonPlanRepository>(_ => DysonTempDb.Plans(accessor));
        services.AddScoped<IDysonMetaScratchFileRepository>(_ => DysonTempDb.ScratchFiles(accessor));
        _provider = services.BuildServiceProvider();
        Bus = new DysonMessageBus();
        Clock = new DysonManualClock(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        Service = new DysonRemoteAccessService(_provider.GetRequiredService<IServiceScopeFactory>(), Bus, Clock);
    }

    public DysonDbAccessor Accessor { get; }
    public DysonMessageBus Bus { get; }
    public DysonManualClock Clock { get; }
    public DysonRemoteAccessService Service { get; }
    public IServiceProvider Services => _provider;

    public async Task<(string Ticket, Guid RequestId)> CreateAsync(string name = "Pixel")
    {
        var created = await Service.CreateRequestAsync(name, "android", "1.0", "127.0.0.1");
        Assert.True(created.IsSuccess, created.Error);
        var pending = await Service.ListPendingRequestsAsync();
        return (created.Value.TicketId, pending.Value.Single(r => r.DeviceName == name).Id);
    }

    public async Task<(string Token, Guid DeviceId)> PairAsync(string name = "Pixel")
    {
        var (ticket, id) = await CreateAsync(name);
        Assert.True((await Service.DecideAsync(id, allow: true)).IsSuccess);
        var poll = await Service.PollAsync(ticket);
        Assert.Equal("accepted", poll.Value.Status);
        return (poll.Value.Token!, poll.Value.DeviceId!.Value);
    }

    public void Dispose()
    {
        _provider.Dispose();
        Bus.Dispose();
        _connection.Dispose();
    }
}

public class DysonRemoteAccessServiceTests
{
    [Fact]
    public async Task CreateRequest_returns_43_char_ticket_and_stores_only_hash()
    {
        using var f = new DysonRemoteServiceFixture();
        var created = await f.Service.CreateRequestAsync("Pixel 9", "android", "1.0", "10.0.0.2");

        Assert.True(created.IsSuccess);
        Assert.Equal(43, created.Value.TicketId.Length);
        Assert.Matches("^[0-9]{6}$", created.Value.PairingCode);
        Assert.Equal(2000, created.Value.PollAfterMs);
        Assert.Equal(300000, created.Value.ExpiresInMs);
        var row = (await f.Service.ListPendingRequestsAsync()).Value.Single();
        Assert.Equal(DysonRemoteToken.HexSha256(Convert.FromBase64String(ToBase64(created.Value.TicketId))), row.TicketHash);
        Assert.DoesNotContain(created.Value.TicketId, row.TicketHash);
        Assert.Equal("10.0.0.2", row.RemoteAddress);
    }

    [Fact]
    public async Task Poll_unknown_ticket_is_not_found()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, _) = DysonRemoteToken.NewTicket();
        Assert.Equal(DysonRemoteErrors.NotFound, (await f.Service.PollAsync(ticket)).Error);
        Assert.Equal(DysonRemoteErrors.NotFound, (await f.Service.PollAsync("garbage")).Error);
    }

    [Fact]
    public async Task Poll_pending_returns_retry_2000()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, _) = await f.CreateAsync();
        var poll = await f.Service.PollAsync(ticket);
        Assert.Equal("pending", poll.Value.Status);
        Assert.Equal(2000, poll.Value.RetryAfterMs);
        Assert.Null(poll.Value.Token);
    }

    [Fact]
    public async Task Deny_then_poll_returns_denied()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, id) = await f.CreateAsync();
        Assert.True((await f.Service.DecideAsync(id, allow: false)).IsSuccess);
        Assert.Equal("denied", (await f.Service.PollAsync(ticket)).Value.Status);
    }

    [Fact]
    public async Task Accept_then_first_poll_returns_token_second_poll_not_found()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, id) = await f.CreateAsync();
        Assert.True((await f.Service.DecideAsync(id, allow: true)).IsSuccess);

        var first = await f.Service.PollAsync(ticket);
        Assert.Equal("accepted", first.Value.Status);
        Assert.StartsWith("dyson1.", first.Value.Token);
        Assert.NotNull(first.Value.DeviceId);
        Assert.Equal(DysonRemoteErrors.NotFound, (await f.Service.PollAsync(ticket)).Error);

        var devices = (await f.Service.ListDevicesAsync(includeRevoked: false)).Value;
        Assert.Equal(first.Value.DeviceId, Assert.Single(devices).Id);
    }

    [Fact]
    public async Task Pending_past_expiry_returns_expired()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, _) = await f.CreateAsync();
        f.Clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal("expired", (await f.Service.PollAsync(ticket)).Value.Status);
    }

    [Fact]
    public async Task Accepted_not_collected_within_5_min_expires_and_mints_nothing()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, id) = await f.CreateAsync();
        f.Clock.Now += TimeSpan.FromMinutes(4);
        Assert.True((await f.Service.DecideAsync(id, allow: true)).IsSuccess);
        f.Clock.Now += TimeSpan.FromMinutes(5);

        Assert.Equal("expired", (await f.Service.PollAsync(ticket)).Value.Status);
        Assert.Empty((await f.Service.ListDevicesAsync(includeRevoked: true)).Value);
    }

    [Fact]
    public async Task Fourth_pending_request_is_rejected()
    {
        using var f = new DysonRemoteServiceFixture();
        for (var i = 0; i < 3; i++)
            await f.CreateAsync("Phone " + i);
        var fourth = await f.Service.CreateRequestAsync("Phone 4", "ios", "1.0", "x");
        Assert.Equal(DysonRemoteErrors.TooManyPending, fourth.Error);
    }

    [Fact]
    public async Task Decide_twice_second_is_error()
    {
        using var f = new DysonRemoteServiceFixture();
        var (_, id) = await f.CreateAsync();
        Assert.True((await f.Service.DecideAsync(id, allow: true)).IsSuccess);
        Assert.True((await f.Service.DecideAsync(id, allow: false)).IsError);
    }

    [Fact]
    public async Task Validate_token_ok_wrong_secret_fails_revoked_fails()
    {
        using var f = new DysonRemoteServiceFixture();
        var (token, deviceId) = await f.PairAsync();

        var ok = await f.Service.ValidateTokenAsync(token);
        Assert.Equal(deviceId, ok.Value.DeviceId);

        var tokenId = token.Split('.')[1];
        var (otherSecret, _) = DysonRemoteToken.NewTicket(); // 32 random bytes, base64url: same shape as a secret
        Assert.Equal(DysonRemoteErrors.InvalidToken, (await f.Service.ValidateTokenAsync($"dyson1.{tokenId}.{otherSecret}")).Error);

        Assert.True((await f.Service.RevokeAsync(deviceId)).IsSuccess);
        Assert.Equal(DysonRemoteErrors.Revoked, (await f.Service.ValidateTokenAsync(token)).Error);
    }

    [Fact]
    public void Token_parse_rejects_malformed()
    {
        var minted = DysonRemoteToken.Mint();
        Assert.True(DysonRemoteToken.Parse(minted.Token).IsSuccess);
        Assert.Equal(22, minted.TokenId.Length);
        Assert.True(DysonRemoteToken.Parse(null).IsError);
        Assert.True(DysonRemoteToken.Parse("").IsError);
        Assert.True(DysonRemoteToken.Parse(minted.Token.Replace("dyson1.", "dyson2.")).IsError);
        Assert.True(DysonRemoteToken.Parse(minted.Token + "A").IsError);
        Assert.True(DysonRemoteToken.Parse(minted.Token[..^1]).IsError);
        Assert.True(DysonRemoteToken.Parse("dyson1." + minted.TokenId).IsError);
        Assert.True(DysonRemoteToken.Parse(minted.Token.Replace('.', '+')).IsError);
    }

    [Theory]
    [InlineData("Bad\u0007Name")]
    [InlineData("Evil\u202Eenohp")]
    [InlineData("Iso\u2067late")]
    [InlineData("")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task DeviceName_with_control_or_bidi_chars_rejected(string name)
    {
        using var f = new DysonRemoteServiceFixture();
        var created = await f.Service.CreateRequestAsync(name, "android", "1.0", "x");
        Assert.True(created.IsError);
        Assert.True((await f.Service.CreateRequestAsync("ok", "windows", "1.0", "x")).IsError);
    }

    [Fact]
    public async Task Revoke_publishes_changed_event()
    {
        using var f = new DysonRemoteServiceFixture();
        var (_, deviceId) = await f.PairAsync();
        var events = new List<DysonRemoteAccessChangedEvent>();
        using var sub = f.Bus.Subscribe<DysonRemoteAccessChangedEvent>(
            DysonBusScopes.Subject(DysonSubjects.Local), events.Add).Value;

        Assert.True((await f.Service.RevokeAsync(deviceId)).IsSuccess);

        var evt = Assert.Single(events);
        Assert.Equal([deviceId], evt.RevokedDeviceIds);
    }

    [Fact]
    public async Task Cancel_pending_ticket_then_poll_not_found_and_event_published()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, _) = await f.CreateAsync();
        var events = 0;
        using var sub = f.Bus.Subscribe<DysonRemoteAccessChangedEvent>(
            DysonBusScopes.Subject(DysonSubjects.Local), _ => events++).Value;

        Assert.True((await f.Service.CancelAsync(ticket)).IsSuccess);

        Assert.Equal(1, events);
        Assert.Equal(DysonRemoteErrors.NotFound, (await f.Service.PollAsync(ticket)).Error);
        Assert.Empty((await f.Service.ListPendingRequestsAsync()).Value);
    }

    [Fact]
    public async Task Cancel_terminal_ticket_is_not_found()
    {
        using var f = new DysonRemoteServiceFixture();
        var (ticket, id) = await f.CreateAsync();
        Assert.True((await f.Service.DecideAsync(id, allow: false)).IsSuccess);
        Assert.Equal(DysonRemoteErrors.NotFound, (await f.Service.CancelAsync(ticket)).Error);
        Assert.Equal(DysonRemoteErrors.NotFound, (await f.Service.CancelAsync(DysonRemoteToken.NewTicket().Ticket)).Error);
    }

    private static string ToBase64(string base64Url)
    {
        var s = base64Url.Replace('-', '+').Replace('_', '/');
        return s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
    }
}
