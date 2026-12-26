using System.Globalization;
using System.Text.Json.Nodes;

using DysonHarness;

namespace Harness.Tests;

/// <summary>Chart completion: plotted-field caps, isolated points, notes, bars, gauge, pie shapes, legends, invalid input.</summary>
public class DysonA2uiChartEdgeTests
{
    private static JsonArray Rows(string json) => (JsonArray)JsonNode.Parse(json)!;

    private static JsonObject Comp(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static DysonA2uiChartGeometry Geo(string component, string model = "{}") =>
        DysonA2uiChartGeometry.FromComponent(Comp(component), JsonNode.Parse(model)!, "");

    private static string Wide(int rows, int numericColumns, bool numericX = false)
    {
        var items = Enumerable.Range(0, rows).Select(i =>
        {
            var x = numericX ? $"\"k\":{2000 + i}" : $"\"k\":\"r{i}\"";
            var cols = string.Join(",", Enumerable.Range(0, numericColumns).Select(c => $"\"c{c}\":{i + c}"));
            return "{" + x + "," + cols + "}";
        });
        return "[" + string.Join(",", items) + "]";
    }

    private static Result<IReadOnlyList<DysonA2uiMessage>, DysonA2uiError> Parse(string component) =>
        DysonA2uiValidator.Parse(DysonA2uiValidatorTests.Create("{\"id\":\"root\"," + component + "}", "", "s1"));

    // ---- (1) caps count plotted fields ----

    [Fact]
    public void Cap_counts_only_the_selected_series_not_every_numeric_column()
    {
        // 400 rows x 6 numeric columns = 2400 points if all are counted; 2 selected series = 800.
        var data = Wide(400, 6);
        var first = Parse($"\"component\":\"Chart\",\"xKey\":\"k\",\"series\":[\"c0\",\"c1\"],\"data\":{data}");
        Assert.True(first.IsSuccess, first.IsError ? first.Error.ToWireJson() : null);
        Assert.True(Parse($"\"component\":\"Chart\",\"chartType\":\"area\",\"xKey\":\"k\",\"series\":[{{\"key\":\"c0\"}},{{\"key\":\"c1\",\"label\":\"B\"}}],\"data\":{data}").IsSuccess);
        Assert.Null(DysonA2uiChart.CapViolation(Rows(data), "k", [("c0", "c0"), ("c1", "c1")]));
    }

    [Fact]
    public void Cap_excludes_a_numeric_xKey_and_still_rejects_real_overflow()
    {
        // numeric year + 5 columns x 400 rows = exactly 2000 plotted points (2400 if the xKey were counted).
        Assert.True(Parse($"\"component\":\"Chart\",\"chartType\":\"line\",\"xKey\":\"k\",\"data\":{Wide(400, 5, numericX: true)}").IsSuccess);

        // 6 numeric columns without a selection = 2400 plotted points: over the total cap at row 333.
        var total = Parse($"\"component\":\"Chart\",\"xKey\":\"k\",\"data\":{Wide(400, 6)}");
        Assert.True(total.IsError);
        Assert.Equal("/messages/0/createSurface/components/0/data/333", total.Error.Path);

        // per-series cap: 501 rows of one series.
        var rows = Parse($"\"component\":\"BarChart\",\"data\":{Wide(501, 1)}");
        Assert.True(rows.IsError);
        Assert.Equal("/messages/0/createSurface/components/0/data/500", rows.Error.Path);
    }

    [Fact]
    public void Cap_does_not_treat_a_bound_series_selector_as_literal()
    {
        // The selection is only known at render time, so the literal check is skipped (render truncates).
        Assert.True(Parse($"\"component\":\"Chart\",\"xKey\":\"k\",\"series\":{{\"@path\":\"/s\"}},\"data\":{Wide(400, 6)}").IsSuccess);
        Assert.True(Parse("\"component\":\"Chart\",\"data\":{\"@path\":\"/d\"}").IsSuccess);
    }

    [Fact]
    public void Cap_ignores_non_numeric_and_missing_cells_and_pie_uses_the_slice_limit()
    {
        Assert.Null(DysonA2uiChart.CapViolation(Rows("""[{"k":"a","v":"NaN"},{"k":"b"},{"k":"c","v":1}]"""), "k", [("v", "v")]));
        Assert.True(Parse($"\"component\":\"PieChart\",\"data\":{Wide(24, 1)}").IsSuccess);
    }

    // ---- (2) isolated points, notes, sparkline ----

    [Fact]
    public void Single_row_line_area_and_sparkline_draw_a_visible_dot()
    {
        foreach (var kind in new[] { DysonA2uiChartKind.Line, DysonA2uiChartKind.Area, DysonA2uiChartKind.Sparkline })
        {
            var geo = DysonA2uiChartGeometry.Build(
                DysonA2uiChart.Normalize(Rows("""[{"x":"a","y":5}]""")), new DysonA2uiChartOptions(kind));
            var dot = Assert.Single(geo.Dots);
            Assert.Contains("a: 5", dot.Title);
        }
    }

    [Fact]
    public void Gaps_separate_runs_and_isolated_points_get_dots_without_connecting_lines()
    {
        // series v: 1, gap, 3, 4, gap, 6 -> run [a], run [c,d], run [f]; w always present.
        var data = DysonA2uiChart.Normalize(
            Rows("""[{"m":"a","v":1,"w":9},{"m":"b","w":9},{"m":"c","v":3,"w":9},{"m":"d","v":4,"w":9},{"m":"e","w":9},{"m":"f","v":6,"w":9}]"""),
            "m", [("v", "v"), ("w", "w")]);
        var geo = DysonA2uiChartGeometry.Build(data, new DysonA2uiChartOptions(DysonA2uiChartKind.Line));
        var v = geo.Paths[0];
        Assert.Equal(3, v.D.Split('M', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(1, v.D.Count(ch => ch == 'L'));
        Assert.Equal(2, geo.Dots.Count(d => d.Series == 0));
        Assert.DoesNotContain(geo.Dots, d => d.Series == 1);

        var area = DysonA2uiChartGeometry.Build(data, new DysonA2uiChartOptions(DysonA2uiChartKind.Area));
        Assert.Equal(3, area.Paths[0].FillD!.Split('M', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(2, area.Dots.Count(d => d.Series == 0));
    }

    [Fact]
    public void Show_dots_does_not_duplicate_isolated_dots()
    {
        var geo = DysonA2uiChartGeometry.Build(
            DysonA2uiChart.Normalize(Rows("""[{"x":"a","y":5}]""")), new DysonA2uiChartOptions(DysonA2uiChartKind.Line, ShowDots: true));
        Assert.Single(geo.Dots);
        Assert.Empty(DysonA2uiChartGeometry.Build(
            DysonA2uiChart.Normalize(Rows("""[{"x":"a","y":1},{"x":"b","y":2}]""")), new DysonA2uiChartOptions(DysonA2uiChartKind.Line)).Dots);
    }

    [Fact]
    public void Sparkline_has_a_text_description_and_other_kinds_do_not()
    {
        var data = DysonA2uiChart.Normalize(Rows("""[{"x":"Mon","y":2},{"x":"Tue","y":8},{"x":"Wed","y":5}]"""));
        var spark = DysonA2uiChartGeometry.Build(data, new DysonA2uiChartOptions(DysonA2uiChartKind.Sparkline));
        Assert.Equal("3 points, from 2 to 8, last Wed: 5", spark.Description);
        Assert.Null(DysonA2uiChartGeometry.Build(data, new DysonA2uiChartOptions(DysonA2uiChartKind.Line)).Description);
        Assert.Equal(3, spark.TableRows.Count);
    }

    [Fact]
    public void Pie_ignored_note_names_non_positive_values_and_cartesian_note_does_not()
    {
        var pie = Geo("""{"component":"PieChart","data":[{"label":"a","value":5},{"label":"b","value":0},{"label":"c","value":-2},{"label":"d","value":"NaN"}]}""");
        Assert.Equal(3, pie.Dropped);
        Assert.Equal("3 values ignored (not a finite number above zero)", pie.IgnoredNote);

        var line = Geo("""{"component":"LineChart","data":[{"x":"a","y":1},{"x":"b","y":"NaN"}]}""");
        Assert.Equal("1 value ignored (not a finite number)", line.IgnoredNote);
        Assert.Null(Geo("""{"component":"LineChart","data":[{"x":"a","y":1}]}""").IgnoredNote);
    }

    [Fact]
    public void Truncation_notes_say_what_was_cut()
    {
        var slices = string.Join(",", Enumerable.Range(0, 30).Select(i => $"{{\"label\":\"s{i}\",\"value\":1}}"));
        var pie = Geo($"{{\"component\":\"PieChart\",\"data\":[{slices}]}}");
        Assert.True(pie.Truncated);
        Assert.Equal("only the first 24 slices were read", pie.TruncationNote);
        Assert.Equal(24, pie.Arcs.Count);

        // 10 series over the 8-series limit: not "first N points".
        var wide = Geo($"{{\"component\":\"BarChart\",\"xKey\":\"k\",\"data\":{{\"@path\":\"/d\"}}}}", $"{{\"d\":{Wide(3, 10)}}}");
        Assert.True(wide.Truncated);
        Assert.DoesNotContain("first", wide.TruncationNote);
        Assert.Contains("8 series", wide.TruncationNote);

        // Bound data over the per-series cap shows the point note.
        var tall = Geo("""{"component":"LineChart","xKey":"k","data":{"@path":"/d"}}""", $"{{\"d\":{Wide(520, 1)}}}");
        Assert.Equal("showing first 500 points", tall.TruncationNote);
    }

    // ---- (4) material holes ----

    [Fact]
    public void Duplicate_category_and_series_keeps_the_last_value()
    {
        var data = DysonA2uiChart.Normalize(Rows("""[{"x":"a","y":1},{"x":"b","y":2},{"x":"a","y":9}]"""));
        Assert.Equal(["a", "b"], data.Categories);
        Assert.Equal(new double?[] { 9, 2 }, data.Series[0].Values);
    }

    [Fact]
    public void Horizontal_bars_grow_along_x_with_category_labels_on_the_left()
    {
        var geo = Geo("""{"component":"BarChart","layout":"horizontal","data":[{"x":"alpha","y":10},{"x":"beta","y":20}]}""");
        Assert.Equal(2, geo.Rects.Count);
        var a = double.Parse(geo.Rects[0].Width, CultureInfo.InvariantCulture);
        var b = double.Parse(geo.Rects[1].Width, CultureInfo.InvariantCulture);
        Assert.True(b > a && a > 0);
        Assert.Equal(geo.Rects[0].X, geo.Rects[1].X);
        Assert.Contains(geo.Labels, l => l.Text == "alpha" && l.Anchor == "end");
        Assert.Contains(geo.Labels, l => l.Anchor == "middle");
    }

    [Fact]
    public void Stacked_bars_sit_on_top_of_each_other_and_unstacked_bars_sit_side_by_side()
    {
        const string rows = """[{"x":"a","y":3,"series":"s1"},{"x":"a","y":4,"series":"s2"}]""";
        var stacked = Geo($"{{\"component\":\"BarChart\",\"stacked\":true,\"data\":{rows}}}");
        var s1 = stacked.Rects[0];
        var s2 = stacked.Rects[1];
        Assert.Equal(s1.X, s2.X);
        var top1 = double.Parse(s1.Y, CultureInfo.InvariantCulture);
        var bottom2 = double.Parse(s2.Y, CultureInfo.InvariantCulture) + double.Parse(s2.Height, CultureInfo.InvariantCulture);
        Assert.Equal(top1, bottom2, 1);

        var grouped = Geo($"{{\"component\":\"BarChart\",\"data\":{rows}}}");
        Assert.NotEqual(grouped.Rects[0].X, grouped.Rects[1].X);
    }

    [Fact]
    public void Bound_gauge_resolves_value_clamps_the_arc_and_keeps_the_raw_label()
    {
        var bound = Geo("""{"component":"Gauge","value":{"@path":"/v"},"min":0,"max":50,"format":"percent"}""", """{"v":25}""");
        Assert.Equal("25%", bound.CenterText);
        Assert.False(string.IsNullOrEmpty(bound.ValueD));

        var over = Geo("""{"component":"Gauge","value":150,"max":100}""");
        var full = Geo("""{"component":"Gauge","value":100,"max":100}""");
        Assert.Equal("150", over.CenterText);
        Assert.Equal(full.ValueD, over.ValueD);
        Assert.Equal("", Geo("""{"component":"Gauge","value":-5,"max":100}""").ValueD);
        Assert.Equal("-5", Geo("""{"component":"Gauge","value":-5,"max":100}""").CenterText);

        Assert.True(Geo("""{"component":"Gauge","value":{"@path":"/missing"}}""").IsEmpty);
    }

    [Fact]
    public void Gauge_with_an_invalid_range_falls_back_to_a_one_wide_range()
    {
        var inverted = DysonA2uiChartGeometry.BuildGauge(5, 10, 10, null, null, null);
        Assert.Contains(inverted.Labels, l => l.Text == "11");
        var fallback = Geo("""{"component":"Gauge","value":50,"min":80,"max":20}""");
        Assert.Contains(fallback.Labels, l => l.Text == "81");
    }

    [Fact]
    public void Percent_values_are_not_scaled()
    {
        Assert.Equal("0.5%", Geo("""{"component":"Gauge","value":0.5,"format":"percent"}""").CenterText);
        Assert.Equal("50%", Geo("""{"component":"Gauge","value":50,"format":"percent"}""").CenterText);
    }

    [Fact]
    public void Standard_shape_pie_and_donut_read_xKey_and_the_first_series()
    {
        const string rows = """[{"k":"a","v":3,"w":100},{"k":"b","v":1,"w":100}]""";
        foreach (var type in new[] { "pie", "donut" })
        {
            var geo = Geo($"{{\"component\":\"Chart\",\"chartType\":\"{type}\",\"xKey\":\"k\",\"series\":[\"v\"],\"data\":{rows}}}");
            Assert.Equal(type == "pie" ? DysonA2uiChartKind.Pie : DysonA2uiChartKind.Donut, geo.Kind);
            Assert.Equal(2, geo.Arcs.Count);
            Assert.Equal(270, geo.Arcs[0].Degrees, 6);
        }

        // no series: the first numeric field other than the label.
        Assert.Equal(270, Geo($"{{\"component\":\"PieChart\",\"xKey\":\"k\",\"data\":{rows}}}").Arcs[0].Degrees, 6);
    }

    [Fact]
    public void Positive_numeric_innerRadius_turns_a_pie_into_a_donut_whatever_the_value()
    {
        const string rows = """[{"label":"a","value":1},{"label":"b","value":2}]""";
        Assert.Equal(DysonA2uiChartKind.Donut, Geo($"{{\"component\":\"PieChart\",\"innerRadius\":40,\"data\":{rows}}}").Kind);
        Assert.Equal(DysonA2uiChartKind.Donut, Geo($"{{\"component\":\"Chart\",\"chartType\":\"pie\",\"innerRadius\":1,\"data\":{rows}}}").Kind);
        Assert.Equal(DysonA2uiChartKind.Pie, Geo($"{{\"component\":\"PieChart\",\"innerRadius\":0,\"data\":{rows}}}").Kind);
        Assert.Equal(DysonA2uiChartKind.Pie, Geo($"{{\"component\":\"PieChart\",\"innerRadius\":\"big\",\"data\":{rows}}}").Kind);
    }

    [Fact]
    public void Legend_is_automatic_for_multiple_series_and_pies_and_showLegend_overrides_it()
    {
        const string two = """[{"x":"a","y":1,"series":"s1"},{"x":"a","y":2,"series":"s2"}]""";
        const string one = """[{"x":"a","y":1},{"x":"b","y":2}]""";
        Assert.True(Geo($"{{\"component\":\"LineChart\",\"data\":{two}}}").ShowLegend);
        Assert.False(Geo($"{{\"component\":\"LineChart\",\"data\":{one}}}").ShowLegend);
        Assert.True(Geo($"{{\"component\":\"LineChart\",\"showLegend\":true,\"data\":{one}}}").ShowLegend);
        Assert.False(Geo($"{{\"component\":\"LineChart\",\"showLegend\":false,\"data\":{two}}}").ShowLegend);
        Assert.False(Geo($"{{\"component\":\"Sparkline\",\"showLegend\":true,\"data\":{two}}}").ShowLegend);

        const string slices = """[{"label":"a","value":1},{"label":"b","value":2}]""";
        var pie = Geo($"{{\"component\":\"PieChart\",\"data\":{slices}}}");
        Assert.True(pie.ShowLegend);
        Assert.Equal(["a", "b"], pie.Legend.Select(l => l.Label));
        Assert.False(Geo($"{{\"component\":\"PieChart\",\"showLegend\":false,\"data\":{slices}}}").ShowLegend);
    }

    [Fact]
    public void Invalid_or_missing_input_gives_the_no_data_state_and_never_throws()
    {
        foreach (var json in new[]
        {
            """{"component":"BarChart"}""",
            """{"component":"BarChart","data":"oops"}""",
            """{"component":"LineChart","data":[1,2,"x",null]}""",
            """{"component":"PieChart","data":[{"label":"a","value":"NaN"}]}""",
            """{"component":"Sparkline","data":{"@path":"/nowhere"}}""",
            """{"component":"Gauge"}""",
        })
        {
            var geo = Geo(json);
            Assert.True(geo.IsEmpty, json);
            Assert.Equal("No data", geo.Message);
            Assert.Empty(geo.Paths);
            Assert.Empty(geo.Rects);
            Assert.Empty(geo.Arcs);
            Assert.Empty(geo.Dots);
        }

        Assert.True(Geo("""{"component":"NotAChart"}""").IsEmpty);
    }

    [Fact]
    public void Blank_xKey_is_treated_as_absent_like_the_render_does()
    {
        // 3 playground series x 400 points = 1200 valid points; a blank xKey must not switch to the standard shape.
        var rows = string.Join(",", Enumerable.Range(0, 1200).Select(i => $"{{\"x\":{i % 400},\"y\":{i},\"series\":\"s{i / 400}\"}}"));
        Assert.True(Parse($"\"component\":\"Chart\",\"data\":[{rows}]").IsSuccess);
        Assert.True(Parse($"\"component\":\"Chart\",\"xKey\":\"\",\"data\":[{rows}]").IsSuccess);
        Assert.True(Parse($"\"component\":\"Chart\",\"xKey\":\"   \",\"data\":[{rows}]").IsSuccess);
    }

    [Fact]
    public void Sparse_rows_that_plot_few_points_are_not_over_the_cap()
    {
        // 2100 rows but only 100 carry a value: 100 points plotted.
        var rows = string.Join(",", Enumerable.Range(0, 2100).Select(i => i < 100 ? $"{{\"k\":\"r{i}\",\"v\":{i}}}" : $"{{\"k\":\"r{i}\"}}"));
        Assert.True(Parse($"\"component\":\"Chart\",\"xKey\":\"k\",\"series\":[\"v\"],\"data\":[{rows}]").IsSuccess);
    }

    [Fact]
    public void Series_list_over_eight_is_rejected_by_the_schema()
    {
        // The Props schema limits the series list to 8 (the literal point check is not what fails here).
        var nine = string.Join(",", Enumerable.Range(0, 9).Select(c => $"\"c{c}\""));
        Assert.True(Parse($"\"component\":\"Chart\",\"xKey\":\"k\",\"series\":[{nine}],\"data\":{Wide(3, 9)}").IsError);
    }
}
