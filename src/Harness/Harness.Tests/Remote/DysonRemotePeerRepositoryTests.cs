using DysonHarness;
using Microsoft.Data.Sqlite;

namespace Harness.Tests;

/// <summary>Plan 468 slice 2C: the <c>remote_peers</c> store, its token sealer, and the C39 platform rule.</summary>
public class DysonRemotePeerRepositoryTests
{
    private static DysonRemotePeer NewPeer(string name = "Studio PC") => new()
    {
        PeerId = Guid.NewGuid(),
        Name = name,
        LastHost = "192.168.1.20",
        Port = 5443,
        Fingerprint = new string('a', 64),
        CreatedUtc = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public async Task Upsert_list_get_round_trip_keeps_utc_kind()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemotePeers(accessor);
        var peer = NewPeer();
        peer.DeviceId = Guid.NewGuid();

        Assert.True((await repo.UpsertAsync(peer)).IsSuccess);
        Assert.True((await repo.MarkConnectedAsync(peer.PeerId, new DateTime(2026, 12, 8, 11, 0, 0, DateTimeKind.Utc), true)).IsSuccess);

        var got = (await repo.GetAsync(peer.PeerId)).Value!;
        Assert.Equal("Studio PC", got.Name);
        Assert.Equal(5443, got.Port);
        Assert.Equal(peer.DeviceId, got.DeviceId);
        Assert.Equal(DateTimeKind.Utc, got.CreatedUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, got.LastConnectedUtc!.Value.Kind);
        Assert.True(got.AutoReconnect);
        Assert.Null(got.TokenEnvelope);

        var listed = await repo.ListAsync();
        Assert.Equal(peer.PeerId, Assert.Single(listed.Value).PeerId);
        Assert.Null((await repo.GetAsync(Guid.NewGuid())).Value);
    }

    [Fact]
    public async Task Upsert_updates_identity_but_keeps_token_and_state()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemotePeers(accessor);
        var peer = NewPeer();
        await repo.UpsertAsync(peer);
        await repo.SetTokenAsync(peer.PeerId, [1, 2, 3]);
        await repo.MarkConnectedAsync(peer.PeerId, DateTime.UtcNow, true);

        var changed = NewPeer("Renamed");
        changed.PeerId = peer.PeerId;
        changed.LastHost = "10.0.0.5";
        changed.CreatedUtc = DateTime.UtcNow.AddDays(1);
        await repo.UpsertAsync(changed);

        var got = (await repo.GetAsync(peer.PeerId)).Value!;
        Assert.Equal("Renamed", got.Name);
        Assert.Equal("10.0.0.5", got.LastHost);
        Assert.Equal([1, 2, 3], got.TokenEnvelope);
        Assert.True(got.AutoReconnect);
        Assert.NotNull(got.LastConnectedUtc);
        Assert.Equal(peer.CreatedUtc, got.CreatedUtc);
    }

    [Fact]
    public async Task ClearToken_wipes_token_and_auto_reconnect_and_unknown_peers_error()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemotePeers(accessor);
        var peer = NewPeer();
        await repo.UpsertAsync(peer);
        await repo.SetTokenAsync(peer.PeerId, [9, 9]);
        await repo.MarkConnectedAsync(peer.PeerId, DateTime.UtcNow, true);

        Assert.True((await repo.ClearTokenAsync(peer.PeerId)).IsSuccess);
        var got = (await repo.GetAsync(peer.PeerId)).Value!;
        Assert.Null(got.TokenEnvelope);
        Assert.False(got.AutoReconnect);

        var unknown = Guid.NewGuid();
        Assert.Equal("unknown_peer", (await repo.SetTokenAsync(unknown, [1])).Error);
        Assert.Equal("unknown_peer", (await repo.ClearTokenAsync(unknown)).Error);
        Assert.Equal("unknown_peer", (await repo.MarkConnectedAsync(unknown, DateTime.UtcNow, false)).Error);
    }

    [Fact]
    public async Task Delete_removes_the_row()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemotePeers(accessor);
        var peer = NewPeer();
        await repo.UpsertAsync(peer);

        Assert.True((await repo.DeleteAsync(peer.PeerId)).Value);
        Assert.False((await repo.DeleteAsync(peer.PeerId)).Value);
        Assert.Empty((await repo.ListAsync()).Value);
    }

    [Fact]
    public async Task Sealed_token_round_trips_and_plaintext_is_in_no_column()
    {
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var repo = DysonTempDb.RemotePeers(accessor);
        var (dir, protector) = DysonRemoteCertificateTests.TempStore();
        try
        {
            var sealer = new DysonRemotePeerTokenSealer(protector);
            var peer = NewPeer();
            await repo.UpsertAsync(peer);
            const string token = "tok-PLAINTEXT-0123456789abcdef";

            var sealedToken = sealer.Seal(peer.PeerId, token);
            Assert.True(sealedToken.IsSuccess);
            Assert.True((await repo.SetTokenAsync(peer.PeerId, sealedToken.Value)).IsSuccess);

            var stored = (await repo.GetAsync(peer.PeerId)).Value!;
            Assert.Equal(token, sealer.Open(peer.PeerId, stored.TokenEnvelope).Value);

            // Every column of the row, as raw bytes, must not contain the plaintext.
            var needle = System.Text.Encoding.UTF8.GetBytes(token);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT * FROM remote_peers";
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            for (var i = 0; i < reader.FieldCount; i++)
            {
                if (reader.IsDBNull(i))
                    continue;
                var bytes = reader.GetValue(i) switch
                {
                    byte[] b => b,
                    var v => System.Text.Encoding.UTF8.GetBytes(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? ""),
                };
                Assert.False(bytes.AsSpan().IndexOf(needle) >= 0, "plaintext token found in column " + reader.GetName(i));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Sealer_rejects_other_peers_empty_tokens_and_leaks_nothing_in_errors()
    {
        var (dir, protector) = DysonRemoteCertificateTests.TempStore();
        try
        {
            var sealer = new DysonRemotePeerTokenSealer(protector);
            var peerA = Guid.NewGuid();
            var envelope = sealer.Seal(peerA, "secret-token").Value;

            Assert.True(sealer.Open(Guid.NewGuid(), envelope).IsError);
            Assert.True(sealer.Seal(peerA, "").IsError);
            Assert.True(sealer.Open(peerA, null).IsError);
            Assert.DoesNotContain("secret-token", sealer.Open(Guid.NewGuid(), envelope).Error);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---- C39 ---------------------------------------------------------------------------------

    [Fact]
    public void ValidateRequest_accepts_desktop_and_still_rejects_unknown_platforms()
    {
        var body = DysonRemoteToolCallsTests.Parse("auth-request-body-desktop.json");
        var ok = DysonRemoteAccessService.ValidateRequest(
            body["deviceName"]!.GetValue<string>(),
            body["platform"]!.GetValue<string>(),
            body["appVersion"]!.GetValue<string>());

        Assert.True(ok.IsSuccess, ok.IsError ? ok.Error : null);
        Assert.Equal("desktop", ok.Value.Platform);
        Assert.True(DysonRemoteAccessService.ValidateRequest("x", "android", "1").IsSuccess);
        Assert.True(DysonRemoteAccessService.ValidateRequest("x", "ios", "1").IsSuccess);
        Assert.True(DysonRemoteAccessService.ValidateRequest("x", "windows", "1").IsError);
    }
}
