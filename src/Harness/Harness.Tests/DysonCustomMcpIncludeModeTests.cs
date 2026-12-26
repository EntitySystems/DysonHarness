using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// Custom MCP include mode (Include | Discover): parse/persist, exposure, request-level discovery timing on both
/// wires, same-round rejection, per-session isolation, mode switches, safety and policy. Synthetic servers only
/// (<see cref="DysonCustomMcpHost.SetSlotForTest"/>): no process, no network. Sentinel SECRET-* strings must never leak.
/// </summary>
public sealed class DysonCustomMcpIncludeModeTests
{
    // ---- 1. Parse / persist -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("""{"command":"x"}""", DysonCustomMcpIncludeMode.Discover)]
    [InlineData("""{"command":"x","includeMode":null}""", DysonCustomMcpIncludeMode.Discover)]
    [InlineData("""{"command":"x","includeMode":"Discover"}""", DysonCustomMcpIncludeMode.Discover)]
    [InlineData("""{"command":"x","includeMode":"Include"}""", DysonCustomMcpIncludeMode.Include)]
    public void Parse_MissingNullAndExactStrings(string json, DysonCustomMcpIncludeMode expected)
    {
        var parsed = DysonCustomMcpConfigLoader.Parse("/w", "s", json);

        Assert.True(parsed.IsSuccess, parsed.IsError ? parsed.Error : "");
        Assert.Equal(expected, parsed.Value.IncludeMode);
    }

    [Theory]
    [InlineData("\"discover\"")]
    [InlineData("\"include\"")]
    [InlineData("\"INCLUDE\"")]
    [InlineData("\" Include\"")]
    [InlineData("\"\"")]
    [InlineData("\"1\"")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Parse_AnythingElse_IsAnError(string rawValue)
    {
        var json = $$"""{"command":"x","includeMode":{{rawValue}}}""";

        var parsed = DysonCustomMcpConfigLoader.Parse("/w", "s", json);

        Assert.True(parsed.IsError);
        Assert.Contains("includeMode", parsed.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteAsync_RejectsInvalidMode_AndWritesNothing()
    {
        using var fx = new Fx();

        var write = await DysonCustomMcpConfigLoader.WriteAsync(
            fx.Root, "bad", """{"command":"x","includeMode":"discover"}""");

        Assert.True(write.IsError);
        Assert.False(File.Exists(DysonCustomMcpConfigLoader.GetServerPath(fx.Root, "bad")));
    }

    [Fact]
    public async Task SetIncludeModeAsync_WritesKey_RemovesKey_AndKeepsOtherKeys()
    {
        using var fx = new Fx();
        var seed = await DysonCustomMcpConfigLoader.WriteAsync(
            fx.Root, "s", """{"command":"x","args":["a"],"disabled":true}""");
        Assert.True(seed.IsSuccess);
        var path = DysonCustomMcpConfigLoader.GetServerPath(fx.Root, "s");

        Assert.True((await DysonCustomMcpConfigLoader.SetIncludeModeAsync(
            fx.Root, "s", DysonCustomMcpIncludeMode.Include)).IsSuccess);
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.Equal("Include", node["includeMode"]!.GetValue<string>());
        Assert.True(node["disabled"]!.GetValue<bool>());

        // Include survives a reload from disk.
        var reloaded = DysonCustomMcpConfigLoader.LoadOne(fx.Root, "s");
        Assert.Equal(DysonCustomMcpIncludeMode.Include, reloaded.Value.IncludeMode);
        Assert.True(reloaded.Value.Disabled);
        Assert.Single(reloaded.Value.Args);

        Assert.True((await DysonCustomMcpConfigLoader.SetIncludeModeAsync(
            fx.Root, "s", DysonCustomMcpIncludeMode.Discover)).IsSuccess);
        node = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        Assert.Null(node["includeMode"]);
        Assert.True(node["disabled"]!.GetValue<bool>());
        Assert.Equal(DysonCustomMcpIncludeMode.Discover, DysonCustomMcpConfigLoader.LoadOne(fx.Root, "s").Value.IncludeMode);

        Assert.True((await DysonCustomMcpConfigLoader.SetIncludeModeAsync(
            fx.Root, "missing", DysonCustomMcpIncludeMode.Include)).IsError);
        Assert.True((await DysonCustomMcpConfigLoader.SetIncludeModeAsync(
            fx.Root, "../x", DysonCustomMcpIncludeMode.Include)).IsError);
    }

    [Fact]
    public async Task SetDisabledAsync_StillPatchesOnlyDisabled_AfterSharedPatchRefactor()
    {
        using var fx = new Fx();
        await DysonCustomMcpConfigLoader.WriteAsync(fx.Root, "s", """{"command":"x","includeMode":"Include"}""");

        Assert.True((await DysonCustomMcpConfigLoader.SetDisabledAsync(fx.Root, "s", true)).IsSuccess);
        var on = DysonCustomMcpConfigLoader.LoadOne(fx.Root, "s").Value;
        Assert.True(on.Disabled);
        Assert.Equal(DysonCustomMcpIncludeMode.Include, on.IncludeMode);

        Assert.True((await DysonCustomMcpConfigLoader.SetDisabledAsync(fx.Root, "s", false)).IsSuccess);
        Assert.False(DysonCustomMcpConfigLoader.LoadOne(fx.Root, "s").Value.Disabled);
    }

    [Fact]
    public async Task InvalidFileOnDisk_IsSkippedByLoadAll_AndShowsAsErrorStatus_WithNoTools()
    {
        using var fx = new Fx();
        Directory.CreateDirectory(DysonCustomMcpConfigLoader.GetDirectory(fx.Root));
        await File.WriteAllTextAsync(
            DysonCustomMcpConfigLoader.GetServerPath(fx.Root, "bad"),
            """{"command":"x","includeMode":"discover"}""");
        await DysonCustomMcpConfigLoader.WriteAsync(
            fx.Root, "off", """{"command":"x","disabled":true,"includeMode":"Include"}""");

        var skipped = new List<string>();
        var loaded = DysonCustomMcpConfigLoader.LoadAll(fx.Root, (id, _) => skipped.Add(id));
        Assert.Equal(["bad"], skipped);
        Assert.Equal(["off"], loaded.Value.Select(c => c.ServerId).ToArray());

        await fx.Host.RefreshAsync();
        var statuses = fx.Host.GetStatuses();
        var bad = Assert.Single(statuses, s => s.ServerId == "bad");
        Assert.Equal(DysonCustomMcpServerConnectionState.Error, bad.State);
        var off = Assert.Single(statuses, s => s.ServerId == "off");
        Assert.Equal(DysonCustomMcpServerConnectionState.Disabled, off.State);
        Assert.Equal(DysonCustomMcpIncludeMode.Include, off.IncludeMode);

        var pipeline = DysonMcpPipeline.CreateDefault(DysonMcpAccessMode.FullAccess);
        fx.Host.ApplyToPipeline(pipeline);
        Assert.DoesNotContain(pipeline.Tools.Keys, k => k.StartsWith("bad__", StringComparison.Ordinal));
    }

    // ---- 2. Exposure --------------------------------------------------------------------------------------------

    [Fact]
    public void Exposure_BuildHasIncludeToolsOnly_DiscoverNeedsTheSet_DisabledNeverExposed()
    {
        using var fx = new Fx();
        fx.Add("inc", "Include", "a");
        fx.Add("disc", "Discover", "b");
        fx.Add("off", "Discover", "c", disabled: true);
        fx.Add("down", "Include", "d", connected: false);

        var built = DysonSessionToolsetBuilder.Build(fx.Config, DysonAgentModes.Work).Tools.Keys;
        Assert.Contains("inc__a", built);
        Assert.DoesNotContain("disc__b", built);
        Assert.DoesNotContain("off__c", built);
        Assert.DoesNotContain("down__d", built);
        Assert.Contains("ListCustomMcps", built);
        Assert.Contains("DiscoverCustomMcp", built);

        var initial = DysonSessionToolsetBuilder.BuildInitial(fx.Config, DysonAgentModes.Work).Tools.Keys;
        Assert.DoesNotContain("disc__b", initial);

        var pipeline = DysonMcpPipeline.CreateDefault(DysonMcpAccessMode.FullAccess);
        fx.Host.ApplyToPipeline(pipeline, new HashSet<string> { "disc", "off", "down" });
        Assert.Contains("inc__a", pipeline.Tools.Keys);
        Assert.Contains("disc__b", pipeline.Tools.Keys);
        Assert.DoesNotContain("off__c", pipeline.Tools.Keys);
        Assert.DoesNotContain("down__d", pipeline.Tools.Keys);

        var withSet = DysonSessionToolsetBuilder.Build(
            fx.Config, DysonAgentModes.Work, discoveredCustomMcps: new HashSet<string> { "disc" }).Tools.Keys;
        Assert.Contains("disc__b", withSet);
    }

    // ---- 3. First request omits Discover tools ------------------------------------------------------------------

    [Fact]
    public async Task FirstRequest_HasIncludeTools_NotDiscoverTools_ForExplicitAndDefaultModes()
    {
        using var fx = new Fx();
        fx.Add("inc", "Include", "a");
        fx.Add("disc", "Discover", "b");
        fx.Add("legacy", null, "z"); // file without the key: the default is Discover
        var handler = new ScriptedHandler([() => Sse(Text("done"))]);
        using var http = new HttpClient(handler);
        var session = fx.Session(http);

        var result = await session.PromptAsync("# Task\n\ndo it");

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        var names = ToolNames(handler.Bodies[0]);
        Assert.Contains("inc__a", names);
        Assert.DoesNotContain("disc__b", names);
        Assert.DoesNotContain("legacy__z", names);
        Assert.Contains("ListCustomMcps", names);
        Assert.Contains("DiscoverCustomMcp", names);
        Assert.Equal(DysonCustomMcpIncludeMode.Discover,
            fx.Host.GetStatuses().Single(s => s.ServerId == "legacy").IncludeMode);
    }

    [Fact]
    public async Task IncludeFromFile_SurvivesReload_AndResetToDiscover_HidesToolsInAFreshSession()
    {
        using var fx = new Fx();
        await DysonCustomMcpConfigLoader.WriteAsync(fx.Root, "srv", """{"command":"SECRET-CMD"}""");
        await DysonCustomMcpConfigLoader.SetIncludeModeAsync(fx.Root, "srv", DysonCustomMcpIncludeMode.Include);
        fx.AddFromFile("srv", "t");

        var h1 = new ScriptedHandler([() => Sse(Text("done"))]);
        using var http1 = new HttpClient(h1);
        await fx.Session(http1).PromptAsync("# Task\n\nx");
        Assert.Contains("srv__t", ToolNames(h1.Bodies[0]));

        await DysonCustomMcpConfigLoader.SetIncludeModeAsync(fx.Root, "srv", DysonCustomMcpIncludeMode.Discover);
        fx.AddFromFile("srv", "t");
        var h2 = new ScriptedHandler([() => Sse(Text("done"))]);
        using var http2 = new HttpClient(h2);
        await fx.Session(http2).PromptAsync("# Task\n\nx");
        Assert.DoesNotContain("srv__t", ToolNames(h2.Bodies[0]));
    }

    // ---- 4. Next-round use, both wires --------------------------------------------------------------------------

    [Theory]
    [InlineData(DysonOpenAiApiModes.Completions)]
    [InlineData(DysonOpenAiApiModes.Responses)]
    public async Task DiscoverInRound0_ToolsAppearInRound1Request_AndGenerationBumpsOnce(string apiMode)
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        var responses = apiMode == DysonOpenAiApiModes.Responses
            ? new List<Func<HttpResponseMessage>>
            {
                () => SseRaw(RespCall("call_1", "DiscoverCustomMcp", """{\"mcpName\":\"disc\"}""")),
                () => SseRaw(RespText("done")),
            }
            : [
                () => Sse(ToolCalls(("call_1", "DiscoverCustomMcp", """{\"mcpName\":\"disc\"}"""))),
                () => Sse(Text("done")),
            ];
        var handler = new ScriptedHandler(responses);
        using var http = new HttpClient(handler);
        var session = fx.Session(http, apiMode: apiMode);
        var before = session.SystemPromptGeneration;

        var result = await session.PromptAsync("# Task\n\ndo it");

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.Equal(2, handler.PostCount);
        Assert.DoesNotContain("disc__b", ToolNames(handler.Bodies[0]));
        Assert.Contains("disc__b", ToolNames(handler.Bodies[1]));
        Assert.Equal(before + 1, session.SystemPromptGeneration);
        Assert.Contains("disc", session.DiscoveredCustomMcpServerIds);
        var discoverResult = Assert.Single(session.Turns[0].ResponseLog);
        Assert.False(discoverResult.IsError, discoverResult.Content);
        Assert.Equal("disc__b", JsonNode.Parse(discoverResult.Content)!["tools"]![0]!["name"]!.GetValue<string>());
    }

    // ---- 5. Same-round rejection / guessed names ----------------------------------------------------------------

    [Fact]
    public async Task SameRound_CallToDiscoveredToolInALaterStage_IsRejectedWithTheDiscoverHint_ThenWorksNextRound()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        var handler = new ScriptedHandler(
        [
            () => Sse(ToolCalls(
                ("call_1", "DiscoverCustomMcp", """{\"mcpName\":\"disc\",\"stage\":1}"""),
                ("call_2", "disc__b", """{\"stage\":2}"""))),
            () => Sse(Text("done")),
        ]);
        using var http = new HttpClient(handler);
        var session = fx.Session(http);

        var result = await session.PromptAsync("# Task\n\ndo it");

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        var log = session.Turns[0].ResponseLog;
        Assert.False(log.Single(r => r.CallId == "call_1").IsError);
        var rejected = log.Single(r => r.CallId == "call_2");
        Assert.True(rejected.IsError);
        Assert.Contains("DiscoverCustomMcp", rejected.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("not connected", rejected.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("disc__b", ToolNames(handler.Bodies[0]));
        Assert.Contains("disc__b", ToolNames(handler.Bodies[1]));
    }

    [Fact]
    public async Task SameRound_HostRefreshBetweenStages_DoesNotPublishPendingDiscovery_UntilTheRequestBoundary()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var discover = await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""));
        Assert.False(discover.IsError, discover.Content);

        fx.Host.ApplyToAllSessions(); // a refresh lands between stage 1 and stage 2
        var rejected = await executor.ExecuteAsync(Call("disc__b", "{}"));
        Assert.True(rejected.IsError);
        Assert.Contains("DiscoverCustomMcp", rejected.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(session.McpPipeline.Tools.Keys, k => k == "disc__b");

        Assert.True(session.ApplyPendingCustomMcpDiscovery());
        Assert.Contains("disc__b", session.McpPipeline.Tools.Keys);
        // Now the catalog gate passes; the client-less test slot is what stops the call afterwards.
        var passed = await executor.ExecuteAsync(Call("disc__b", "{}"));
        Assert.Contains("not connected", passed.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuessedNeverDiscoveredName_FailsTheCatalogGate_NotTheConnectionCheck()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var result = await executor.ExecuteAsync(Call("disc__b", "{}"));

        Assert.True(result.IsError);
        Assert.Contains("not available in this session's catalog", result.Content, StringComparison.Ordinal);
        Assert.Contains("DiscoverCustomMcp(mcpName: \"disc\")", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("not connected", result.Content, StringComparison.Ordinal);
    }

    // ---- 6. Isolation -------------------------------------------------------------------------------------------

    [Fact]
    public async Task Discovery_IsPerSession_SiblingsParentAndChildrenNeverShareIt()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        using var http = new HttpClient();
        var a = fx.Session(http);
        var b = fx.Session(http);
        var parent = fx.Session(http);
        var earlyChild = fx.Session(http, DysonAgentModes.Drone);
        SetId(earlyChild, 1);
        parent.RestoreRegisteredSubagent(earlyChild);

        await DiscoverAsync(fx, a);
        await DiscoverAsync(fx, parent);
        Assert.Contains("disc__b", a.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", b.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", earlyChild.McpPipeline.Tools.Keys); // parent -> child (existing)

        var lateChild = fx.Session(http, DysonAgentModes.Drone);
        SetId(lateChild, 2);
        parent.RestoreRegisteredSubagent(lateChild);
        Assert.Contains("disc__b", parent.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", lateChild.McpPipeline.Tools.Keys); // parent -> child (created later)
        Assert.Empty(lateChild.DiscoveredCustomMcpServerIds);

        await DiscoverAsync(fx, earlyChild);
        Assert.Contains("disc__b", earlyChild.McpPipeline.Tools.Keys);
        Assert.Contains("disc", earlyChild.DiscoveredCustomMcpServerIds);
        Assert.DoesNotContain("disc__b", lateChild.McpPipeline.Tools.Keys); // child -> sibling
        Assert.Contains("disc", parent.DiscoveredCustomMcpServerIds);

        var other = fx.Session(http);
        var otherParent = fx.Session(http);
        var child = fx.Session(http, DysonAgentModes.Drone);
        SetId(child, 1);
        otherParent.RestoreRegisteredSubagent(child);
        await DiscoverAsync(fx, child);
        Assert.DoesNotContain("disc__b", otherParent.McpPipeline.Tools.Keys); // child -> parent
        Assert.DoesNotContain("disc__b", other.McpPipeline.Tools.Keys);

        // A host refresh re-applies every session from its own set.
        fx.Host.ApplyToAllSessions();
        Assert.Contains("disc__b", a.McpPipeline.Tools.Keys);
        Assert.Contains("disc__b", parent.McpPipeline.Tools.Keys);
        Assert.Contains("disc__b", earlyChild.McpPipeline.Tools.Keys);
        Assert.Contains("disc__b", child.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", b.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", lateChild.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", otherParent.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", other.McpPipeline.Tools.Keys);
    }

    // ---- 7. Mode / settings changes -----------------------------------------------------------------------------

    [Fact]
    public async Task AgentModeSwitch_KeepsDiscoveredTools_AndMetaAgentNeverGetsCustomOrDiscoveryTools()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        using var http = new HttpClient();
        var work = fx.Session(http);
        await DiscoverAsync(fx, work);

        Assert.True(work.ApplyAgentMode(DysonAgentModes.Plan).IsSuccess);
        Assert.Contains("disc__b", work.McpPipeline.Tools.Keys);
        Assert.True(work.ApplyAgentMode(DysonAgentModes.Ask).IsSuccess);
        Assert.Contains("disc__b", work.McpPipeline.Tools.Keys);

        fx.Add("inc", "Include", "a");
        var meta = fx.Session(http, DysonAgentModes.MetaAgent);
        var before = meta.McpPipeline.Tools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.DoesNotContain("inc__a", before);
        Assert.DoesNotContain("ListCustomMcps", before);
        Assert.DoesNotContain("DiscoverCustomMcp", before);

        fx.Host.ApplyToAllSessions(); // refresh must re-run the mode catalog, not widen the Meta Agent catalog
        Assert.Equal(before, meta.McpPipeline.Tools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task IncludeModeSwitchedInSettings_ReappliesToUndiscoveredSessions_AndKeepsDiscoveredOnes()
    {
        using var fx = new Fx();
        fx.Add("srv", "Discover", "t");
        using var http = new HttpClient();
        var undiscovered = fx.Session(http);
        var discovered = fx.Session(http);
        await DiscoverAsync(fx, discovered, "srv");
        Assert.DoesNotContain("srv__t", undiscovered.McpPipeline.Tools.Keys);
        Assert.Contains("srv__t", discovered.McpPipeline.Tools.Keys);

        fx.Add("srv", "Include", "t");
        fx.Host.ApplyToAllSessions();
        Assert.Contains("srv__t", undiscovered.McpPipeline.Tools.Keys);
        Assert.Contains("srv__t", discovered.McpPipeline.Tools.Keys);

        fx.Add("srv", "Discover", "t");
        fx.Host.ApplyToAllSessions();
        Assert.DoesNotContain("srv__t", undiscovered.McpPipeline.Tools.Keys);
        Assert.Contains("srv__t", discovered.McpPipeline.Tools.Keys);
    }

    // ---- 8. Errors and safety -----------------------------------------------------------------------------------

    [Fact]
    public async Task Discover_Errors_LeaveTheSetUnchanged_AndNeverLeakSecrets()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        fx.Add("off", "Discover", "c", disabled: true);
        fx.Add("down", "Discover", "d", connected: false);
        fx.Add("err", "Discover", "e", connected: false, lastError: "SECRET-LASTERR https://SECRET-URL.example/?token=SECRET-TOKEN");
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        foreach (var (args, expected) in new[]
                 {
                     ("""{"mcpName":"nope"}""", "Unknown custom MCP 'nope'. Call ListCustomMcps."),
                     ("""{"mcpName":"../x"}""", "Server id"),
                     ("""{"mcpName":"a/b"}""", "Server id"),
                     ("""{"mcpName":""}""", "Server id"),
                     ("""{"mcpName":5}""", "mcpName must be a string"),
                     ("{}", "mcpName must be a string"),
                     ("""{"mcpName":"off"}""", "disabled in Work Directory settings"),
                     ("""{"mcpName":"down"}""", "not connected (state: Disconnected)"),
                     ("""{"mcpName":"err"}""", "not connected (state: Error)"),
                 })
        {
            var result = await executor.ExecuteAsync(Call("DiscoverCustomMcp", args));
            Assert.True(result.IsError, args);
            Assert.Contains(expected, result.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET-", result.Content, StringComparison.Ordinal);
            Assert.False(session.ApplyPendingCustomMcpDiscovery(), args);
            Assert.Empty(session.DiscoveredCustomMcpServerIds);
        }
    }

    [Fact]
    public async Task Discover_WhenMcpActiveIsOff_IsAnError()
    {
        using var fx = new Fx(mcpActive: false);
        fx.Add("disc", "Discover", "b");
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var result = await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""));

        Assert.True(result.IsError);
        Assert.Contains("disabled for this work directory", result.Content, StringComparison.Ordinal);
        Assert.Empty(session.DiscoveredCustomMcpServerIds);
        var list = JsonNode.Parse((await executor.ExecuteAsync(Call("ListCustomMcps", "{}"))).Content)!;
        Assert.False(list["mcpActive"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Discover_Repeat_AndIncludeServer_AddNothing_AndDoNotBumpTheGeneration()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        fx.Add("inc", "Include", "a");
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var first = JsonNode.Parse((await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":" disc "}"""))).Content)!;
        Assert.True(first["added"]!.GetValue<bool>());
        Assert.Equal("next model round", first["availableFrom"]!.GetValue<string>());
        var again = JsonNode.Parse((await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""))).Content)!;
        Assert.False(again["added"]!.GetValue<bool>()); // already queued

        var generation = session.SystemPromptGeneration;
        Assert.True(session.ApplyPendingCustomMcpDiscovery());
        Assert.Equal(generation + 1, session.SystemPromptGeneration); // two calls, one bump

        var third = JsonNode.Parse((await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""))).Content)!;
        Assert.False(third["added"]!.GetValue<bool>());
        var include = JsonNode.Parse((await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"inc"}"""))).Content)!;
        Assert.False(include["added"]!.GetValue<bool>());
        Assert.Equal("Include", include["includeMode"]!.GetValue<string>());
        Assert.Equal("Already in your catalog.", include["note"]!.GetValue<string>());
        Assert.Equal("inc__a", include["tools"]![0]!["name"]!.GetValue<string>());

        Assert.False(session.ApplyPendingCustomMcpDiscovery());
        Assert.Equal(generation + 1, session.SystemPromptGeneration);
        Assert.Equal(["disc"], session.DiscoveredCustomMcpServerIds.ToArray());
    }

    [Fact]
    public async Task ListAndDiscoverOutput_ContainNoConfigOrErrorSecrets()
    {
        using var fx = new Fx();
        fx.Add("inc", "Include", "a");
        fx.Add("disc", "Discover", "b");
        fx.Add("off", "Discover", "c", disabled: true);
        fx.Add("err", "Include", "e", connected: false, lastError: "SECRET-LASTERR");
        fx.AddHttp("web", "w");
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var listed = await executor.ExecuteAsync(Call("ListCustomMcps", "{}"));
        Assert.False(listed.IsError, listed.Content);
        Assert.DoesNotContain("SECRET-", listed.Content, StringComparison.Ordinal);
        var servers = JsonNode.Parse(listed.Content)!["servers"]!.AsArray();
        Assert.Equal(5, servers.Count);
        var disc = servers.Single(s => s!["name"]!.GetValue<string>() == "disc")!;
        Assert.Equal("Discover", disc["includeMode"]!.GetValue<string>());
        Assert.Equal("Connected", disc["state"]!.GetValue<string>());
        Assert.Equal(1, disc["toolCount"]!.GetValue<int>());
        Assert.False(disc["discovered"]!.GetValue<bool>());
        Assert.Equal("Disabled", servers.Single(s => s!["name"]!.GetValue<string>() == "off")!["state"]!.GetValue<string>());
        Assert.Equal("Error", servers.Single(s => s!["name"]!.GetValue<string>() == "err")!["state"]!.GetValue<string>());
        Assert.All(servers, s => Assert.Equal(
            ["discovered", "includeMode", "name", "source", "state", "toolCount"],
            s!.AsObject().Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray()));

        foreach (var id in new[] { "disc", "web" })
        {
            var result = await executor.ExecuteAsync(Call("DiscoverCustomMcp", $$"""{"mcpName":"{{id}}"}"""));
            Assert.False(result.IsError, result.Content);
            Assert.DoesNotContain("SECRET-", result.Content, StringComparison.Ordinal);
            Assert.Equal("object", JsonNode.Parse(result.Content)!["tools"]![0]!["inputSchema"]!["type"]!.GetValue<string>());
        }

        var after = JsonNode.Parse((await executor.ExecuteAsync(Call("ListCustomMcps", "{}"))).Content)!["servers"]!.AsArray();
        Assert.True(after.Single(s => s!["name"]!.GetValue<string>() == "disc")!["discovered"]!.GetValue<bool>());
    }

    // ---- 9. Policy ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task DenylistedDiscoveredTool_StaysAbsent_AndIsNotListedByDiscover()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b", "c");
        fx.Config.DisabledTools = new HashSet<string>(StringComparer.Ordinal) { "disc__b" };
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var result = await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""));
        var tools = JsonNode.Parse(result.Content)!["tools"]!.AsArray();
        Assert.Equal(["disc__c"], tools.Select(t => t!["name"]!.GetValue<string>()).ToArray());

        Assert.True(session.ApplyPendingCustomMcpDiscovery());
        Assert.Contains("disc__c", session.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("disc__b", session.McpPipeline.Tools.Keys);
        var denied = await executor.ExecuteAsync(Call("disc__b", "{}"));
        Assert.True(denied.IsError);
        Assert.Contains("not available in this session's catalog", denied.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DenylistedDiscoverTool_IsAbsent_AndTheGateRejectsIt()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        fx.Config.DisabledTools = new HashSet<string>(StringComparer.Ordinal) { "DiscoverCustomMcp" };
        using var http = new HttpClient();
        var session = fx.Session(http);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        Assert.DoesNotContain("DiscoverCustomMcp", session.McpPipeline.Tools.Keys);
        Assert.Contains("ListCustomMcps", session.McpPipeline.Tools.Keys);
        var result = await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""));
        Assert.True(result.IsError);
        Assert.Contains("not available in this session's catalog", result.Content, StringComparison.Ordinal);
        Assert.Empty(session.DiscoveredCustomMcpServerIds);
    }

    [Fact]
    public void Catalog_ListsBothTools_AndTheyNeedACustomMcpHost()
    {
        Assert.Contains("ListCustomMcps", DysonSessionToolsetBuilder.AllCatalogToolNames());
        Assert.Contains("DiscoverCustomMcp", DysonSessionToolsetBuilder.AllCatalogToolNames());

        var noHost = new DysonAgentSessionConfig();
        Assert.DoesNotContain("ListCustomMcps", DysonSessionToolsetBuilder.Build(noHost, DysonAgentModes.Work).Tools.Keys);
        Assert.DoesNotContain("DiscoverCustomMcp", DysonSessionToolsetBuilder.Build(noHost, DysonAgentModes.Work).Tools.Keys);
        Assert.DoesNotContain("DiscoverCustomMcp", DysonSessionToolsetBuilder.BuildInitial(noHost, DysonAgentModes.Work).Tools.Keys);
    }

    // ---- Bug review regressions ---------------------------------------------------------------------------------

    [Fact]
    public async Task PluginHostAttachAndRefresh_ReRunTheModeCatalog_AndKeepIncludeToolsOutOfMetaAgent()
    {
        using var fx = new Fx();
        fx.Add("inc", "Include", "a");
        await using var plugins = new DysonPluginMcpHost();
        fx.Config.PluginMcpHost = plugins;
        using var http = new HttpClient();
        var meta = fx.Session(http, DysonAgentModes.MetaAgent);
        var before = meta.McpPipeline.Tools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.DoesNotContain("inc__a", before);

        plugins.AttachSession(meta);
        Assert.Equal(before, meta.McpPipeline.Tools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());

        var refreshed = await plugins.RefreshAsync(new DysonEffectivePluginCatalog { ActiveContributions = [] });
        Assert.True(refreshed.IsSuccess, refreshed.IsError ? refreshed.Error : "");
        Assert.Equal(before, meta.McpPipeline.Tools.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task RefreshWithMcpInactive_StripsToolsFromTheOldMap()
    {
        using var fx = new Fx();
        fx.Add("srv", "Include", "t");
        using var http = new HttpClient();
        var session = fx.Session(http);
        Assert.Contains("srv__t", session.McpPipeline.Tools.Keys);

        Assert.True(fx.Host.SetMcpActive(false).IsSuccess);
        await fx.Host.RefreshAsync();

        Assert.DoesNotContain("srv__t", session.McpPipeline.Tools.Keys);
        Assert.False(fx.Host.IsCustomTool("srv__t"));
    }

    [Fact]
    public async Task Discover_AvailableFrom_IsNow_OnceActive()
    {
        using var fx = new Fx();
        fx.Add("disc", "Discover", "b");
        using var http = new HttpClient();
        var session = fx.Session(http);
        await DiscoverAsync(fx, session);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);

        var again = JsonNode.Parse((await executor.ExecuteAsync(Call("DiscoverCustomMcp", """{"mcpName":"disc"}"""))).Content)!;

        Assert.False(again["added"]!.GetValue<bool>());
        Assert.Equal("now", again["availableFrom"]!.GetValue<string>());
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static async Task DiscoverAsync(Fx fx, OpenAiCompatibleAgentSession session, string id = "disc")
    {
        using var http = new HttpClient();
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);
        var result = await executor.ExecuteAsync(Call("DiscoverCustomMcp", $$"""{"mcpName":"{{id}}"}"""));
        Assert.False(result.IsError, result.Content);
        Assert.True(session.ApplyPendingCustomMcpDiscovery());
    }

    private static DysonToolCall Call(string tool, string args) =>
        new() { CallId = "c-" + tool, ToolName = tool, Stage = 0, ArgumentsJson = args };

    private static void SetId(DysonAgentSession session, int id) =>
        typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(session, id);

    private static HashSet<string> ToolNames(string body) =>
        JsonNode.Parse(body)!["tools"]!.AsArray()
            .Select(t => t!["function"]?["name"]?.GetValue<string>() ?? t["name"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);

    private static string Text(string text) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"{{{text}}}"},"finish_reason":"stop"}]}""";

    private static string ToolCalls(params (string Id, string Name, string Args)[] calls)
    {
        var entries = string.Join(",", calls.Select((c, i) =>
            $$$"""{"index":{{{i}}},"id":"{{{c.Id}}}","type":"function","function":{"name":"{{{c.Name}}}","arguments":"{{{c.Args}}}"}}"""));
        return $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{{{entries}}}]},"finish_reason":"tool_calls"}]}""";
    }

    private static string[] RespCall(string callId, string name, string args) =>
    [
        $$$"""{"type":"response.output_item.done","output_index":0,"item":{"type":"function_call","id":"fc_{{{callId}}}","call_id":"{{{callId}}}","name":"{{{name}}}","arguments":"{{{args}}}"}}""",
        $$$"""{"type":"response.completed","response":{"id":"resp_{{{callId}}}","output":[{"type":"function_call","id":"fc_{{{callId}}}","call_id":"{{{callId}}}","name":"{{{name}}}","arguments":"{{{args}}}"}]}}""",
    ];

    private static string[] RespText(string text) =>
    [
        $$$"""{"type":"response.output_text.delta","delta":"{{{text}}}"}""",
        """{"type":"response.completed","response":{"id":"resp_final","output":[]}}""",
    ];

    private static HttpResponseMessage Sse(params string[] chunks) => SseRaw([.. chunks, "[DONE]"]);

    private static HttpResponseMessage SseRaw(string[] chunks)
    {
        var sb = new StringBuilder();
        foreach (var chunk in chunks)
            sb.Append("data: ").Append(chunk).Append("\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream"),
        };
    }

    /// <summary>Temp work root + host seeded through <see cref="DysonCustomMcpHost.SetSlotForTest"/>.</summary>
    private sealed class Fx : IDisposable
    {
        public Fx(bool mcpActive = true)
        {
            Root = Path.Combine(Path.GetTempPath(), "dyson-mcp-incl-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Host = new DysonCustomMcpHost(Guid.NewGuid(), Root, mcpActive);
            Config = new DysonAgentSessionConfig { CustomMcpHost = Host };
        }

        public string Root { get; }

        public DysonCustomMcpHost Host { get; }

        public DysonAgentSessionConfig Config { get; }

        /// <summary>Adds (or replaces) a stdio server whose secrets are all SECRET-* sentinels. mode null = key absent.</summary>
        public void Add(
            string id,
            string? mode,
            string tool,
            string? extraTool = null,
            bool disabled = false,
            bool connected = true,
            string? lastError = null)
        {
            var json = new JsonObject
            {
                ["command"] = "SECRET-CMD-" + id,
                ["args"] = new JsonArray("SECRET-ARG"),
                ["env"] = new JsonObject { ["TOKEN"] = "SECRET-ENV" },
                ["cwd"] = "SECRET-CWD",
            };
            if (mode is not null)
                json["includeMode"] = mode;
            if (disabled)
                json["disabled"] = true;

            Seed(id, json.ToJsonString(), extraTool is null ? [tool] : [tool, extraTool], connected, lastError);
        }

        public void AddHttp(string id, string tool) =>
            Seed(
                id,
                """{"url":"https://SECRET-URL.example/mcp","headers":{"Authorization":"Bearer SECRET-HEADER"}}""",
                [tool],
                connected: true,
                lastError: null);

        /// <summary>Seeds the slot from the config file on disk, as a refresh would after a settings change.</summary>
        public void AddFromFile(string id, string tool)
        {
            var config = DysonCustomMcpConfigLoader.LoadOne(Root, id);
            Assert.True(config.IsSuccess, config.IsError ? config.Error : "");
            Host.SetSlotForTest(config.Value, Tools(id, [tool]));
        }

        public OpenAiCompatibleAgentSession Session(
            HttpClient http,
            string mode = DysonAgentModes.Work,
            string apiMode = DysonOpenAiApiModes.Completions)
        {
            var entity = new DysonModelProviderEntity
            {
                Id = Guid.NewGuid(),
                DisplayName = "test",
                ProviderKind = DysonProviderKinds.OpenAICompatible,
                BaseUrl = "https://api.openai.com/v1",
                ApiKey = "sk-test",
                OpenAiApiMode = apiMode,
            };
            var provider = new OpenAiCompatibleAgentProvider(
                entity,
                new DysonModelSlugEntity
                {
                    Id = Guid.NewGuid(),
                    ProviderId = entity.Id,
                    Slug = "gpt-test",
                    DisplayAlias = "gpt-test",
                    Provider = entity,
                });
            var session = new OpenAiCompatibleAgentSession(mode, Config, provider, http, Root);
            Host.AttachSession(session);
            return session;
        }

        public void Dispose()
        {
            Host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // best-effort temp cleanup
            }
        }

        private void Seed(string id, string json, string[] tools, bool connected, string? lastError)
        {
            var parsed = DysonCustomMcpConfigLoader.Parse(Root, id, json);
            Assert.True(parsed.IsSuccess, parsed.IsError ? parsed.Error : "");
            Host.SetSlotForTest(parsed.Value, Tools(id, tools), connected, lastError);
        }

        private static DysonMcpTool[] Tools(string id, string[] names) =>
            [.. names.Select(n => new DysonMcpTool
            {
                Name = $"{id}__{n}",
                Description = $"[MCP:{id}] {n}",
                InputSchemaJson = """{"type":"object","properties":{"q":{"type":"string"}}}""",
            })];
    }

    private sealed class ScriptedHandler(IReadOnlyList<Func<HttpResponseMessage>> responses) : HttpMessageHandler
    {
        private int _index;

        public int PostCount { get; private set; }

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            PostCount++;
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return _index < responses.Count
                ? responses[_index++]()
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("no more scripted responses"),
                };
        }
    }
}
