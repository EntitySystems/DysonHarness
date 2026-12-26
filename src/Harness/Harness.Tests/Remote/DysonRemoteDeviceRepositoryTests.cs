using DysonHarness;

namespace Harness.Tests;

public class DysonRemoteDeviceRepositoryTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static DysonRemotePairingRequestEntity Request(string hash) => new()
    {
        Id = Guid.NewGuid(),
        TicketHash = hash,
        DeviceName = "Pixel",
        Platform = "android",
        AppVersion = "1.0",
        PairingCode = "123456",
        RemoteAddress = "10.0.0.2",
        Status = DysonRemotePairingStatus.Pending,
        CreatedUtc = Now,
        ExpiresUtc = Now.AddMinutes(5),
    };

    private static DysonRemoteDeviceEntity Device(string tokenId) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Pixel",
        Platform = "android",
        AppVersion = "1.0",
        TokenId = tokenId,
        SecretHash = new string('a', 64),
        CreatedUtc = Now,
    };

    [Fact]
    public async Task Round_trip_request_collect_device_revoke()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemoteDevices(accessor);

        var request = Request(new string('1', 64));
        Assert.True((await repo.AddPairingRequestAsync(request)).IsSuccess);
        var loaded = (await repo.GetPairingRequestByTicketHashAsync(request.TicketHash)).Value!;
        Assert.Equal(DysonSubjects.Local, loaded.SubjectId);
        Assert.Equal(DateTimeKind.Utc, loaded.ExpiresUtc.Kind);
        Assert.Equal(DysonRemotePairingStatus.Pending, loaded.Status);

        Assert.True((await repo.TryTransitionPairingRequestAsync(
            request.Id, DysonRemotePairingStatus.Pending, DysonRemotePairingStatus.Accepted, Now)).Value);
        Assert.False((await repo.TryTransitionPairingRequestAsync(
            request.Id, DysonRemotePairingStatus.Pending, DysonRemotePairingStatus.Denied, Now)).Value);

        var device = Device("tok-0000000000000000000");
        Assert.True((await repo.TryCollectPairingRequestAsync(request.Id, device)).Value);
        Assert.False((await repo.TryCollectPairingRequestAsync(request.Id, Device("tok-1111111111111111111"))).Value);

        var collected = (await repo.GetPairingRequestAsync(request.Id)).Value!;
        Assert.Equal(DysonRemotePairingStatus.Collected, collected.Status);
        Assert.Equal(device.Id, collected.DeviceId);
        Assert.Equal(device.Id, (await repo.GetDeviceByTokenIdAsync(device.TokenId)).Value!.Id);

        Assert.True((await repo.RevokeDeviceAsync(device.Id, Now)).Value);
        Assert.False((await repo.RevokeDeviceAsync(device.Id, Now)).Value);
        Assert.Empty((await repo.ListDevicesAsync(includeRevoked: false)).Value);
        Assert.Single((await repo.ListDevicesAsync(includeRevoked: true)).Value);
        Assert.True((await repo.DeleteDeviceAsync(device.Id)).Value);
        Assert.Null((await repo.GetPairingRequestAsync(request.Id)).Value!.DeviceId);
    }

    [Fact]
    public async Task Unique_token_id_and_ticket_hash()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemoteDevices(accessor);

        Assert.True((await repo.AddPairingRequestAsync(Request(new string('2', 64)))).IsSuccess);
        Assert.True((await repo.AddPairingRequestAsync(Request(new string('2', 64)))).IsError);

        var a = Request(new string('3', 64));
        var b = Request(new string('4', 64));
        await repo.AddPairingRequestAsync(a);
        await repo.AddPairingRequestAsync(b);
        await repo.TryTransitionPairingRequestAsync(a.Id, DysonRemotePairingStatus.Pending, DysonRemotePairingStatus.Accepted, Now);
        await repo.TryTransitionPairingRequestAsync(b.Id, DysonRemotePairingStatus.Pending, DysonRemotePairingStatus.Accepted, Now);
        Assert.True((await repo.TryCollectPairingRequestAsync(a.Id, Device("same-token-id-000000000"))).IsSuccess);
        Assert.True((await repo.TryCollectPairingRequestAsync(b.Id, Device("same-token-id-000000000"))).IsError);
    }

    [Fact]
    public async Task Subject_filter_hides_other_subjects_rows()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var subject = DysonTempDb.Subject("alice");
        var alice = DysonTempDb.RemoteDevices(accessor, subject);
        var local = DysonTempDb.RemoteDevices(accessor);

        var request = Request(new string('5', 64));
        await alice.AddPairingRequestAsync(request);

        Assert.Null((await local.GetPairingRequestByTicketHashAsync(request.TicketHash)).Value);
        Assert.Empty((await local.ListPendingPairingRequestsAsync()).Value);
        Assert.False((await local.TryTransitionPairingRequestAsync(
            request.Id, DysonRemotePairingStatus.Pending, DysonRemotePairingStatus.Accepted, Now)).Value);
        Assert.Single((await alice.ListPendingPairingRequestsAsync()).Value);

        Assert.Equal(1, (await alice.ExpireStalePairingRequestsAsync(Now.AddMinutes(5))).Value);
        Assert.Equal(DysonRemotePairingStatus.Expired, (await alice.GetPairingRequestAsync(request.Id)).Value!.Status);
    }
}
