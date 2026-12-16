using DysonHarness;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>The transport-neutral connection registry over a fake <see cref="IDysonRemotePeer"/> (no SignalR, no host).</summary>
public class DysonRemoteConnectionsTests
{
    private sealed class FakePeer(Guid deviceId, string? connectionId = null) : IDysonRemotePeer
    {
        private readonly object _gate = new();
        private readonly List<(string Method, object?[] Args)> _sent = [];
        private int _aborts;
        private int _failNext;

        public string ConnectionId { get; } = connectionId ?? Guid.NewGuid().ToString("N");

        public DysonRemoteDeviceIdentity Caller { get; } = new(deviceId, "n", "p", DateTime.UtcNow);

        /// <summary>When set, every send waits on it first (a stalled transport).</summary>
        public TaskCompletionSource? Gate { get; set; }

        public int Aborts => Volatile.Read(ref _aborts);

        public List<string> Methods
        {
            get
            {
                lock (_gate)
                    return [.. _sent.Select(s => s.Method)];
            }
        }

        public List<object?[]> ArgsOf(string method)
        {
            lock (_gate)
                return [.. _sent.Where(s => s.Method == method).Select(s => s.Args)];
        }

        public void FailNextSend() => Interlocked.Exchange(ref _failNext, 1);

        public async Task<VoidResult<string>> SendAsync(string method, object?[] args)
        {
            if (Gate is { } gate)
                await gate.Task.ConfigureAwait(false);
            if (Interlocked.Exchange(ref _failNext, 0) == 1)
                return VoidResult<string>.AsError("gone");
            lock (_gate)
                _sent.Add((method, args));
            return VoidResult<string>.Success;
        }

        public void Abort() => Interlocked.Increment(ref _aborts);
    }

    private static async Task EventuallyAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(10);
        }
    }

    private static void Revoke(DysonMessageBus bus, Guid deviceId) =>
        Assert.True(bus.Publish(
            DysonBusScopes.Subject(DysonSubjects.Local),
            new DysonRemoteAccessChangedEvent(DysonSubjects.Local, [deviceId])).IsSuccess);

    [Fact]
    public void Fourth_peer_of_a_device_is_rejected()
    {
        using var connections = new DysonRemoteConnections();
        var device = Guid.NewGuid();
        for (var i = 0; i < DysonRemoteConnections.MaxConnectionsPerDevice; i++)
            Assert.True(connections.TryAdd(new FakePeer(device)));

        Assert.False(connections.TryAdd(new FakePeer(device)));
        Assert.True(connections.TryAdd(new FakePeer(Guid.NewGuid())));
    }

    [Fact]
    public void Removed_peer_frees_a_slot()
    {
        using var connections = new DysonRemoteConnections();
        var device = Guid.NewGuid();
        var first = new FakePeer(device);
        Assert.True(connections.TryAdd(first));
        Assert.True(connections.TryAdd(new FakePeer(device)));
        Assert.True(connections.TryAdd(new FakePeer(device)));
        Assert.False(connections.TryAdd(new FakePeer(device)));

        connections.Remove(first.ConnectionId);

        Assert.True(connections.TryAdd(new FakePeer(device)));
    }

    [Fact]
    public async Task Revoke_sends_Revoked_then_aborts()
    {
        using var bus = new DysonMessageBus();
        using var connections = new DysonRemoteConnections(bus);
        var device = Guid.NewGuid();
        var peer = new FakePeer(device);
        var other = new FakePeer(Guid.NewGuid());
        Assert.True(connections.TryAdd(peer));
        Assert.True(connections.TryAdd(other));

        Revoke(bus, device);

        await EventuallyAsync(() => peer.Aborts == 1);
        Assert.Equal(["Revoked"], peer.Methods);
        Assert.Equal(0, other.Aborts);
        await Task.Delay(300);
        Assert.Equal(1, peer.Aborts);
    }

    [Fact]
    public async Task Revoke_aborts_even_when_send_stalls()
    {
        using var bus = new DysonMessageBus();
        using var connections = new DysonRemoteConnections(bus);
        var device = Guid.NewGuid();
        var peer = new FakePeer(device) { Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        Assert.True(connections.TryAdd(peer));

        Revoke(bus, device);

        await EventuallyAsync(() => peer.Aborts == 1, timeoutMs: 3000);
        Assert.Empty(peer.Methods);
        peer.Gate.SetResult();
    }

    [Fact]
    public void Revoked_device_cannot_register_again()
    {
        using var bus = new DysonMessageBus();
        using var connections = new DysonRemoteConnections(bus);
        var device = Guid.NewGuid();

        Revoke(bus, device);

        Assert.False(connections.TryAdd(new FakePeer(device)));
        Assert.True(connections.TryAdd(new FakePeer(Guid.NewGuid())));
    }

    [Fact]
    public async Task Disposed_registry_rejects_peers_and_ignores_revocations()
    {
        using var bus = new DysonMessageBus();
        var connections = new DysonRemoteConnections(bus);
        var device = Guid.NewGuid();
        var peer = new FakePeer(device);
        Assert.True(connections.TryAdd(peer));

        connections.Dispose();
        Revoke(bus, device);

        Assert.False(connections.TryAdd(new FakePeer(Guid.NewGuid())));
        await Task.Delay(300);
        Assert.Equal(0, peer.Aborts);
    }

    private sealed class NoScopeFactory : IDysonSessionRuntimeScopeFactory
    {
        public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task Failed_send_does_not_break_the_chain()
    {
        using var bus = new DysonMessageBus();
        using var connections = new DysonRemoteConnections(bus);
        var device = Guid.NewGuid();
        var peer = new FakePeer(device);
        Assert.True(connections.TryAdd(peer));
        peer.FailNextSend();

        Revoke(bus, device);
        Revoke(bus, device);

        // First Revoked is lost (error result), the second still goes out, and both revocations abort.
        await EventuallyAsync(() => peer.Aborts == 2);
        Assert.Equal(["Revoked"], peer.Methods);
    }

    [Fact]
    public async Task Connect_sends_current_DesktopActive_and_without_presence_nothing()
    {
        using var presence = new DysonDesktopPresence();
        using var connections = new DysonRemoteConnections(presence: presence);
        var first = new FakePeer(Guid.NewGuid());
        Assert.True(connections.TryAdd(first));
        await EventuallyAsync(() => first.Methods.Count == 1);
        Assert.Equal([false], first.ArgsOf("DesktopActive").Single());

        presence.Report("c", true);
        var second = new FakePeer(Guid.NewGuid());
        Assert.True(connections.TryAdd(second));
        await EventuallyAsync(() => second.Methods.Count == 1);
        Assert.Equal([true], second.ArgsOf("DesktopActive").Single());

        using var bare = new DysonRemoteConnections();
        var quiet = new FakePeer(Guid.NewGuid());
        Assert.True(bare.TryAdd(quiet));
        await Task.Delay(50);
        Assert.Empty(quiet.Methods);
    }

    [Fact]
    public async Task Transition_broadcasts_to_every_connection_and_repeats_do_not()
    {
        using var presence = new DysonDesktopPresence();
        using var connections = new DysonRemoteConnections(presence: presence);
        var a = new FakePeer(Guid.NewGuid());
        var b = new FakePeer(Guid.NewGuid());
        Assert.True(connections.TryAdd(a));
        Assert.True(connections.TryAdd(b));
        // Neither has a session subscription: the push does not depend on one.

        presence.Report("c", true);
        presence.Report("c", true);
        presence.Remove("c");

        await EventuallyAsync(() => a.ArgsOf("DesktopActive").Count == 3 && b.ArgsOf("DesktopActive").Count == 3);
        await Task.Delay(50);
        foreach (var peer in new[] { a, b })
            Assert.Equal([false, true, false], peer.ArgsOf("DesktopActive").Select(x => (bool)x[0]!));
    }

    [Fact]
    public async Task Dispose_unsubscribes_from_presence()
    {
        using var presence = new DysonDesktopPresence();
        var connections = new DysonRemoteConnections(presence: presence);
        var peer = new FakePeer(Guid.NewGuid());
        Assert.True(connections.TryAdd(peer));
        await EventuallyAsync(() => peer.Methods.Count == 1);

        connections.Dispose();
        presence.Report("c", true);

        await Task.Delay(50);
        Assert.Single(peer.Methods);
    }

    [Fact]
    public async Task Subscribe_on_unknown_connection_reports_closed()
    {
        using var connections = new DysonRemoteConnections();
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var registry = new DysonSessionRuntimeRegistry(new NoScopeFactory());
        var facade = new DysonRemoteSessionFacade(services.GetRequiredService<IServiceScopeFactory>(), registry);

        var result = await connections.SubscribeAsync("nope", Guid.NewGuid(), facade, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Equal("Connection is closed.", result.Error);
    }
}
