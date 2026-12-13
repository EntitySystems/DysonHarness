using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan 468 3B: after a reconnect the machine re-subscribes, replays missed turns and republishes the Meta panel lists.</summary>
public sealed class DysonRemoteMasterMachineReconnectTests
{
    private sealed class FakeChannel : IDysonPeerChannel
    {
        private readonly Dictionary<string, Func<object?[], Task>> _on = [];

        private int _subscribeFailures;

        public Guid SessionId { get; } = Guid.NewGuid();

        public List<(string Method, object?[] Args)> Calls { get; } = [];

        public DysonPeerChannelState State { get; private set; } = DysonPeerChannelState.Connected;

        public event Action<DysonPeerChannelState>? StateChanged;

        public bool AuthRejected => false;

        public bool IdentityChanged => false;

        /// <summary>When set, <c>Subscribe</c> waits on it; the result says whether it succeeds.</summary>
        public TaskCompletionSource<bool>? SubscribeGate { get; set; }

        /// <summary>The next N <c>Subscribe</c> calls fail.</summary>
        public int SubscribeFailures
        {
            set => _subscribeFailures = value;
        }

        public Func<object?[], ConversationDto>? Conversation { get; set; }

        /// <summary>The C45 <c>GetMetaHud</c> answer; null is no HUD.</summary>
        public MetaHudDto? Hud { get; set; }

        public async Task<Result<T, string>> InvokeAsync<T>(string method, object?[] args, CancellationToken ct)
        {
            lock (Calls)
                Calls.Add((method, args));
            if (method == "Subscribe")
            {
                if (SubscribeGate is { } gate && !await gate.Task)
                    return Result<T, string>.AsError("gate_failed");
                if (Interlocked.Decrement(ref _subscribeFailures) >= 0)
                    return Result<T, string>.AsError("connection_lost");
            }

            object? value = method switch
            {
                "OpenMetaSession" => new SessionDto(SessionId, "meta", DysonAgentModes.MetaAgent, "Active", true, false, 0, DateTime.UtcNow),
                "Subscribe" or "Unsubscribe" => new object(),
                "GetConversation" => Conversation?.Invoke(args) ?? new ConversationDto([], false),
                "ListMetaAgents" => new MetaAgentsDto([]),
                "ListPlans" => Array.Empty<PlanDto>(),
                "ListScratchFiles" => Array.Empty<ScratchFileSummaryDto>(),
                "GetMetaHud" => Hud,
                _ => throw new NotSupportedException(method),
            };
            return Result<T, string>.AsValue((T)value!);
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

    private static DysonRemoteMasterMachine NewMachine(FakeChannel fake, DysonMessageBus bus, Guid peerId) =>
        new(peerId, "Host", new DysonPeerEndpoint("stub", "127.0.0.1", 1, "peer"), new string('a', 64), "dyson1.fake",
            new ScriptedPeerTransport(), fake, bus);

    private static TurnDto Turn(Guid id, bool done = true) =>
        new(id, "Normal", "hi", null, null, DateTime.UtcNow, done ? DateTime.UtcNow : null, 0, null, null);

    [Fact]
    public async Task Reconnect_without_a_cursor_publishes_the_tail_page()
    {
        var fake = new FakeChannel();
        var tailTurn = Guid.NewGuid();
        fake.Conversation = _ => new ConversationDto([Turn(tailTurn)], false);
        var peerId = Guid.NewGuid();
        using var bus = new DysonMessageBus();
        var seen = new List<Guid>();
        using var sub = bus.Subscribe<DysonRemoteTurnUpsertedEvent>(DysonBusScopes.RemotePeer(peerId), e => { lock (seen) seen.Add(e.Turn.Id); }).Value;
        await using var machine = NewMachine(fake, bus, peerId);
        await using var meta = (await machine.OpenMetaAsync(Guid.NewGuid())).Value;

        fake.Raise(DysonPeerChannelState.Reconnecting);
        fake.Raise(DysonPeerChannelState.Connected);

        Assert.True(SpinWait.SpinUntil(() => { lock (seen) return seen.Contains(tailTurn); }, TimeSpan.FromSeconds(10)));
        lock (fake.Calls)
        {
            var call = Assert.Single(fake.Calls, c => c.Method == "GetConversation");
            Assert.Null(call.Args[1]);
            Assert.Null(call.Args[2]);
            Assert.Equal(200, call.Args[3]);
        }
    }

    [Fact]
    public async Task A_failed_resubscribe_is_retried_before_the_replay()
    {
        var fake = new FakeChannel();
        var peerId = Guid.NewGuid();
        using var bus = new DysonMessageBus();
        await using var machine = NewMachine(fake, bus, peerId);
        await using var meta = (await machine.OpenMetaAsync(Guid.NewGuid())).Value;
        fake.SubscribeFailures = 1;

        fake.Raise(DysonPeerChannelState.Reconnecting);
        fake.Raise(DysonPeerChannelState.Connected);

        Assert.True(SpinWait.SpinUntil(() => fake.Count("GetConversation") == 1, TimeSpan.FromSeconds(10)), "replay after the retried Subscribe");
        Assert.Equal(3, fake.Count("Subscribe")); // initial + failed + retried
    }

    [Fact]
    public async Task A_catch_up_page_that_makes_no_progress_ends_the_paging_loop()
    {
        var fake = new FakeChannel();
        var peerId = Guid.NewGuid();
        var stuck = Guid.NewGuid();
        // The server keeps answering the same turn with HasMore = true: without the guard this pages forever.
        fake.Conversation = _ => new ConversationDto([Turn(stuck, done: false)], true);
        using var bus = new DysonMessageBus();
        await using var machine = NewMachine(fake, bus, peerId);
        await using var meta = (await machine.OpenMetaAsync(Guid.NewGuid())).Value;
        await fake.Push("TurnUpserted", fake.SessionId, Turn(stuck, done: false));

        fake.Raise(DysonPeerChannelState.Reconnecting);
        fake.Raise(DysonPeerChannelState.Connected);

        Assert.True(SpinWait.SpinUntil(() => fake.Count("ListPlans") > 0, TimeSpan.FromSeconds(10)), "catch-up finished");
        Assert.True(fake.Count("GetConversation") <= 2);
    }

    [Fact]
    public async Task A_second_holder_waits_for_the_first_subscribe_and_shares_its_failure()
    {
        var fake = new FakeChannel { SubscribeGate = new TaskCompletionSource<bool>() };
        var peerId = Guid.NewGuid();
        var session = Guid.NewGuid();
        using var bus = new DysonMessageBus();
        await using var machine = NewMachine(fake, bus, peerId);

        var first = machine.AcquireAsync(session, CancellationToken.None);
        var second = machine.AcquireAsync(session, CancellationToken.None);
        await Task.Delay(100);
        Assert.False(second.IsCompleted, "the second holder must not report success before the Subscribe finished");

        fake.SubscribeGate.SetResult(false);
        Assert.True((await first).IsError);
        Assert.True((await second).IsError);
        Assert.Equal(1, fake.Count("Subscribe"));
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
        using var s4 = bus.Subscribe<DysonRemoteMetaHudEvent>(scope, e => { lock (events) events.Add(e); }).Value;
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
                    && events.OfType<DysonRemoteScratchEvent>().Any()
                    && events.OfType<DysonRemoteMetaHudEvent>().Any(e => e.Hud is null);
        }, TimeSpan.FromSeconds(10)), "panel lists and the (empty) HUD republished");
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

    [Fact]
    public async Task MetaHudChanged_publishes_the_surface_and_a_null_payload_clears_it()
    {
        var fake = new FakeChannel();
        var peerId = Guid.NewGuid();
        using var bus = new DysonMessageBus();
        var seen = new List<DysonRemoteMetaHud?>();
        using var sub = bus.Subscribe<DysonRemoteMetaHudEvent>(DysonBusScopes.RemotePeer(peerId), e => { lock (seen) seen.Add(e.Hud); }).Value;
        await using var machine = NewMachine(fake, bus, peerId);
        await using var meta = (await machine.OpenMetaAsync(Guid.NewGuid())).Value;

        var turnId = Guid.NewGuid();
        var wire = new System.Text.Json.Nodes.JsonObject
        {
            ["surfaceId"] = DysonMetaHud.SurfaceId,
            ["dataModel"] = new System.Text.Json.Nodes.JsonObject(),
            ["revision"] = 1,
            ["lastError"] = "boom",
            ["components"] = new System.Text.Json.Nodes.JsonArray(),
        };
        await fake.Push("MetaHudChanged", fake.SessionId, new MetaHudDto(turnId, wire));
        await fake.Push("MetaHudChanged", fake.SessionId, null);

        lock (seen)
        {
            Assert.Equal(2, seen.Count);
            Assert.Equal(turnId, seen[0]?.TurnId);
            Assert.Equal(DysonMetaHud.SurfaceId, seen[0]?.Surface.SurfaceId);
            Assert.Null(seen[1]);
        }
    }
}
