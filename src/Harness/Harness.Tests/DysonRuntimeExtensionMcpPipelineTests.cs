using System.Text.Json.Nodes;
using ModelContextProtocol;

using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// Plan 558 slice A: <see cref="DysonRuntimeExtensionMcpPipeline"/> plus the host changes (merge, fingerprint,
/// targeted restart, crash backoff, dispose-all). Synthetic slots only (<see cref="DysonCustomMcpHost.SetSlotForTest"/>);
/// no process is ever started (hosts that refresh with extension servers are mcpActive=false or have none enabled).
/// </summary>
[Collection("DysonCustomMcpHostRegistry")]
public sealed class DysonRuntimeExtensionMcpPipelineTests
{
    // ---- 6. RegisterMcp -----------------------------------------------------------------------------------------

    [Fact]
    public void RegisterMcp_RejectsBadInput_AndARepeatReplacesTheEarlierRegistration()
    {
        var pipeline = new DysonRuntimeExtensionMcpPipeline();

        Assert.True(pipeline.RegisterMcp("", Server("gortex")).IsError);
        Assert.True(pipeline.RegisterMcp("  ", Server("gortex")).IsError);
        Assert.Contains("Server id", pipeline.RegisterMcp("gortex", Server("../x")).Error, StringComparison.Ordinal);
        Assert.True(pipeline.RegisterMcp("gortex", Server("a b")).IsError);
        Assert.True(pipeline.RegisterMcp("gortex", Server("dup"), Server("dup")).IsError);

        Assert.True(pipeline.RegisterMcp("gortex", Server("gortex")).IsSuccess);
        var clash = pipeline.RegisterMcp("other", Server("gortex"));
        Assert.True(clash.IsError);
        Assert.Contains("already registered by the gortex extension", clash.Error, StringComparison.Ordinal);

        // Re-registering gortex replaces its server set and frees the old id.
        Assert.True(pipeline.RegisterMcp("gortex", Server("gortex2")).IsSuccess);
        Assert.True(pipeline.RegisterMcp("other", Server("gortex")).IsSuccess);
    }

    // ---- 7. Merge -----------------------------------------------------------------------------------------------

    [Fact]
    public void MergeConfigs_ExtensionWins_FileServerGetsTheReservedError()
    {
        var file = new DysonCustomMcpServerConfig { ServerId = "gortex", Command = "file-cmd" };
        var keep = new DysonCustomMcpServerConfig { ServerId = "other", Command = "x" };
        var ext = new DysonCustomMcpServerConfig { ServerId = "gortex", ExtensionId = "gortex", Command = "ext-cmd" };
        var extOnly = new DysonCustomMcpServerConfig { ServerId = "broken", ExtensionId = "gortex", Command = "y" };
        var skipErrors = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["broken"] = "bad json",
            ["unrelated"] = "bad json",
        };

        var (configs, shadowed) = DysonCustomMcpHost.MergeConfigs([file, keep], [ext, extOnly], skipErrors);

        Assert.Equal(["other", "gortex", "broken"], configs.Select(c => c.ServerId).ToArray());
        Assert.Same(ext, configs.Single(c => c.ServerId == "gortex"));
        Assert.Equal(
            "Server id 'gortex' is reserved by the gortex extension in this work directory.",
            shadowed["gortex"]);
        Assert.True(shadowed.ContainsKey("broken"));
        Assert.Equal(["unrelated"], skipErrors.Keys.ToArray());
    }

    [Fact]
    public async Task GetServerConfigs_OnlyForEnabledWorkdirs_WithTheRecordsIncludeMode()
    {
        using var fx = new Fx();
        var pipeline = new DysonRuntimeExtensionMcpPipeline();
        Assert.True(pipeline.RegisterMcp("gortex", Server("gortex")).IsSuccess);
        var wd = Guid.NewGuid();

        Assert.Empty(pipeline.GetServerConfigs(wd, fx.Root));

        var enabled = await pipeline.EnableForWorkdirAsync(
            "gortex", new DysonExtensionWorkdir(wd, fx.Root, true, DysonCustomMcpIncludeMode.Include), startNow: false, default);
        Assert.True(enabled.IsSuccess, enabled.IsError ? enabled.Error : "");

        var config = Assert.Single(pipeline.GetServerConfigs(wd, fx.Root));
        Assert.Equal("gortex", config.ServerId);
        Assert.Equal("gortex", config.ExtensionId);
        Assert.Equal(DysonCustomMcpIncludeMode.Include, config.IncludeMode);
        Assert.Equal(["mcp", fx.Root], config.Args.ToArray());
        Assert.Empty(pipeline.GetServerConfigs(Guid.NewGuid(), fx.Root));
        Assert.True(pipeline.IsEnabled("gortex", wd));

        // A repeat with another mode only updates the record.
        await pipeline.EnableForWorkdirAsync(
            "gortex", new DysonExtensionWorkdir(wd, fx.Root, true, DysonCustomMcpIncludeMode.Discover), startNow: false, default);
        Assert.Equal(DysonCustomMcpIncludeMode.Discover, Assert.Single(pipeline.GetServerConfigs(wd, fx.Root)).IncludeMode);
        Assert.Single(pipeline.GetEnabledWorkdirs("gortex"));

        // The master switch wins: a host with mcpActive=false reports no extension servers.
        await using var host = new DysonCustomMcpHost(wd, fx.Root, mcpActive: false, pipeline);
        await host.RefreshAsync();
        Assert.Empty(host.GetStatuses());
    }

    // ---- 8. Exposure through the existing builder ---------------------------------------------------------------

    [Fact]
    public async Task Exposure_DiscoverHidden_IncludeVisible_ListShowsSourceAndNote_MetaAgentNever()
    {
        using var fx = new Fx();
        fx.Pipeline.RegisterMcp("gortex", Server("gortex") with { StatusNote = _ => "still indexing" });
        fx.AddExtensionSlot(DysonCustomMcpIncludeMode.Discover);

        Assert.DoesNotContain("gortex__search", DysonSessionToolsetBuilder.Build(fx.Config, DysonAgentModes.Work).Tools.Keys);

        using var http = new HttpClient();
        var session = fx.Session(http);
        Assert.DoesNotContain("gortex__search", session.McpPipeline.Tools.Keys);
        Assert.True(session.RequestCustomMcpDiscovery("gortex"));
        Assert.True(session.ApplyPendingCustomMcpDiscovery());
        Assert.Contains("gortex__search", session.McpPipeline.Tools.Keys);

        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, fx.Root, http);
        var listed = await executor.ExecuteAsync(new DysonToolCall
        {
            CallId = "c1", ToolName = "ListCustomMcps", Stage = 0, ArgumentsJson = "{}",
        });
        Assert.False(listed.IsError, listed.Content);
        Assert.DoesNotContain("SECRET-", listed.Content, StringComparison.Ordinal);
        var row = JsonNode.Parse(listed.Content)!["servers"]!.AsArray().Single()!;
        Assert.Equal("extension:gortex", row["source"]!.GetValue<string>());
        Assert.Equal("still indexing", row["note"]!.GetValue<string>());

        fx.AddExtensionSlot(DysonCustomMcpIncludeMode.Include);
        Assert.Contains("gortex__search", DysonSessionToolsetBuilder.Build(fx.Config, DysonAgentModes.Work).Tools.Keys);

        var meta = fx.Session(http, DysonAgentModes.MetaAgent);
        Assert.DoesNotContain(meta.McpPipeline.Tools.Keys, k => k.StartsWith("gortex__", StringComparison.Ordinal));
        fx.Host.ApplyToAllSessions();
        Assert.DoesNotContain(meta.McpPipeline.Tools.Keys, k => k.StartsWith("gortex__", StringComparison.Ordinal));
    }

    // ---- 9. Disable ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Disable_ThenRefresh_StripsTheToolsFromEverySession_AndBumpsTheGeneration()
    {
        using var fx = new Fx();
        fx.Pipeline.RegisterMcp("gortex", Server("gortex"));
        await fx.Pipeline.EnableForWorkdirAsync(
            "gortex", new DysonExtensionWorkdir(fx.Host.WorkDirectoryId, fx.Root, true, DysonCustomMcpIncludeMode.Include),
            startNow: false, default);
        fx.AddExtensionSlot(DysonCustomMcpIncludeMode.Include);
        using var http = new HttpClient();
        var a = fx.Session(http);
        var b = fx.Session(http);
        Assert.Contains("gortex__search", a.McpPipeline.Tools.Keys);
        Assert.Contains("gortex__search", b.McpPipeline.Tools.Keys);
        var generation = a.SystemPromptGeneration;

        var disabled = await fx.Pipeline.DisableForWorkdirAsync("gortex", fx.Host.WorkDirectoryId, default);
        Assert.True(disabled.IsSuccess);
        Assert.Empty(fx.Pipeline.GetServerConfigs(fx.Host.WorkDirectoryId, fx.Root));
        await fx.Host.RefreshAsync(); // what the live host's updater runs

        Assert.DoesNotContain("gortex__search", a.McpPipeline.Tools.Keys);
        Assert.DoesNotContain("gortex__search", b.McpPipeline.Tools.Keys);
        Assert.False(fx.Host.IsCustomTool("gortex__search"));
        Assert.Empty(fx.Host.GetStatuses());
        Assert.True(a.SystemPromptGeneration > generation);
    }

    // ---- 10. Holds ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task EnableStartNow_HoldsTheHost_DisableAndUnregisterRelease()
    {
        using var fx = new Fx();
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        pipeline.RegisterMcp("gortex", Server("gortex"));
        var wd = Guid.NewGuid();
        // mcpActive=false: the hold's refresh never launches the (fake) server.
        var workdir = new DysonExtensionWorkdir(wd, fx.Root, false, DysonCustomMcpIncludeMode.Discover);

        DysonCustomMcpHostRegistry.Retain(wd, fx.Root, mcpActive: false); // a session
        Assert.True((await pipeline.EnableForWorkdirAsync("gortex", workdir, startNow: true, default)).IsSuccess);
        Assert.True((await pipeline.EnableForWorkdirAsync("gortex", workdir, startNow: true, default)).IsSuccess); // idempotent
        await DysonCustomMcpHostRegistry.ReleaseAsync(wd); // last session closes
        Assert.True(DysonCustomMcpHostRegistry.TryGet(wd, out _));
        Assert.Equal(0, pipeline.GetAttachedSessionCount(wd));
        var status = Assert.Single(pipeline.GetStatuses("gortex"));
        Assert.Equal(wd, status.WorkDirectoryId);
        Assert.NotNull(status.State);

        Assert.True((await pipeline.DisableForWorkdirAsync("gortex", wd, default)).IsSuccess);
        Assert.False(DysonCustomMcpHostRegistry.TryGet(wd, out _));
        Assert.False(pipeline.IsEnabled("gortex", wd));
        Assert.Empty(pipeline.GetStatuses("gortex"));

        var wd2 = Guid.NewGuid();
        await pipeline.EnableForWorkdirAsync("gortex", workdir, startNow: true, default);
        await pipeline.EnableForWorkdirAsync("gortex", workdir with { WorkDirectoryId = wd2 }, startNow: true, default);
        Assert.True(DysonCustomMcpHostRegistry.TryGet(wd, out _));
        Assert.True(DysonCustomMcpHostRegistry.TryGet(wd2, out _));

        await pipeline.UnregisterMcpAsync("gortex");
        Assert.False(DysonCustomMcpHostRegistry.TryGet(wd, out _));
        Assert.False(DysonCustomMcpHostRegistry.TryGet(wd2, out _));
        Assert.Empty(pipeline.GetEnabledWorkdirs("gortex"));
        Assert.True((await pipeline.EnableForWorkdirAsync("gortex", workdir, startNow: true, default)).IsError);
    }

    // ---- 11. Fingerprint / targeted restart ---------------------------------------------------------------------

    [Fact]
    public void Fingerprint_IgnoresIncludeModeRawJsonAndDisabled_ButNotTheLaunch()
    {
        var baseline = Launch();
        var fp = DysonCustomMcpHost.Fingerprint(baseline);

        Assert.Equal(fp, DysonCustomMcpHost.Fingerprint(Launch(includeMode: DysonCustomMcpIncludeMode.Include)));
        Assert.Equal(fp, DysonCustomMcpHost.Fingerprint(Launch(rawJson: """{ "command" : "gortex" }""")));
        Assert.Equal(fp, DysonCustomMcpHost.Fingerprint(Launch(disabled: true)));
        Assert.NotEqual(fp, DysonCustomMcpHost.Fingerprint(Launch(args: ["mcp", "--tools", "full"])));
        Assert.NotEqual(fp, DysonCustomMcpHost.Fingerprint(Launch(env: new() { ["DYSON_GORTEX_CONFIG_SHA"] = "b" })));
        Assert.NotEqual(fp, DysonCustomMcpHost.Fingerprint(Launch(env: new() { ["DYSON_GORTEX_CONFIG_SHA"] = "a", ["X"] = "1" })));
        // Length-prefixed: moving text between args is a different launch.
        Assert.NotEqual(
            DysonCustomMcpHost.Fingerprint(Launch(args: ["ab", "c"])),
            DysonCustomMcpHost.Fingerprint(Launch(args: ["a", "bc"])));

        Assert.False(DysonCustomMcpHost.NeedsReconnect(fp, previousLive: true, fp, forced: false));
        Assert.True(DysonCustomMcpHost.NeedsReconnect(fp, previousLive: true, fp, forced: true));
        Assert.True(DysonCustomMcpHost.NeedsReconnect(fp, previousLive: false, fp, forced: false));
        Assert.True(DysonCustomMcpHost.NeedsReconnect(fp, previousLive: true, "other", forced: false));
        Assert.True(DysonCustomMcpHost.NeedsReconnect(null, previousLive: true, fp, forced: false));
    }

    [Fact]
    public async Task RequestRestart_MarksOnlyThatServer_NullMarksAll()
    {
        using var fx = new Fx();
        Assert.True(fx.Host.RequestRestart("gortex").IsSuccess);
        var one = fx.Host.PromptUpdater.TakePendingRestarts();
        Assert.False(one.All);
        Assert.Equal(["gortex"], one.Ids.ToArray());

        var empty = fx.Host.PromptUpdater.TakePendingRestarts();
        Assert.False(empty.All);
        Assert.Empty(empty.Ids);

        Assert.True(fx.Host.RequestRestart().IsSuccess);
        Assert.True(fx.Host.PromptUpdater.TakePendingRestarts().All);

        await fx.Host.DisposeAsync();
        Assert.True(fx.Host.RequestRestart("gortex").IsError);
    }

    // ---- 12. Crash backoff --------------------------------------------------------------------------------------

    [Fact]
    public void NextRestartDelay_Is2_10_60_ThenStops_AndResetsAfterTenQuietMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(TimeSpan.FromSeconds(2), DysonCustomMcpHost.NextRestartDelay([], now));
        Assert.Equal(TimeSpan.FromSeconds(10), DysonCustomMcpHost.NextRestartDelay([now.AddMinutes(-1)], now));
        Assert.Equal(TimeSpan.FromSeconds(60),
            DysonCustomMcpHost.NextRestartDelay([now.AddMinutes(-2), now.AddMinutes(-1)], now));
        Assert.Null(DysonCustomMcpHost.NextRestartDelay(
            [now.AddMinutes(-3), now.AddMinutes(-2), now.AddMinutes(-1)], now));

        // Attempts older than the window no longer count.
        Assert.Equal(TimeSpan.FromSeconds(2), DysonCustomMcpHost.NextRestartDelay(
            [now.AddMinutes(-13), now.AddMinutes(-12), now.AddMinutes(-11)], now));
        Assert.Equal(TimeSpan.FromSeconds(10), DysonCustomMcpHost.NextRestartDelay(
            [now.AddMinutes(-12), now.AddMinutes(-11), now.AddMinutes(-1)], now));
    }

    [Fact]
    public void ProtocolErrorResponse_IsFormattedWithItsErrorCode()
    {
        var ex = new McpProtocolException("Request failed (remote): repository is not tracked", (McpErrorCode)(-32000));
        ex.Data["error_code"] = "repo_not_tracked";

        var text = DysonCustomMcpClientFactory.FormatProtocolError(ex);

        Assert.Contains("repository is not tracked", text, StringComparison.Ordinal);
        Assert.Contains("error_code: repo_not_tracked", text, StringComparison.Ordinal);
        Assert.Contains("-32000", text, StringComparison.Ordinal);
        Assert.DoesNotContain("error_code", DysonCustomMcpClientFactory.FormatProtocolError(
            new McpProtocolException("plain", (McpErrorCode)(-32000))), StringComparison.Ordinal);
    }

    // ---- 13. DisposeAll -----------------------------------------------------------------------------------------

    [Fact]
    public async Task DisposeAllAsync_EmptiesTheRegistry_AndDisposesEveryHost()
    {
        using var fx = new Fx();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var hostA = DysonCustomMcpHostRegistry.Retain(a, fx.Root, mcpActive: false);
        DysonCustomMcpHostRegistry.Retain(a, fx.Root, mcpActive: false);
        var hostB = DysonCustomMcpHostRegistry.Retain(b, fx.Root, mcpActive: false);

        await DysonCustomMcpHostRegistry.DisposeAllAsync();

        Assert.False(DysonCustomMcpHostRegistry.TryGet(a, out _));
        Assert.False(DysonCustomMcpHostRegistry.TryGet(b, out _));
        Assert.True(hostA.RequestRestart().IsError); // disposed
        Assert.True(hostB.RequestRestart().IsError);
        await DysonCustomMcpHostRegistry.ReleaseAsync(a); // late release of a drained id is a no-op
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private static DysonExtensionMcpServer Server(string id) =>
        new(id, root => new DysonMcpClientConnectionOptions
        {
            ServerId = id,
            Transport = DysonCustomMcpTransportKind.Stdio,
            Command = "SECRET-CMD-gortex.exe",
            Args = ["mcp", root],
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SECRET_ENV"] = "SECRET-VALUE" },
            Cwd = root,
        });

    private static DysonCustomMcpServerConfig Launch(
        DysonCustomMcpIncludeMode includeMode = DysonCustomMcpIncludeMode.Discover,
        string rawJson = "{}",
        bool disabled = false,
        string[]? args = null,
        Dictionary<string, string>? env = null) =>
        new()
        {
            ServerId = "gortex",
            ExtensionId = "gortex",
            Transport = DysonCustomMcpTransportKind.Stdio,
            IncludeMode = includeMode,
            RawJson = rawJson,
            Disabled = disabled,
            Command = "gortex",
            Args = args ?? ["mcp", "--proxy"],
            Env = env ?? new Dictionary<string, string>(StringComparer.Ordinal) { ["DYSON_GORTEX_CONFIG_SHA"] = "a" },
            Cwd = "/repo",
        };

    /// <summary>Temp work root plus a host wired to its own pipeline (never the process-wide one).</summary>
    private sealed class Fx : IDisposable
    {
        public Fx()
        {
            Root = Path.Combine(Path.GetTempPath(), "dyson-ext-mcp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            Pipeline = new DysonRuntimeExtensionMcpPipeline();
            Host = new DysonCustomMcpHost(Guid.NewGuid(), Root, mcpActive: true, Pipeline);
            Config = new DysonAgentSessionConfig { CustomMcpHost = Host };
        }

        public string Root { get; }

        public DysonRuntimeExtensionMcpPipeline Pipeline { get; }

        public DysonCustomMcpHost Host { get; }

        public DysonAgentSessionConfig Config { get; }

        /// <summary>Seeds the gortex extension slot as connected with one tool, as a refresh would.</summary>
        public void AddExtensionSlot(DysonCustomMcpIncludeMode mode) =>
            Host.SetSlotForTest(
                Launch(includeMode: mode),
                [new DysonMcpTool
                {
                    Name = "gortex__search",
                    Description = "[MCP:gortex] search",
                    InputSchemaJson = """{"type":"object","properties":{"q":{"type":"string"}}}""",
                }]);

        public OpenAiCompatibleAgentSession Session(HttpClient http, string mode = DysonAgentModes.Work)
        {
            var entity = new DysonModelProviderEntity
            {
                Id = Guid.NewGuid(),
                DisplayName = "test",
                ProviderKind = DysonProviderKinds.OpenAICompatible,
                BaseUrl = "https://api.openai.com/v1",
                ApiKey = "sk-test",
                OpenAiApiMode = DysonOpenAiApiModes.Completions,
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
            Pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // best-effort temp cleanup
            }
        }
    }
}
