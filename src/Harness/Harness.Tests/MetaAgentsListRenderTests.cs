using System.Text.Json;
using DysonHarness;
using Harness.UI.Components.Meta.Agents;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Harness.Tests;

/// <summary>
/// Static-HTML render of the shared Meta agents list through the real Blazor <see cref="HtmlRenderer"/>
/// (C21 fixture and hand-built DTOs). Markup only; not a browser check.
/// </summary>
public class MetaAgentsListRenderTests
{
    private static async Task<string> RenderAsync(IReadOnlyList<AgentNodeDto> agents, Guid? selectedId = null)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<MetaAgentsList>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Agents"] = agents,
                ["SelectedId"] = selectedId,
                ["EmptyHint"] = "Nothing here yet.",
            }));
            return output.ToHtmlString();
        });
    }

    private static IReadOnlyList<AgentNodeDto> FixtureAgents()
    {
        var path = Path.Combine(RepoRoot(), "mobile", "contract-fixtures", "v1", "hub-meta-agents.json");
        var dto = JsonSerializer.Deserialize<MetaAgentsDto>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(dto);
        return dto!.Agents;
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "mobile", "contract-fixtures")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static AgentNodeDto Node(int id, string status, bool running = false, IReadOnlyList<AgentNodeDto>? children = null) =>
        new(Guid.NewGuid(), id, DysonAgentModes.Drone, $"Agent {id}", status, running, null, null, null, null, children ?? []);

    [Fact]
    public async Task Fixture_renders_ids_todo_chip_cue_words_and_no_running_rail()
    {
        var html = await RenderAsync(FixtureAgents());

        Assert.Contains("#3", html);
        Assert.Contains(">2/5<", html);
        Assert.Contains("aria-label=\"2 of 5 tasks complete\"", html);
        Assert.Contains(">Running<", html);
        Assert.Contains(">Done<", html);
        Assert.Contains("data-cue=\"running\"", html);
        Assert.Contains("data-cue=\"completed\"", html);
        Assert.Contains("data-cue=\"failed\"", html);
        // Failed child row with no activity shows the status word.
        Assert.Contains(">Failed<", html);
        Assert.DoesNotContain("data-running", html);
        Assert.DoesNotContain("aria-current", html);
        Assert.DoesNotContain("Show all", html);
    }

    [Fact]
    public async Task Children_render_newest_first()
    {
        var html = await RenderAsync(FixtureAgents());
        // Server order is ascending (#4, #5); the list shows #5 first.
        Assert.True(html.IndexOf("#5", StringComparison.Ordinal) < html.IndexOf("#4", StringComparison.Ordinal));
    }

    [Fact]
    public async Task More_than_three_children_are_capped_with_show_all()
    {
        var children = Enumerable.Range(10, 5).Select(i => Node(i, "Completed")).ToArray();
        var html = await RenderAsync([Node(1, "Active", running: true, children)]);

        Assert.Contains("Show all (5)", html);
        // Newest first: #14, #13, #12 visible; #11 and #10 hidden.
        Assert.Contains("#14", html);
        Assert.Contains("#12", html);
        Assert.DoesNotContain("#11", html);
        Assert.DoesNotContain("#10", html);
    }

    [Fact]
    public async Task Blocked_and_stopped_get_their_own_cue_and_selected_sets_aria_current()
    {
        var blocked = Node(7, "Blocked");
        var html = await RenderAsync([blocked, Node(8, "Stopped")], blocked.Id);

        Assert.Contains("data-cue=\"blocked\"", html);
        Assert.Contains(">Blocked<", html);
        Assert.Contains("data-cue=\"stopped\"", html);
        Assert.Contains(">Stopped<", html);
        Assert.Contains("aria-current=\"true\"", html);
    }

    [Fact]
    public async Task Empty_list_shows_the_host_hint()
    {
        var html = await RenderAsync([]);
        Assert.Contains("No agents yet", html);
        Assert.Contains("Nothing here yet.", html);
    }
}
