using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan 468 3B: after a reconnect the machine re-subscribes, replays missed turns and republishes the Meta panel lists.</summary>
public sealed class DysonRemoteMasterMachineReconnectTests
{
    private sealed class FakeChannel : IDysonPeerChannel
    {
        private readonly Dictionary<string, Func<object?[], Task>> _on = [];

        public Guid SessionId { get; } = Guid.NewGuid();

        public List<(string Method, object?[] Args)> Calls { get; } = [];

        public DysonPeerChannelState State { get; private set; } = DysonPeerChannelState.Connected;

        public event Action<DysonPeerChannelState>? StateChanged;

        public bool AuthRejected => false;

        public bool IdentityChanged => false;

        public Task<Result<T, string>> InvokeAsync<T>(string method, object?[] args, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add((method, args));
            object value = method switch
            {
                "OpenMetaSession" => new SessionDto(SessionId, "meta", DysonAgentModes.MetaAgent, "Active", true, false, 0, DateTime.UtcNow),
                "Subscribe" or "Unsubscribe" => new object(),
                "GetConversation" => new ConversationDto([], false),
                "ListMetaAgents" => new MetaAgentsDto([]),
                "ListPlans" => Array.Empty<PlanDto>(),
                "ListScratchFiles" => Array.Empty<ScratchFileSummaryDto>(),
                _ => throw new NotSupportedException(method),
            };
            return Task.FromResult(Result<T, string>.AsValue((T)value));
        }

        public IDisposable On(string eventName, Type[] argTypes, Func<object?[], Task> handler)
        {
            _on[eventName] = handler;
            return new NoopDisposable();
        }

        public Task Push(string eventName, params object?[] args) => _on[eventName](args);

        public void Raise(DysonPeerChannelState state)
        {
            State = state;
            StateChanged?.Invoke(state);
        }

        public int Count(string method)
        {
            lock (Calls)
                return Calls.Count(c => c.Method == method);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    [Fact]
    public async Task Reconnect_resubscribes_replays_from_the_cursor_and_republishes_the_panel_lists()
    {
        var fake = new FakeChannel();
        var peerId = Guid.NewGuid();
        using var bus = new DysonMessageBus();
        var scope = DysonBusScopes.RemotePeer(peerId);
        var events = new List<object>();
        using var s1 = bus.Subscribe<DysonRemoteMetaAgentsEvent>(scope, e => { lock (events) events.Add(e); }).Value;
        using var s2 = bus.Subscribe<DysonRemotePlansEvent>(scope, e => { lock (events) events.Add(e); }).Value;
        using var s3 = bus.Subscribe<DysonRemoteScratchEvent>(scope, e => { lock (events) events.Add(e); }).Value;
        await using var machine = new DysonRemoteMasterMachine(
            peerId, "Host", new DysonPeerEndpoint("stub", "127.0.0.1", 1, "peer"), new string('a', 64), "dyson1.fake",
            new ScriptedPeerTransport(), fake, bus);
        await using var meta = (await machine.OpenMetaAsync(Guid.NewGuid())).Value;
        Assert.Equal(1, fake.Count("Subscribe"));

        // An in-flight turn is the replay cursor.
        var turnId = Guid.NewGuid();
        await fake.Push("TurnUpserted", fake.SessionId, new TurnDto(turnId, "Normal", "hi", null, null, DateTime.UtcNow, null, 0, null, null));
        lock (events)
            events.Clear();

        fake.Raise(DysonPeerChannelState.Reconnecting);
        Assert.Equal(DysonMachineConnectionState.Reconnecting, machine.State);
        fake.Raise(DysonPeerChannelState.Connected);

        Assert.True(SpinWait.SpinUntil(() =>
        {
            lock (events)
                return events.OfType<DysonRemoteMetaAgentsEvent>().Any()
                    && events.OfType<DysonRemotePlansEvent>().Any()
                    && events.OfType<DysonRemoteScratchEvent>().Any();
        }, TimeSpan.FromSeconds(10)), "panel lists republished");
        Assert.Equal(DysonMachineConnectionState.Connected, machine.State);
        Assert.Equal(2, fake.Count("Subscribe"));
        lock (fake.Calls)
        {
            var replay = Assert.Single(fake.Calls, c => c.Method == "GetConversation");
            Assert.Equal(fake.SessionId, replay.Args[0]);
            Assert.Null(replay.Args[1]);
            Assert.Equal(turnId, replay.Args[2]);
            Assert.Equal(200, replay.Args[3]);
        }
    }
}
