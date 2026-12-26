using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DysonHarness;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>Plan 468 slice 2B: the desktop client (pairing client, pinned SignalR transport, remote machine, connector) against a real loopback host.</summary>
public partial class DysonRemoteHostTests
{
    private static DysonPeerEndpoint EndpointOf(HostFixture host, string peerId = "peer") =>
        new(DysonLanHubTransport.TransportName, "127.0.0.1", host.Port, peerId);

    private static async Task<T> EventuallyAsync<T>(Func<T?> probe, string what)
        where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (probe() is { } hit)
                return hit;
            await Task.Delay(25);
        }

        throw new TimeoutException(what);
    }

    private sealed class ConnectedMachine(DysonRemoteMasterMachine machine, Guid peerId, DysonMessageBus clientBus, Guid deviceId) : IAsyncDisposable
    {
        public Guid DeviceId { get; } = deviceId;
        public DysonRemoteMasterMachine Machine { get; } = machine;
        public Guid PeerId { get; } = peerId;
        public DysonMessageBus ClientBus { get; } = clientBus;

        public async ValueTask DisposeAsync()
        {
            await Machine.DisposeAsync();
            ClientBus.Dispose();
        }
    }

    private static async Task<ConnectedMachine> ConnectMachineAsync(HostFixture host)
    {
        var (token, deviceId) = await host.PairAsync();
        var transport = new DysonLanHubTransport();
        var endpoint = EndpointOf(host);
        var probe = await transport.ProbeAsync(endpoint, host.Fingerprint, CancellationToken.None);
        Assert.True(probe.IsSuccess, probe.IsError ? probe.Error : null);
        var channel = await transport.ConnectAsync(endpoint, host.Fingerprint, token, CancellationToken.None);
        Assert.True(channel.IsSuccess, channel.IsError ? channel.Error : null);
        var peerId = Guid.Parse(probe.Value.PeerId);
        var bus = new DysonMessageBus();
        var machine = new DysonRemoteMasterMachine(peerId, probe.Value.Name, endpoint, host.Fingerprint, token, transport, channel.Value, bus);
        return new ConnectedMachine(machine, peerId, bus, deviceId);
    }

    [Fact]
    public async Task Pairing_client_pairs_with_a_code_and_returns_the_grant()
    {
        await using var host = await HostFixture.StartAsync();
        var transport = new DysonLanHubTransport();
        var client = new DysonPeerPairingClient(transport);
        DysonPairingTicket? ticket = null;

        var pairing = client.PairAsync(EndpointOf(host), host.Fingerprint, "Studio PC", "1.2.3", t => ticket = t, CancellationToken.None);
        var pending = await EventuallyAsync(() => host.Service.ListPendingRequestsAsync().Result.Value.FirstOrDefault(), "pending request");
        Assert.Equal("Studio PC", pending.DeviceName);
        Assert.Equal("desktop", pending.Platform);
        Assert.True((await host.Service.DecideAsync(pending.Id, allow: true)).IsSuccess);

        var grant = await pairing;

        Assert.True(grant.IsSuccess, grant.IsError ? grant.Error : null);
        Assert.Matches("^[0-9]{6}$", ticket!.PairingCode);
        Assert.DoesNotContain(grant.Value.Token, grant.Value.ToString());
        using var http = transport.CreateHttp(EndpointOf(host), host.Fingerprint);
        using var me = new HttpRequestMessage(HttpMethod.Get, "/api/remote/me");
        me.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", grant.Value.Token);
        using var response = await http.SendAsync(me, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Pairing_client_reports_denied()
    {
        await using var host = await HostFixture.StartAsync();
        var client = new DysonPeerPairingClient(new DysonLanHubTransport());

        var pairing = client.PairAsync(EndpointOf(host), host.Fingerprint, "Studio PC", "1.0", null, CancellationToken.None);
        var pending = await EventuallyAsync(() => host.Service.ListPendingRequestsAsync().Result.Value.FirstOrDefault(), "pending request");
        Assert.True((await host.Service.DecideAsync(pending.Id, allow: false)).IsSuccess);

        var result = await pairing;

        Assert.True(result.IsError);
        Assert.Equal(DysonPeerPairingClient.DeniedError, result.Error);
    }

    [Fact]
    public async Task Pairing_client_cancel_deletes_the_pending_ticket()
    {
        await using var host = await HostFixture.StartAsync();
        var client = new DysonPeerPairingClient(new DysonLanHubTransport());
        using var cts = new CancellationTokenSource();

        var pairing = client.PairAsync(EndpointOf(host), host.Fingerprint, "Studio PC", "1.0", null, cts.Token);
        await EventuallyAsync(() => host.Service.ListPendingRequestsAsync().Result.Value.FirstOrDefault(), "pending request");
        await cts.CancelAsync();

        var result = await pairing;

        Assert.Equal(DysonPeerPairingClient.CancelledError, result.Error);
        await EventuallyAsync(() => host.Service.ListPendingRequestsAsync().Result.Value.Count == 0 ? "gone" : null, "ticket removed");
    }

    [Fact]
    public async Task Probe_with_a_wrong_pin_is_identity_changed_and_a_right_pin_reports_the_certificate()
    {
        await using var host = await HostFixture.StartAsync();
        var transport = new DysonLanHubTransport();

        var wrong = await transport.ProbeAsync(EndpointOf(host), new string('0', 64), CancellationToken.None);
        var right = await transport.ProbeAsync(EndpointOf(host), host.Fingerprint.ToUpperInvariant(), CancellationToken.None);
        var first = await transport.ProbeAsync(EndpointOf(host), null, CancellationToken.None);

        Assert.Equal(DysonLanHubTransport.IdentityChangedError, wrong.Error);
        Assert.True(right.IsSuccess);
        Assert.Equal(1, right.Value.Api);
        Assert.Equal(host.Fingerprint, first.Value.Fingerprint);
    }

    [Fact]
    public async Task Connect_with_a_wrong_pin_sends_nothing_and_is_identity_changed()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, _) = await host.PairAsync();

        var channel = await new DysonLanHubTransport().ConnectAsync(EndpointOf(host), new string('0', 64), token, CancellationToken.None);

        Assert.True(channel.IsError);
        Assert.Equal(DysonLanHubTransport.IdentityChangedError, channel.Error);
    }

    [Fact]
    public async Task Connect_with_a_revoked_token_is_unauthorized()
    {
        await using var host = await HostFixture.StartAsync();
        var (token, deviceId) = await host.PairAsync();
        Assert.True((await host.Service.RevokeAsync(deviceId)).IsSuccess);

        var channel = await new DysonLanHubTransport().ConnectAsync(EndpointOf(host), host.Fingerprint, token, CancellationToken.None);

        Assert.Equal(DysonLanHubTransport.UnauthorizedError, channel.Error);
    }

    [Fact]
    public async Task Machine_lists_work_directories_opens_meta_reads_files_and_media()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true, withMeta: true);
        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(host.WorkDir, "clip.mp4"), bytes);
        await using var connected = await ConnectMachineAsync(host);
        var machine = connected.Machine;

        Assert.True(machine.IsRemote);
        Assert.Equal(DysonMachineConnectionState.Connected, machine.State);
        Assert.Equal(DysonMachineId.Remote(connected.PeerId), machine.Id);

        var dirs = await machine.ListWorkDirectoriesAsync();
        Assert.Equal(host.WorkDirectoryId, Assert.Single(dirs.Value).Id);

        var opened = await machine.OpenMetaAsync(host.WorkDirectoryId);
        Assert.True(opened.IsSuccess, opened.IsError ? opened.Error : null);
        await using var meta = opened.Value;
        Assert.Equal(host.MetaSessionId, meta.SessionId);
        Assert.True((await meta.GetConversationAsync(meta.SessionId, null, null, 50, CancellationToken.None)).IsSuccess);
        Assert.True((await meta.ListAgentsAsync(CancellationToken.None)).IsSuccess);
        Assert.True((await meta.ListPlansAsync(CancellationToken.None)).IsSuccess);
        Assert.True((await meta.ListScratchAsync(CancellationToken.None)).IsSuccess);
        Assert.True((await meta.ListPendingQuestionsAsync(CancellationToken.None)).IsSuccess);

        // Writes are real now (Plan 468 3B); the stub provider is not OpenAI-compatible, so model reads say so.
        Assert.True((await meta.SendPromptAsync(new DysonMetaPromptRequest("hi"), CancellationToken.None)).IsSuccess);
        Assert.NotEqual(DysonLocalMasterMachine.NotSupportedYetError, (await meta.CancelAsync(CancellationToken.None)).Error);
        Assert.Equal(DysonRemoteSessionFacade.ModelSwitchUnsupportedError, (await meta.GetModelAsync(CancellationToken.None)).Error);

        var listing = await machine.Files.ListAsync(host.WorkDirectoryId, "", CancellationToken.None);
        Assert.Contains(listing.Value.Entries, e => e.Name == "clip.mp4");
        var file = await machine.Files.ReadAsync(host.WorkDirectoryId, "clip.mp4", CancellationToken.None);
        Assert.Equal("video", file.Value.Kind);

        await using (var full = (await machine.Files.OpenMediaAsync(file.Value.MediaToken!, null, null, CancellationToken.None)).Value)
        {
            Assert.Equal(200, full.StatusCode);
            using var ms = new MemoryStream();
            await full.Body.CopyToAsync(ms);
            Assert.Equal(bytes, ms.ToArray());
            var etag = full.Etag;
            Assert.NotNull(etag);

            await using var head = (await machine.Files.OpenMediaAsync(file.Value.MediaToken!, "bytes=0-99", null, CancellationToken.None)).Value;
            Assert.Equal(206, head.StatusCode);
            Assert.Equal("bytes 0-99/1000", head.ContentRange);
            using var part = new MemoryStream();
            await head.Body.CopyToAsync(part);
            Assert.Equal(bytes[..100], part.ToArray());

            await using var beyond = (await machine.Files.OpenMediaAsync(file.Value.MediaToken!, "bytes=5000-6000", null, CancellationToken.None)).Value;
            Assert.Equal(416, beyond.StatusCode);

            await using var cached = (await machine.Files.OpenMediaAsync(file.Value.MediaToken!, null, etag, CancellationToken.None)).Value;
            Assert.Equal(304, cached.StatusCode);
        }

        Assert.Equal("not_found", (await machine.Files.OpenMediaAsync("nope", null, null, CancellationToken.None)).Error);
    }

    [Fact]
    public async Task Machine_republishes_a_pushed_turn_on_the_peer_bus_scope()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true, withMeta: true);
        await using var connected = await ConnectMachineAsync(host);
        var seen = new List<DysonRemoteTurnUpsertedEvent>();
        using var sub = connected.ClientBus.Subscribe<DysonRemoteTurnUpsertedEvent>(DysonBusScopes.RemotePeer(connected.PeerId), e =>
        {
            lock (seen)
                seen.Add(e);
        }).Value;
        await using var meta = (await connected.Machine.OpenMetaAsync(host.WorkDirectoryId)).Value;

        // Remote writes are P3, so another device prompts the Meta root through the raw hub.
        var (otherToken, _) = await host.PairAsync("Tablet");
        await using var other = await HubClient.ConnectAsync(host, otherToken);
        var sent = await other.InvokeAsync("SendPrompt", host.MetaSessionId, "ping from tablet", "cid-1");
        Assert.False(sent.TryGetProperty("error", out _), sent.ToString());

        var hit = await EventuallyAsync(() =>
        {
            lock (seen)
                return seen.FirstOrDefault(e => e.Turn.Instruction == "ping from tablet");
        }, "TurnUpserted republished");
        Assert.Equal(connected.PeerId, hit.PeerId);
        Assert.Equal(host.MetaSessionId, hit.SessionId);
        var mapped = DysonRemoteTurnMapper.Map([hit.Turn]);
        Assert.Contains(mapped, i => i.Key == $"u:{hit.Turn.Id:D}" && i.Text == "ping from tablet");
    }

    [Fact]
    public async Task Machine_writes_prompt_cancel_model_todos_and_stop_over_the_hub()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true, withMeta: true);
        await using var connected = await ConnectMachineAsync(host);
        var seen = new List<DysonRemoteTurnUpsertedEvent>();
        using var sub = connected.ClientBus.Subscribe<DysonRemoteTurnUpsertedEvent>(DysonBusScopes.RemotePeer(connected.PeerId), e =>
        {
            lock (seen)
                seen.Add(e);
        }).Value;
        await using var meta = (await connected.Machine.OpenMetaAsync(host.WorkDirectoryId)).Value;

        var sent = await meta.SendPromptAsync(new DysonMetaPromptRequest("hello remote", "cid-w1"), CancellationToken.None);
        Assert.True(sent.IsSuccess, sent.IsError ? sent.Error : null);
        Assert.Equal("cid-w1", sent.Value.ClientMessageId);
        var hit = await EventuallyAsync(() =>
        {
            lock (seen)
                return seen.FirstOrDefault(e => e.Turn.Instruction == "hello remote");
        }, "TurnUpserted for the sent prompt");
        Assert.Equal("cid-w1", hit.Turn.ClientMessageId);

        Assert.NotEqual(DysonLocalMasterMachine.NotSupportedYetError, (await meta.CancelAsync(CancellationToken.None)).Error);
        Assert.Equal(DysonRemoteSessionFacade.ModelSwitchUnsupportedError, (await meta.GetModelAsync(CancellationToken.None)).Error);
        Assert.Equal(DysonRemoteSessionFacade.ModelSwitchUnsupportedError, (await meta.SetModelAsync("some-slug", null, CancellationToken.None)).Error);

        var todos = await meta.GetTodosAsync(host.MetaSessionId, CancellationToken.None);
        Assert.True(todos.IsSuccess, todos.IsError ? todos.Error : null);
        Assert.Empty(todos.Value);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaDescendantError, (await meta.GetTodosAsync(host.SessionId, CancellationToken.None)).Error);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaDescendantError, (await meta.StopAgentAsync(host.SessionId, CancellationToken.None)).Error);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaDescendantError, (await meta.StopAgentAsync(host.MetaSessionId, CancellationToken.None)).Error);

        // No such pending question: the hub's error comes back as a failed result, not an exception.
        Assert.True((await meta.AnswerQuestionAsync(Guid.NewGuid(), ["a"], null, CancellationToken.None)).IsError);
    }

    [Fact]
    public async Task Machine_uploads_a_file_then_sends_a_prompt_with_its_upload_id()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true, withMeta: true);
        await using var connected = await ConnectMachineAsync(host);
        var seen = new List<DysonRemoteTurnUpsertedEvent>();
        using var sub = connected.ClientBus.Subscribe<DysonRemoteTurnUpsertedEvent>(DysonBusScopes.RemotePeer(connected.PeerId), e =>
        {
            lock (seen)
                seen.Add(e);
        }).Value;
        await using var meta = (await connected.Machine.OpenMetaAsync(host.WorkDirectoryId)).Value;

        using var content = new MemoryStream([1, 2, 3, 4]);
        var up = await meta.UploadAsync(content, "note.txt", "text/plain", CancellationToken.None);
        Assert.True(up.IsSuccess, up.IsError ? up.Error : null);
        Assert.Equal("note.txt", up.Value.FileName);
        Assert.Equal(4, up.Value.Size);

        var sent = await meta.SendPromptAsync(new DysonMetaPromptRequest("see file", "cid-up", UploadIds: [up.Value.UploadId]), CancellationToken.None);
        Assert.True(sent.IsSuccess, sent.IsError ? sent.Error : null);
        await EventuallyAsync(() =>
        {
            lock (seen)
                return seen.FirstOrDefault(e => e.Turn.ClientMessageId == "cid-up");
        }, "TurnUpserted for the upload prompt");

        // The staged id was consumed by the send.
        var again = await meta.SendPromptAsync(new DysonMetaPromptRequest("again", UploadIds: [up.Value.UploadId]), CancellationToken.None);
        Assert.Equal(DysonRemoteUploadStaging.NotFound, again.Error);

        var empty = await meta.UploadAsync(new MemoryStream(), "empty.txt", null, CancellationToken.None);
        Assert.True(empty.IsError);
        Assert.Contains(empty.Error, new[] { DysonRemoteUploadStaging.Empty, DysonRemoteUploadStaging.BadName });

        var unauthorized = await connected.Machine.OpenMetaAsync(host.WorkDirectoryId);
        Assert.True(unauthorized.IsSuccess);
        await unauthorized.Value.DisposeAsync();
    }

    [Fact]
    public async Task Machine_receives_MetaHudChanged_over_the_wire_with_a_surface_then_null()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true, withMeta: true);
        await using var connected = await ConnectMachineAsync(host);
        var seen = new List<DysonRemoteMetaHud?>();
        using var sub = connected.ClientBus.Subscribe<DysonRemoteMetaHudEvent>(DysonBusScopes.RemotePeer(connected.PeerId), e =>
        {
            lock (seen)
                seen.Add(e.Hud);
        }).Value;
        await using var meta = (await connected.Machine.OpenMetaAsync(host.WorkDirectoryId)).Value;
        var live = await host.LoadLiveAsync(host.MetaSessionId);

        static IReadOnlyList<DysonA2uiMessage> Messages(JsonObject envelope) =>
            DysonA2uiValidator.Parse(new JsonArray(envelope).ToJsonString()).Value;

        var create = new JsonObject
        {
            ["version"] = "1.0",
            ["createSurface"] = new JsonObject
            {
                ["surfaceId"] = DysonMetaHud.SurfaceId,
                ["components"] = new JsonArray(new JsonObject { ["id"] = "root", ["component"] = "Text", ["text"] = "hi" }),
            },
        };
        var applied = live.TryApplyA2ui(Messages(create), null, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        var pushed = await EventuallyAsync(() =>
        {
            lock (seen)
                return seen.FirstOrDefault(h => h is not null);
        }, "MetaHudChanged with a surface");
        Assert.Equal(applied.Value.TurnId, pushed.TurnId);

        var fetched = await meta.GetMetaHudAsync(CancellationToken.None);
        Assert.True(fetched.IsSuccess, fetched.IsError ? fetched.Error : null);
        Assert.Equal(applied.Value.TurnId, fetched.Value!.TurnId);

        var delete = new JsonObject { ["version"] = "1.0", ["deleteSurface"] = new JsonObject { ["surfaceId"] = DysonMetaHud.SurfaceId } };
        Assert.False(live.TryApplyA2ui(Messages(delete), null, null).IsError);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            lock (seen)
            {
                if (seen.Count > 0 && seen[^1] is null)
                    break;
            }

            await Task.Delay(25);
        }

        lock (seen)
            Assert.Null(seen[^1]);
        var cleared = await meta.GetMetaHudAsync(CancellationToken.None);
        Assert.True(cleared.IsSuccess, cleared.IsError ? cleared.Error : null);
        Assert.Null(cleared.Value);
    }

    [Fact]
    public async Task Machine_goes_RePairNeeded_when_its_device_is_revoked()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        await using var connected = await ConnectMachineAsync(host);
        var states = new List<DysonMachineConnectionState>();
        connected.Machine.StateChanged += s =>
        {
            lock (states)
                states.Add(s);
        };

        Assert.True((await host.Service.RevokeAsync(connected.DeviceId)).IsSuccess);

        await EventuallyAsync(() =>
        {
            lock (states)
                return states.Contains(DysonMachineConnectionState.RePairNeeded) ? "yes" : null;
        }, "RePairNeeded");
        Assert.True(connected.Machine.AuthRejected);
    }

    [Fact]
    public async Task Connector_pairs_stores_a_sealed_token_connects_disconnects_and_forgets()
    {
        await using var host = await HostFixture.StartAsync(withSessions: true);
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var services = new ServiceCollection();
        services.AddScoped<IDysonRemotePeerRepository>(_ => DysonTempDb.RemotePeers(accessor));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var (_, protector) = DysonRemoteCertificateTests.TempStore();
        var sealer = new DysonRemotePeerTokenSealer(protector);
        using var bus = new DysonMessageBus();
        var local = new DysonLocalMasterMachine(
            new DysonRemoteSessionFacade(scopes, new DysonSessionRuntimeRegistry(new StubScopeFactory(DysonTempDb.Sessions(accessor), bus)), bus),
            scopes,
            bus);
        var registry = new DysonMasterMachineRegistry(local);
        var transport = new DysonLanHubTransport();
        await using var connector = new DysonRemotePeerConnector(
            scopes, [], [transport], new DysonPeerPairingClient(transport), sealer, registry,
            new DysonRemotePeerConnectorOptions(_ => Task.FromResult<string?>("not-the-host"), _ => Task.FromResult("Studio PC"), () => "9.9.9"),
            bus);

        var paired = connector.PairAsync(EndpointOf(host), null);
        var pending = await EventuallyAsync(() => host.Service.ListPendingRequestsAsync().Result.Value.FirstOrDefault(), "pending request");
        Assert.True((await host.Service.DecideAsync(pending.Id, allow: true)).IsSuccess);
        var peerId = (await paired).Value;

        var row = (await DysonTempDb.RemotePeers(accessor).GetAsync(peerId)).Value!;
        Assert.Equal(host.Fingerprint, row.Fingerprint);
        Assert.True(row.AutoReconnect);
        Assert.NotNull(row.TokenEnvelope);
        Assert.True(sealer.Open(peerId, row.TokenEnvelope).IsSuccess);
        var token = sealer.Open(peerId, row.TokenEnvelope).Value;
        Assert.DoesNotContain(token, System.Text.Encoding.UTF8.GetString(row.TokenEnvelope));
        Assert.Equal(DysonMachineConnectionState.Connected, connector.GetState(peerId));
        var machine = registry.Get(DysonMachineId.Remote(peerId)).Value;
        Assert.Single((await machine.ListWorkDirectoriesAsync()).Value);
        var view = Assert.Single((await connector.ListPeersAsync()).Value);
        Assert.True(view.HasToken);
        Assert.Equal(DysonMachineConnectionState.Connected, view.State);

        Assert.True((await connector.DisconnectAsync(peerId)).IsSuccess);
        Assert.Equal(DysonMachineConnectionState.Offline, connector.GetState(peerId));
        Assert.False((await DysonTempDb.RemotePeers(accessor).GetAsync(peerId)).Value!.AutoReconnect);
        Assert.True(registry.Get(DysonMachineId.Remote(peerId)).IsError);

        Assert.True((await connector.ConnectAsync(peerId)).IsSuccess);
        Assert.Equal(DysonMachineConnectionState.Connected, connector.GetState(peerId));

        Assert.True((await connector.ForgetAsync(peerId)).IsSuccess);
        Assert.Null((await DysonTempDb.RemotePeers(accessor).GetAsync(peerId)).Value);
        Assert.Empty((await host.Service.ListDevicesAsync(includeRevoked: false)).Value);
        Assert.Equal(DysonRemotePeerConnector.UnknownPeerError, (await connector.ConnectAsync(peerId)).Error);
    }

    [Fact]
    public async Task Connector_probe_reports_the_fingerprint_and_pair_refuses_a_different_expected_one_before_any_request()
    {
        await using var host = await HostFixture.StartAsync();
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var services = new ServiceCollection();
        services.AddScoped<IDysonRemotePeerRepository>(_ => DysonTempDb.RemotePeers(accessor));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var (_, protector) = DysonRemoteCertificateTests.TempStore();
        using var bus = new DysonMessageBus();
        var local = new DysonLocalMasterMachine(
            new DysonRemoteSessionFacade(scopes, new DysonSessionRuntimeRegistry(new StubScopeFactory(DysonTempDb.Sessions(accessor), bus)), bus),
            scopes,
            bus);
        var transport = new DysonLanHubTransport();
        await using var connector = new DysonRemotePeerConnector(
            scopes, [], [transport], new DysonPeerPairingClient(transport), new DysonRemotePeerTokenSealer(protector),
            new DysonMasterMachineRegistry(local),
            new DysonRemotePeerConnectorOptions(_ => Task.FromResult<string?>("not-the-host"), _ => Task.FromResult("Studio PC"), () => "9.9.9"),
            bus);

        var probe = await connector.ProbeAsync("127.0.0.1", host.Port);
        Assert.True(probe.IsSuccess, probe.IsError ? probe.Error : null);
        Assert.Equal(host.Fingerprint, probe.Value.Fingerprint, ignoreCase: true);

        var wrong = await connector.PairAsync(EndpointOf(host), null, expectedFingerprint: new string('0', 64));

        Assert.Equal(DysonRemotePeerConnector.FingerprintMismatchError, wrong.Error);
        Assert.Empty((await host.Service.ListPendingRequestsAsync()).Value);
    }

    [Fact]
    public async Task Connector_refuses_to_pair_with_itself_and_flags_a_changed_certificate()
    {
        await using var host = await HostFixture.StartAsync();
        var accessor = DysonTempDb.OpenMemoryAccessor(out var connection);
        using var _ = connection;
        var services = new ServiceCollection();
        services.AddScoped<IDysonRemotePeerRepository>(_ => DysonTempDb.RemotePeers(accessor));
        await using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var (_, protector) = DysonRemoteCertificateTests.TempStore();
        var sealer = new DysonRemotePeerTokenSealer(protector);
        using var bus = new DysonMessageBus();
        var local = new DysonLocalMasterMachine(
            new DysonRemoteSessionFacade(scopes, new DysonSessionRuntimeRegistry(new StubScopeFactory(DysonTempDb.Sessions(accessor), bus)), bus),
            scopes,
            bus);
        var transport = new DysonLanHubTransport();
        var probe = (await transport.ProbeAsync(EndpointOf(host), null, CancellationToken.None)).Value;
        var registry = new DysonMasterMachineRegistry(local);

        await using var selfConnector = new DysonRemotePeerConnector(
            scopes, [], [transport], new DysonPeerPairingClient(transport), sealer, registry,
            new DysonRemotePeerConnectorOptions(_ => Task.FromResult<string?>(probe.PeerId), _ => Task.FromResult("x"), () => "1"), bus);
        Assert.Equal(DysonRemotePeerConnector.SelfPeerError, (await selfConnector.PairAsync(EndpointOf(host), null)).Error);

        // A stored pin that is not the host's certificate: identity changed, token untouched, nothing connects.
        var peerId = Guid.Parse(probe.PeerId);
        var repo = DysonTempDb.RemotePeers(accessor);
        await repo.UpsertAsync(new DysonRemotePeer
        {
            PeerId = peerId, Name = "Host", LastHost = "127.0.0.1", Port = host.Port,
            Fingerprint = new string('0', 64), CreatedUtc = DateTime.UtcNow,
        });
        await repo.SetTokenAsync(peerId, sealer.Seal(peerId, "dyson1.fake").Value);
        await using var connector = new DysonRemotePeerConnector(
            scopes, [], [transport], new DysonPeerPairingClient(transport), sealer, registry,
            new DysonRemotePeerConnectorOptions(_ => Task.FromResult<string?>("other"), _ => Task.FromResult("x"), () => "1"), bus);

        var result = await connector.ConnectAsync(peerId);

        Assert.Equal(DysonLanHubTransport.IdentityChangedError, result.Error);
        Assert.Equal(DysonMachineConnectionState.IdentityChanged, connector.GetState(peerId));
        Assert.NotNull((await repo.GetAsync(peerId)).Value!.TokenEnvelope);
        Assert.Equal(new string('0', 64), (await repo.GetAsync(peerId)).Value!.Fingerprint);
    }
}
