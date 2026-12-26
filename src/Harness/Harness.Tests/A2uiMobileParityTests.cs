using System.Text.Json;
using System.Text.Json.Nodes;

using DysonHarness;

using Harness.UI.Components.Meta.A2ui;

namespace Harness.Tests;

/// <summary>
/// A2UI mobile parity guard (rules/rules_a2ui_mobile_parity.md): the shared mobile fixtures and the PARITY.md
/// component matrix must match the engine catalog; binding and chart cases must match the C# behaviour.
/// </summary>
public class A2uiMobileParityTests
{
    private static string Fixtures => Path.Combine(FindRepoRoot(), "mobile", "contract-fixtures", "v1");

    private static JsonNode Load(string file) => JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures, file)))!;

    private static List<string> Strings(JsonNode? array) => array!.AsArray().Select(n => (string)n!).ToList();

    [Fact]
    public void Catalog_fixture_matches_engine_catalog()
    {
        var fx = Load("a2ui-catalog.json");
        Assert.Equal(DysonA2uiCatalog.Components.Keys.Order(StringComparer.Ordinal), Strings(fx["components"]));
        Assert.Equal(DysonA2uiCatalog.KitFunctions.Keys.Order(StringComparer.Ordinal), Strings(fx["functions"]));
        Assert.Equal(A2uiIcons.Names.Order(StringComparer.Ordinal), Strings(fx["icons"]));

        // One fixture prefix per built-in conversation kind, each classified legal with a sample payload.
        var kinds = Strings(fx["funcPrefixes"]).Select(p => DysonBuiltInConversationActions.Classify(p + "1")).ToList();
        Assert.All(kinds, k => Assert.NotNull(k));
        Assert.Equal(Enum.GetValues<DysonBuiltInConversationKind>().Order(), kinds.Select(k => k!.Value.Kind).Order());
    }

    [Fact]
    public void Parity_matrix_has_a_row_per_component()
    {
        var lines = File.ReadAllLines(Path.Combine(FindRepoRoot(), "mobile", "PARITY.md"));
        var start = Array.FindIndex(lines, l => l.StartsWith("## A2UI component matrix", StringComparison.Ordinal));
        Assert.True(start >= 0, "PARITY.md has no '## A2UI component matrix' section");
        var rows = lines.Skip(start + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal))
            .Where(l => l.StartsWith('|') && !l.StartsWith("| Component", StringComparison.Ordinal) && !l.StartsWith("| --", StringComparison.Ordinal))
            .Select(l => l.Trim('|').Split('|').Select(c => c.Trim()).ToList()).ToList();

        Assert.All(rows, r => Assert.True(r.Count >= 6 && r[3].Length > 0, $"matrix row '{r[0]}' needs an Android cell"));
        Assert.Equal(DysonA2uiCatalog.Components.Keys.Order(StringComparer.Ordinal), rows.Select(r => r[0].Trim('`')).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Every_example_validates()
    {
        var examples = Load("a2ui-component-examples.json").AsObject();
        Assert.Equal(DysonA2uiCatalog.Components.Keys.Order(StringComparer.Ordinal), examples.Select(e => e.Key).Order(StringComparer.Ordinal));
        foreach (var (name, node) in examples)
        {
            var create = new JsonObject { ["surfaceId"] = "ex", ["components"] = node!["components"]!.DeepClone(), ["dataModel"] = node["dataModel"]!.DeepClone() };
            var parsed = DysonA2uiValidator.Parse(new JsonArray(new JsonObject { ["version"] = "1.0", ["createSurface"] = create }).ToJsonString());
            Assert.True(parsed.IsSuccess, name + ": " + (parsed.IsError ? parsed.Error.ToWireJson() : ""));
            Guid? questionId = node["questionId"] is { } q ? Guid.Parse((string)q!) : null;
            var applied = DysonA2uiSurfaces.Apply(null, questionId, parsed.Value);
            Assert.True(applied.IsSuccess, name + ": " + (applied.IsError ? applied.Error.ToWireJson() : ""));
            Assert.Contains(applied.Value!.Components.Values, c => (string?)c["component"] == name);
            Assert.Equal("root", node["components"]![0]!["id"]!.ToString());
        }
    }

    [Fact]
    public void Binding_cases_match_engine() => AssertCases("a2ui-binding-cases.json", RunBinding);

    [Fact]
    public void Chart_cases_match_engine() => AssertCases("a2ui-chart-cases.json", RunChart);

    private static void AssertCases(string file, Func<JsonObject, JsonNode?> run)
    {
        var cases = Load(file)["cases"]!.AsArray();
        Assert.NotEmpty(cases);
        foreach (var c in cases.Select(n => n!.AsObject()))
            Assert.True(Canon(run(c)) == Canon(c["expected"]), $"{file} case '{c["name"]}' drifted from the C# engine: {Canon(run(c))}");
    }

    private static string Canon(JsonNode? n) => n is null ? "null" : JsonNode.Parse(n.ToJsonString())!.ToJsonString();

    /// <summary>Case shape: <c>{name, op, model?, scope?, input, expected}</c>. Also used to generate the fixture once.</summary>
    internal static JsonNode? RunBinding(JsonObject c)
    {
        var model = c["model"]?.DeepClone() ?? new JsonObject();
        var scope = (string?)c["scope"] ?? "";
        var input = c["input"]?.DeepClone();
        switch ((string?)c["op"])
        {
            case "resolveString": return JsonValue.Create(DysonA2uiBinding.ResolveString(input, model, scope));
            case "resolveNumber": return JsonValue.Create(DysonA2uiBinding.ResolveNumber(input, model, scope));
            case "resolveBool": return JsonValue.Create(DysonA2uiBinding.ResolveBool(input, model, scope));
            case "resolveStringList": return new JsonArray(DysonA2uiBinding.ResolveStringList(input, model, scope).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            case "evaluate": return DysonA2uiBinding.Evaluate(input!.AsObject(), model, scope);
            case "failedChecks": return new JsonArray(DysonA2uiBinding.FailedChecks(input!.AsObject(), model, scope).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            case "expandChildren":
                return new JsonArray(DysonA2uiBinding.ExpandChildren(input!, model, scope)
                    .Select(e => (JsonNode?)new JsonObject { ["componentId"] = e.ComponentId, ["scope"] = e.Scope }).ToArray());
            case "write":
                var w = DysonA2uiBinding.Write(model.AsObject(), (string)input!["pointer"]!, input["value"]);
                return w.IsSuccess ? new JsonObject { ["ok"] = true, ["model"] = w.Value } : new JsonObject { ["ok"] = false };
            case "questionCoupling":
                // The write path of a question-bound surface (A2uiSurfaceView.Write): the write, then the single-select coupling.
                var q = new DysonUserQuestion(Guid.NewGuid(), "Q?", ["A", "B"], (bool)input!["multiSelect"]!, (bool)input["hasCustom"]!, null);
                var card = DysonA2uiQuestionCard.Build(q).Value;
                var pointer = (string)input["pointer"]!;
                var value = input["value"];
                var after = DysonA2uiBinding.Write(model.AsObject(), pointer, value);
                if (after.IsError)
                    return model;
                var coupled = DysonA2uiQuestionBridge.ClearSelectionForCustom(q, card, after.Value, pointer, value);
                return DysonA2uiQuestionBridge.ClearCustomForSelection(q, card, coupled, pointer, value);
            case "formatNumber": return JsonValue.Create(DysonA2uiFormat.Number((double)input!["value"]!, (string?)input["format"], (string?)input["unit"]));
            case "formatDate": return JsonValue.Create(DysonA2uiFormat.Date((string?)input));
            default: throw new InvalidOperationException("unknown binding op " + c["op"]);
        }
    }

    /// <summary>Case shape: <c>{name, op, input, expected}</c> (ops: niceTicks, clampHeight, capViolation, normalize, geometry, mapPlot).</summary>
    internal static JsonNode? RunChart(JsonObject c)
    {
        var i = c["input"]!;
        switch ((string?)c["op"])
        {
            case "niceTicks":
                var axis = i["maxTicks"] is { } mt
                    ? DysonA2uiChartGeometry.NiceTicks((double)i["min"]!, (double)i["max"]!, (int)mt)
                    : DysonA2uiChartGeometry.NiceTicks((double)i["min"]!, (double)i["max"]!);
                return new JsonObject { ["min"] = axis.Min, ["max"] = axis.Max, ["step"] = axis.Step, ["ticks"] = new JsonArray(axis.Ticks.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()) };
            case "clampHeight": return JsonValue.Create(DysonA2uiChartGeometry.ClampHeight((int)i.AsValue()));
            case "capViolation":
                return JsonValue.Create(DysonA2uiChart.CapViolation(i["data"]!.AsArray(), (string?)i["xKey"], DysonA2uiChart.ParseSeries(i["series"])));
            case "normalize":
                var d = DysonA2uiChart.Normalize(i["data"], (string?)i["xKey"], DysonA2uiChart.ParseSeries(i["series"]), i["pie"]?.GetValue<bool>() ?? false);
                return new JsonObject
                {
                    ["categories"] = new JsonArray(d.Categories.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                    ["series"] = new JsonArray(d.Series.Select(s => (JsonNode?)new JsonObject
                    {
                        ["key"] = s.Key,
                        ["label"] = s.Label,
                        ["values"] = new JsonArray(s.Values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()),
                    }).ToArray()),
                    ["dropped"] = d.Dropped,
                    ["truncated"] = d.Truncated,
                    ["rowsCut"] = d.RowsCut,
                    ["seriesCut"] = d.SeriesCut,
                    ["isEmpty"] = d.IsEmpty,
                };
            case "geometry": return Summary(DysonA2uiChartGeometry.FromComponent(i["component"]!.AsObject(), i["dataModel"]?.DeepClone() ?? new JsonObject(), ""));
            case "mapPlot":
                var plot = DysonA2uiMapPlot.Build(i.AsArray().Select(m => ((double)m![0]!, (double)m[1]!)).ToList());
                return new JsonObject
                {
                    ["points"] = new JsonArray(plot.Points.Select(p => (JsonNode?)new JsonObject { ["x"] = p.X, ["y"] = p.Y }).ToArray()),
                    ["routePoints"] = plot.RoutePoints,
                };
            default: throw new InvalidOperationException("unknown chart op " + c["op"]);
        }
    }

    private static JsonArray Texts(IEnumerable<string> items) => new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    private static JsonObject Summary(DysonA2uiChartGeometry g) => new()
    {
        ["kind"] = g.Kind.ToString(),
        ["isEmpty"] = g.IsEmpty,
        ["height"] = g.Height,
        ["title"] = g.Title,
        ["subtitle"] = g.Subtitle,
        ["caption"] = g.Caption,
        ["message"] = g.Message,
        ["truncated"] = g.Truncated,
        ["truncationNote"] = g.TruncationNote,
        ["dropped"] = g.Dropped,
        ["ignoredNote"] = g.IgnoredNote,
        ["showLegend"] = g.ShowLegend,
        ["description"] = g.Description,
        ["centerText"] = g.CenterText,
        ["labels"] = Texts(g.Labels.Select(l => l.Text)),
        ["legend"] = Texts(g.Legend.Select(l => l.Label)),
        ["tableHeader"] = Texts(g.TableHeader),
        ["tableRows"] = new JsonArray(g.TableRows.Select(r => (JsonNode?)Texts(r)).ToArray()),
        ["paths"] = g.Paths.Count,
        ["dots"] = g.Dots.Count,
        ["rects"] = g.Rects.Count,
        ["arcs"] = g.Arcs.Count,
        ["arcDegrees"] = new JsonArray(g.Arcs.Select(a => (JsonNode?)JsonValue.Create(Math.Round(a.Degrees, 2))).ToArray()),
    };

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "mobile", "contract-fixtures")))
                return dir.FullName;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }
}
