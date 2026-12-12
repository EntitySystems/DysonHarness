#if DYSON_PREVIEW
namespace Harness.UI.Demo;

/// <summary>
/// RenderA2ui <c>messages</c> the demo posts: a live build card (stats, progress, the coordinator's SubagentTasks row,
/// an Open plan button) and the backfill check (bar chart plus a results table).
/// </summary>
internal static class AesterDemoSurfaces
{
    public const string BuildSurfaceId = "aester_build";
    public const string BackfillSurfaceId = "aester_backfill";
    public const int SliceCount = 6;

    // Spaces split "} }" in the raw $$ strings below: two closing braces in a row would end an interpolation.
    public static string BuildCard(long planId, int coordinatorAgentId) => $$"""
        [{"version":"1.0","createSurface":{"surfaceId":"{{BuildSurfaceId}}","components":[
        {"id":"root","component":"Card","child":"body"},
        {"id":"body","component":"Column","gap":3,"children":["head","stats","progress","drones","links"]},
        {"id":"head","component":"Heading","text":"Building the ledger schema","eyebrow":"Plan {{planId}}","subtitle":"One coordinator, six slices"},
        {"id":"stats","component":"Grid","columns":3,"gap":3,"children":["merged","tests","rows"]},
        {"id":"merged","component":"Stat","label":"Slices merged","value":{"@path":"/merged"} },
        {"id":"tests","component":"Stat","label":"Schema tests","value":{"@path":"/tests"} },
        {"id":"rows","component":"Stat","label":"Rows backfilled","value":{"@path":"/rows"} },
        {"id":"progress","component":"Progress","label":"Build progress","value":{"@path":"/pct"},"tone":"accent"},
        {"id":"drones","component":"SubagentTasks","agentId":{{coordinatorAgentId}} },
        {"id":"links","component":"Row","children":["open_plan"]},
        {"id":"open_plan","component":"ActionButton","label":"Open plan","func":"open_plan:{{planId}}"}],
        "dataModel":{{BuildData(0)}} } }]
        """;

    /// <summary>Replaces the build card's data model after <paramref name="merged"/> slices are in.</summary>
    public static string BuildProgress(int merged) => $$"""
        [{"version":"1.0","updateDataModel":{"surfaceId":"{{BuildSurfaceId}}","path":"/","value":{{BuildData(merged)}} } }]
        """;

    // Slice 5 is the backfill and slice 6 the schema tests (AesterShardingDemoScenario's slice order).
    private static string BuildData(int merged) => $$"""
        {"merged":"{{merged}} / {{SliceCount}}","pct":{{merged * 100 / SliceCount}},"tests":"{{(merged >= 6 ? "48 / 48" : "—")}}","rows":"{{(merged >= 5 ? "1.28M" : "—")}}"}
        """;

    public const string BackfillCheck = """
        [{"version":"1.0","createSurface":{"surfaceId":"aester_backfill","components":[
        {"id":"root","component":"Column","gap":3,"children":["chart","checks"]},
        {"id":"chart","component":"Chart","chartType":"bar","title":"Backfill row counts","subtitle":"SQLite source vs. PostgreSQL after the backfill","xKey":"table","series":[{"key":"sqlite","label":"SQLite"},{"key":"postgres","label":"PostgreSQL"}],"format":"compact","height":220,"data":[
        {"table":"account","sqlite":4210,"postgres":4210},
        {"table":"journal_entry","sqlite":386500,"postgres":386500},
        {"table":"journal_line","sqlite":812940,"postgres":812940},
        {"table":"balance_snapshot","sqlite":75300,"postgres":75300}]},
        {"id":"checks","component":"Table","columns":["Check",{"label":"Result","align":"end"}],"rows":[["Every entry balances","pass"],["Row counts match","pass"],["Schema tests","48 / 48"]]}]}}]
        """;
}
#endif
