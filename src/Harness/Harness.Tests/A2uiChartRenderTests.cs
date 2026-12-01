using DysonHarness;
using Harness.UI.Components.Meta.A2ui;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Harness.Tests;

/// <summary>
/// Static-HTML render smoke through the real Blazor <see cref="HtmlRenderer"/> and <see cref="A2uiSurfaceView"/>: each of the
/// seven chart components yields an inline SVG, empty data falls back to the "No data" text. This is not a browser check.
/// </summary>
public class A2uiChartRenderTests
{
    private static async Task<string> RenderAsync(string component)
    {
        var parsed = DysonA2uiValidator.Parse(DysonA2uiValidatorTests.Create("{\"id\":\"root\"," + component + "}", "", "smoke"));
        Assert.True(parsed.IsSuccess, parsed.IsError ? parsed.Error.ToWireJson() : null);
        var applied = DysonA2uiSurfaces.Apply(null, null, parsed.Value);
        Assert.True(applied.IsSuccess);

        // The surface view needs the whole host (DI); the chart only reads the view's surface and local model, so a plain view instance is enough.
        var view = new A2uiSurfaceView { Surface = applied.Value! };
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var output = await renderer.RenderComponentAsync<A2uiChart>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["View"] = view,
                ["Id"] = "root",
                ["Component"] = applied.Value!.Components["root"],
            }));
            return output.ToHtmlString();
        });
    }

    public static TheoryData<string, string> Charts() => new()
    {
        { "Chart", "\"component\":\"Chart\",\"chartType\":\"line\",\"xKey\":\"k\",\"series\":[\"v\"],\"data\":[{\"k\":\"a\",\"v\":1},{\"k\":\"b\",\"v\":3}]" },
        { "BarChart", "\"component\":\"BarChart\",\"layout\":\"horizontal\",\"data\":[{\"x\":\"a\",\"y\":1},{\"x\":\"b\",\"y\":3}]" },
        { "LineChart", "\"component\":\"LineChart\",\"data\":[{\"x\":\"a\",\"y\":1},{\"x\":\"b\",\"y\":3}]" },
        { "AreaChart", "\"component\":\"AreaChart\",\"stacked\":true,\"data\":[{\"x\":\"a\",\"y\":1,\"series\":\"s\"},{\"x\":\"b\",\"y\":3,\"series\":\"s\"}]" },
        { "PieChart", "\"component\":\"PieChart\",\"data\":[{\"label\":\"a\",\"value\":1},{\"label\":\"b\",\"value\":3}]" },
        { "Sparkline", "\"component\":\"Sparkline\",\"data\":[{\"x\":\"a\",\"y\":1},{\"x\":\"b\",\"y\":3}]" },
        { "Gauge", "\"component\":\"Gauge\",\"value\":40,\"max\":100" },
    };

    [Theory]
    [MemberData(nameof(Charts))]
    public async Task Each_chart_component_renders_a_real_svg_with_data(string name, string component)
    {
        var html = await RenderAsync(component);
        Assert.Contains("<svg", html);
        Assert.Contains("a2ui-chart__svg", html);
        Assert.Contains("role=\"img\"", html);
        Assert.DoesNotContain("No data", html);
        Assert.Contains(name switch { "Gauge" => "a2ui-chart__track", "BarChart" => "<rect", _ => "<path" }, html);
        // The screen-reader data table is present for every kind (Sparkline included).
        Assert.Contains("a2ui-chart__table", html);
    }

    [Theory]
    [InlineData("\"component\":\"BarChart\",\"data\":[]")]
    [InlineData("\"component\":\"LineChart\",\"data\":[{\"x\":\"a\",\"y\":\"NaN\"}]")]
    [InlineData("\"component\":\"PieChart\",\"data\":[{\"label\":\"a\",\"value\":0}]")]
    [InlineData("\"component\":\"Sparkline\",\"data\":[]")]
    [InlineData("\"component\":\"Gauge\",\"value\":{\"@path\":\"/missing\"}")]
    public async Task Empty_data_falls_back_to_the_no_data_text_without_an_svg(string component)
    {
        var html = await RenderAsync(component);
        Assert.Contains("No data", html);
        Assert.DoesNotContain("<svg", html);
    }

    [Fact]
    public async Task Single_row_sparkline_shows_its_dot_and_names_itself_for_screen_readers()
    {
        var html = await RenderAsync("\"component\":\"Sparkline\",\"data\":[{\"x\":\"Mon\",\"y\":4}]");
        Assert.Contains("<circle", html);
        Assert.Contains("aria-label=\"Sparkline: 1 point, from 4 to 4, last Mon: 4\"", html);
        Assert.Contains("Mon</th>", html);
    }

    [Fact]
    public async Task Ignored_value_note_renders_for_pies()
    {
        var html = await RenderAsync("\"component\":\"PieChart\",\"data\":[{\"label\":\"a\",\"value\":2},{\"label\":\"b\",\"value\":-1}]");
        Assert.Contains("1 value ignored (not a finite number above zero)", html);
    }
}
