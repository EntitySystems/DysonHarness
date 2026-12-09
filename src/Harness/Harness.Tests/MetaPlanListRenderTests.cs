using DysonHarness;
using Harness.UI.Components.Meta;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;

namespace Harness.Tests;

/// <summary>Static-HTML render of <see cref="MetaPlanList"/> through the real Blazor <see cref="HtmlRenderer"/> (no browser).</summary>
public class MetaPlanListRenderTests
{
    [Fact]
    public async Task Each_plan_row_shows_its_id_pill()
    {
        IReadOnlyList<PlanDto> plans =
        [
            new(480, "Show plan ids", nameof(DysonPlanStatus.Building), DateTime.UtcNow, null, null),
            new(7, "Older plan", nameof(DysonPlanStatus.Draft), DateTime.UtcNow, null, null),
        ];

        var html = await RenderAsync(plans);

        // Scoped CSS puts a b-xxxx attribute between the title and the text, so check them separately.
        Assert.Contains("title=\"Plan ID 480\"", html);
        Assert.Contains(">#480</span>", html);
        Assert.Contains("title=\"Plan ID 7\"", html);
        Assert.Contains(">#7</span>", html);
        Assert.Contains("meta-plan-row__id", html);
    }

    private static async Task<string> RenderAsync(IReadOnlyList<PlanDto> plans)
    {
        // MetaPlanList hosts a DysonTransition (injects IJSRuntime) for the archived-row menu; it never calls JS while closed.
        await using var provider = new ServiceCollection().AddSingleton<IJSRuntime, NoJs>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<MetaPlanList>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Items"] = plans,
            }));
            return output.ToHtmlString();
        });
    }

    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            ValueTask.FromResult(default(TValue)!);
    }
}
