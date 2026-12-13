using System.Text.Json.Nodes;
using DysonHarness;

namespace Harness.Tests;

/// <summary>C46 desktop presence: any fresh focused circuit means active; events only on transitions.</summary>
public class DysonDesktopPresenceTests
{
    private static (DysonDesktopPresence Presence, DysonManualClock Clock, List<bool> Events) Rig()
    {
        var clock = new DysonManualClock(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var presence = new DysonDesktopPresence(clock);
        var events = new List<bool>();
        presence.Changed += events.Add;
        return (presence, clock, events);
    }

    [Fact]
    public void Starts_inactive_and_focus_toggles_with_one_event_per_transition()
    {
        var (presence, _, events) = Rig();
        using var _ = presence;
        Assert.False(presence.IsActive);

        presence.Report("a", true);
        presence.Report("a", true);
        presence.Report("b", true);
        Assert.True(presence.IsActive);
        Assert.Equal([true], events);

        presence.Report("a", false);
        Assert.True(presence.IsActive);
        presence.Remove("b");
        Assert.False(presence.IsActive);
        Assert.Equal([true, false], events);

        presence.Remove("b");
        presence.Report("zz", false);
        Assert.Equal([true, false], events);
    }

    [Fact]
    public void Stale_circuit_ages_out_on_sweep_but_a_heartbeat_keeps_it()
    {
        var (presence, clock, events) = Rig();
        using var _ = presence;
        presence.Report("a", true);

        clock.Now += DysonDesktopPresence.Ttl - TimeSpan.FromSeconds(1);
        presence.Sweep();
        Assert.True(presence.IsActive);

        presence.Report("a", true); // heartbeat
        clock.Now += DysonDesktopPresence.Ttl - TimeSpan.FromSeconds(1);
        presence.Sweep();
        Assert.True(presence.IsActive);
        Assert.Equal([true], events);

        clock.Now += TimeSpan.FromSeconds(2);
        presence.Sweep();
        Assert.False(presence.IsActive);
        Assert.Equal([true, false], events);
    }

    [Fact]
    public void Stale_circuit_does_not_hide_a_fresh_one()
    {
        var (presence, clock, events) = Rig();
        using var _ = presence;
        presence.Report("old", true);
        clock.Now += DysonDesktopPresence.Ttl + TimeSpan.FromSeconds(1);
        presence.Report("new", true);

        Assert.True(presence.IsActive);
        Assert.Equal([true], events);
    }

    [Fact]
    public void Fixture_is_a_single_bool()
    {
        var node = DysonRemoteToolCallsTests.Parse("hub-event-desktop-active.json").AsArray();
        Assert.Single(node);
        Assert.IsType<bool>(node[0]!.AsValue().GetValue<bool>());
    }
}
