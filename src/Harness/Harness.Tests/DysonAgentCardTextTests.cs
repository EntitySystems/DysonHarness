using DysonHarness;

namespace Harness.Tests;

public class DysonAgentCardTextTests
{
    private static AgentNodeDto Node(
        string status = "Active",
        bool running = true,
        string mode = "Drone",
        string? title = "Fix it",
        int subagentId = 3,
        string? model = null,
        string? activity = null,
        int? done = null,
        int? total = null) =>
        new(Guid.NewGuid(), subagentId, mode, title, status, running, model, activity, done, total, []);

    [Fact]
    public void Cue_maps_every_session_status()
    {
        foreach (var status in Enum.GetValues<DysonSessionStatus>())
        {
            var expected = status switch
            {
                DysonSessionStatus.Active => DysonAgentCue.Running,
                DysonSessionStatus.Completed => DysonAgentCue.Completed,
                DysonSessionStatus.Failed => DysonAgentCue.Failed,
                DysonSessionStatus.Blocked => DysonAgentCue.Blocked,
                DysonSessionStatus.Stopped => DysonAgentCue.Stopped,
                DysonSessionStatus.Interrupted => DysonAgentCue.Interrupted,
                _ => DysonAgentCue.Unknown,
            };
            Assert.Equal(expected, DysonAgentCardText.Cue(status, false));
            Assert.Equal(expected, DysonAgentCardText.Cue(status.ToString().ToUpperInvariant(), false));
            Assert.NotEqual(DysonAgentCue.Unknown, expected);
        }
    }

    [Fact]
    public void Cue_unknown_blank_and_running_override()
    {
        Assert.Equal(DysonAgentCue.Unknown, DysonAgentCardText.Cue("Paused", false));
        Assert.Equal(DysonAgentCue.Unknown, DysonAgentCardText.Cue("  ", false));
        Assert.Equal(DysonAgentCue.Unknown, DysonAgentCardText.Cue((string?)null, false));
        Assert.Equal(DysonAgentCue.Running, DysonAgentCardText.Cue("Completed", true));
        Assert.Equal(DysonAgentCue.Running, DysonAgentCardText.Cue(DysonSessionStatus.Failed, true));
        Assert.Equal(DysonAgentCue.Running, DysonAgentCardText.Cue((string?)null, true));
    }

    [Fact]
    public void CueToken_and_StatusLabel_cover_every_cue()
    {
        (DysonAgentCue Cue, string Token, string Label)[] rows =
        [
            (DysonAgentCue.Running, "running", "Running"),
            (DysonAgentCue.Completed, "completed", "Done"),
            (DysonAgentCue.Failed, "failed", "Failed"),
            (DysonAgentCue.Blocked, "blocked", "Blocked"),
            (DysonAgentCue.Stopped, "stopped", "Stopped"),
            (DysonAgentCue.Interrupted, "interrupted", "Interrupted"),
            (DysonAgentCue.Unknown, "unknown", "Unknown"),
        ];
        foreach (var (cue, token, label) in rows)
        {
            Assert.Equal(token, DysonAgentCardText.CueToken(cue));
            Assert.Equal(label, DysonAgentCardText.StatusLabel(cue));
        }

        Assert.Equal("Paused", DysonAgentCardText.StatusLabel(DysonAgentCue.Unknown, "  Paused "));
        Assert.Equal("Unknown", DysonAgentCardText.StatusLabel(DysonAgentCue.Unknown, " "));
        Assert.Equal("Done", DysonAgentCardText.StatusLabel(DysonAgentCue.Completed, "Completed"));
    }

    [Fact]
    public void ModeLabel_maps_known_modes_splits_pascal_case_and_defaults()
    {
        foreach (var mode in DysonAgentModes.BuiltIns)
            Assert.Equal(mode, DysonAgentCardText.ModeLabel(mode));

        Assert.Equal("Meta Agent Drone", DysonAgentCardText.ModeLabel(DysonAgentModes.MetaAgentDrone));
        Assert.Equal("Bug Review", DysonAgentCardText.ModeLabel(DysonAgentModes.BugReview));
        Assert.Equal("Security Review", DysonAgentCardText.ModeLabel(DysonAgentModes.SecurityReview));
        Assert.Equal("Meta Agent Drone", DysonAgentCardText.ModeLabel("MetaAgentDrone"));
        Assert.Equal("Bug Review", DysonAgentCardText.ModeLabel("BugReview"));
        Assert.Equal("Drone", DysonAgentCardText.ModeLabel(" Drone "));
        Assert.Equal("my-agent", DysonAgentCardText.ModeLabel("my-agent"));
        Assert.Equal("Agent", DysonAgentCardText.ModeLabel(null));
        Assert.Equal("Agent", DysonAgentCardText.ModeLabel("  "));
    }

    [Fact]
    public void DisplayTitle_trims_or_falls_back_to_mode()
    {
        Assert.Equal("Hello", DysonAgentCardText.DisplayTitle("  Hello ", "Drone"));
        Assert.Equal("Bug Review", DysonAgentCardText.DisplayTitle(null, "BugReview"));
        Assert.Equal("Explore", DysonAgentCardText.DisplayTitle(" ", "Explore"));
        Assert.Equal("Agent", DysonAgentCardText.DisplayTitle(null, null));
    }

    [Fact]
    public void Todo_text_edge_cases()
    {
        Assert.Null(DysonAgentCardText.TodoShort(null, null));
        Assert.Null(DysonAgentCardText.TodoShort(1, null));
        Assert.Null(DysonAgentCardText.TodoShort(0, 0));
        Assert.Null(DysonAgentCardText.TodoShort(1, -1));
        Assert.Equal("2/5", DysonAgentCardText.TodoShort(2, 5));
        Assert.Equal("0/5", DysonAgentCardText.TodoShort(null, 5));
        Assert.Equal("5/5", DysonAgentCardText.TodoShort(9, 5));

        Assert.Null(DysonAgentCardText.TodoAccessible(null, null));
        Assert.Null(DysonAgentCardText.TodoAccessible(0, 0));
        Assert.Equal("2 of 5 tasks complete", DysonAgentCardText.TodoAccessible(2, 5));
        Assert.Equal("0 of 1 tasks complete", DysonAgentCardText.TodoAccessible(0, 1));
    }

    [Fact]
    public void MetaLine_uses_friendly_mode_and_status()
    {
        Assert.Equal("Drone · Running", DysonAgentCardText.MetaLine(Node()));
        Assert.Equal(
            "Meta Agent Drone · Done",
            DysonAgentCardText.MetaLine(Node("Completed", false, DysonAgentModes.MetaAgentDrone)));
        Assert.Equal("Drone · Paused", DysonAgentCardText.MetaLine(Node("Paused", false)));
    }

    [Fact]
    public void AccessibleName_joins_present_parts_only()
    {
        Assert.Equal("Fix it #3, Drone, Running", DysonAgentCardText.AccessibleName(Node()));

        var full = Node(model: "m1", activity: "  Editing X ", done: 2, total: 5);
        Assert.Equal(
            "Fix it #3, Drone, Running, 2 of 5 tasks complete, Editing X, m1",
            DysonAgentCardText.AccessibleName(full));

        Assert.Equal("Drone #4, Drone, Failed", DysonAgentCardText.AccessibleName(Node("Failed", false, title: null, subagentId: 4)));
        Assert.Equal("Fix it, Drone, Blocked", DysonAgentCardText.AccessibleName(Node("Blocked", false, subagentId: 0)));
    }

    [Fact]
    public void AccessibleName_hides_model_equal_to_parent()
    {
        var node = Node(model: "m1");
        Assert.Equal("Fix it #3, Drone, Running", DysonAgentCardText.AccessibleName(node, "m1"));
        Assert.Equal("Fix it #3, Drone, Running, m1", DysonAgentCardText.AccessibleName(node, "m2"));
        Assert.Equal("Fix it #3, Drone, Running, m1", DysonAgentCardText.AccessibleName(node, null));
    }

    [Fact]
    public void NestedStatusText_prefers_activity_then_status()
    {
        Assert.Equal("Editing", DysonAgentCardText.NestedStatusText(" Editing ", DysonAgentCue.Running));
        Assert.Equal("Editing", DysonAgentCardText.NestedStatusText("Editing", DysonAgentCue.Failed));
        Assert.Null(DysonAgentCardText.NestedStatusText(null, DysonAgentCue.Running));
        Assert.Null(DysonAgentCardText.NestedStatusText("  ", DysonAgentCue.Running));
        Assert.Equal("Done", DysonAgentCardText.NestedStatusText(null, DysonAgentCue.Completed));
        Assert.Equal("Stopped", DysonAgentCardText.NestedStatusText(" ", DysonAgentCue.Stopped));
        Assert.Equal("Paused", DysonAgentCardText.NestedStatusText(null, DysonAgentCue.Unknown, "Paused"));
    }

    [Fact]
    public void ShowNestedModelLabel_and_CanCancel()
    {
        Assert.False(DysonAgentCardText.ShowNestedModelLabel(null, "p"));
        Assert.False(DysonAgentCardText.ShowNestedModelLabel("  ", "p"));
        Assert.False(DysonAgentCardText.ShowNestedModelLabel("same", "same"));
        Assert.True(DysonAgentCardText.ShowNestedModelLabel("child", "parent"));
        Assert.True(DysonAgentCardText.ShowNestedModelLabel("child", null));
        Assert.True(DysonAgentCardText.ShowNestedModelLabel("Same", "same"));

        foreach (var cue in Enum.GetValues<DysonAgentCue>())
            Assert.Equal(cue == DysonAgentCue.Running, DysonAgentCardText.CanCancel(cue));
    }
}
