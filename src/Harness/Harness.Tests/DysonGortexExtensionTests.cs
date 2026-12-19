using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan 558 tests 14–16 (D7: proxy launch, daemon env/config builders, settings validation/round trip).</summary>
public class DysonGortexExtensionTests
{
    // 14. BuildLaunch (D7 proxy)
    [Fact]
    public async Task BuildLaunch_is_proxy_with_private_xdg_env_and_absolute_command()
    {
        using var dir = new TempDir();
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var ext = new DysonGortexExtension(pipeline, new HttpClient(), Path.Combine(dir.Path, "extensions"));
        var workRoot = Path.Combine(dir.Path, "my \"repo\" with spaces");

        var launch = ext.BuildLaunch(workRoot);

        Assert.Equal(DysonCustomMcpTransportKind.Stdio, launch.Transport);
        Assert.Equal("gortex", launch.ServerId);
        Assert.True(Path.IsPathFullyQualified(launch.Command!));
        Assert.StartsWith(Path.Combine(dir.Path, "extensions", "gortex"), launch.Command!);
        Assert.Equal(new[] { "mcp", "--proxy", "--tools", "agent", "--tools-mode", "hide" }, launch.Args);
        Assert.Equal(workRoot, launch.Cwd);

        var xdg = Path.Combine(dir.Path, "extensions", "gortex", "xdg");
        Assert.Equal(Path.Combine(xdg, "config"), launch.Env["XDG_CONFIG_HOME"]);
        Assert.Equal(Path.Combine(xdg, "data"), launch.Env["XDG_DATA_HOME"]);
        Assert.Equal(Path.Combine(xdg, "cache"), launch.Env["XDG_CACHE_HOME"]);
        Assert.Equal("0", launch.Env["GORTEX_AUTOSTART"]);
        Assert.Equal("1", launch.Env["DO_NOT_TRACK"]);
        Assert.Equal("60s", launch.Env["GORTEX_MCP_TOOL_TIMEOUT"]);
        Assert.DoesNotContain(launch.Env.Keys, k => k.StartsWith("GORTEX_ALLOW_LOCAL", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(launch.Env.Keys, k => k.Contains("SHA", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Configure_changes_proxy_args_and_registers_with_pipeline()
    {
        using var dir = new TempDir();
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var ext = new DysonGortexExtension(pipeline, new HttpClient(), dir.Path);

        var ok = ext.Configure(new JsonObject { ["toolsPreset"] = "nav", ["toolsMode"] = "defer" });

        Assert.True(ok.IsSuccess, ok.IsError ? ok.Error : "");
        Assert.Equal(new[] { "mcp", "--proxy", "--tools", "nav", "--tools-mode", "defer" }, ext.BuildLaunch(dir.Path).Args);
        Assert.Equal("nav", ext.GetSettings()["toolsPreset"]!.GetValue<string>());
        Assert.Equal(4096, ext.GetSettings()["memoryLimitMiB"]!.GetValue<int>());
    }

    // Daemon env + config builders (D7)
    [Fact]
    public void Daemon_env_and_config_files_never_allow_local_or_embedded()
    {
        var xdg = new DysonGortexXdg(Path.Combine(Path.GetTempPath(), "x"));
        var options = DysonGortexSettings.ToOptions(DysonGortexSettings.Validate(new JsonObject
        {
            ["toolsAllow"] = new JsonArray("search_symbols"),
            ["exclude"] = new JsonArray("node_modules/"),
            ["semanticSearch"] = false,
            ["indexWorkers"] = 4,
        }).Value);

        var env = DysonGortexSettings.BuildDaemonEnv(options, xdg);
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("GORTEX_ALLOW_LOCAL", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("0", env["GORTEX_AUTOSTART"]);
        Assert.Equal("1", env["DO_NOT_TRACK"]);
        Assert.Equal("0", env["GORTEX_POTION_DOWNLOAD"]);
        Assert.Equal("4096MiB", env["GOMEMLIMIT"]);
        Assert.Equal("4", env["GORTEX_INDEX_WORKERS"]);
        Assert.Equal("demand", env["GORTEX_LSP_SWEEP"]);
        Assert.Equal(xdg.Cache, env["XDG_CACHE_HOME"]);

        // An ambient GORTEX_ALLOW_LOCAL_* never leaks through the curated base.
        var process = DysonGortexSettings.BuildProcessEnv(
            [new("PATH", "/bin"), new("GORTEX_ALLOW_LOCAL_PROVIDERS", "1"), new("GORTEX_AUTOSTART", "1")], env);
        Assert.Equal("/bin", process["PATH"]);
        Assert.False(process.ContainsKey("GORTEX_ALLOW_LOCAL_PROVIDERS"));
        Assert.Equal("0", process["GORTEX_AUTOSTART"]);

        var withDownloads = DysonGortexSettings.ToOptions(DysonGortexSettings.Validate(
            new JsonObject { ["allowModelDownloads"] = true, ["memoryLimitMiB"] = 0 }).Value);
        var env2 = DysonGortexSettings.BuildDaemonEnv(withDownloads, xdg);
        Assert.False(env2.ContainsKey("GORTEX_POTION_DOWNLOAD"));
        Assert.False(env2.ContainsKey("GOMEMLIMIT"));

        var config = JsonNode.Parse(DysonGortexSettings.BuildConfigYaml(options, ["/r/one", "/r/two"]))!;
        Assert.False(config["mcp"]!["allow_embedded"]!.GetValue<bool>());
        Assert.Equal("node_modules/", config["exclude"]![0]!.GetValue<string>());
        Assert.Equal("/r/two", config["repos"]![1]!["path"]!.GetValue<string>());

        var op = JsonNode.Parse(DysonGortexSettings.BuildOperatorYaml(options))!;
        Assert.Equal("search_symbols", op["mcp"]!["tools"]!["allow"]![0]!.GetValue<string>());
        Assert.Equal(new[] { "edit_file", "write_file", "read_file" },
            op["mcp"]!["tools"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.False(op["semantic"]!["enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void Daemon_start_info_uses_argument_list_no_shell_and_curated_env()
    {
        var binary = Path.Combine(Path.GetTempPath(), "g dir", "gortex");
        var psi = DysonGortexDaemon.BuildStartInfo(binary, ["track", "--wait", "--wait-timeout", "600s", "/a b/\"c\""], "/x",
            new Dictionary<string, string> { ["GORTEX_AUTOSTART"] = "0" });

        Assert.False(psi.UseShellExecute);
        Assert.Equal(Path.GetFullPath(binary), psi.FileName);
        Assert.Equal(new[] { "track", "--wait", "--wait-timeout", "600s", "/a b/\"c\"" }, psi.ArgumentList);
        Assert.Equal("0", psi.Environment["GORTEX_AUTOSTART"]);
        Assert.DoesNotContain(psi.Environment.Keys, k => k.StartsWith("GORTEX_ALLOW_LOCAL", StringComparison.OrdinalIgnoreCase));
        Assert.True(psi.RedirectStandardInput && psi.RedirectStandardOutput && psi.RedirectStandardError);
    }

    [Fact]
    public void Daemon_config_sha_changes_only_for_daemon_scope_settings()
    {
        var xdg = new DysonGortexXdg("/x");
        var baseSha = DysonGortexSettings.DaemonConfigSha(DysonGortexSettings.DefaultOptions(), xdg);
        Sha(baseSha, new JsonObject { ["toolsPreset"] = "full", ["toolsMode"] = "defer" }, equal: true);
        Sha(baseSha, new JsonObject { ["semanticSearch"] = false }, equal: false);
        Sha(baseSha, new JsonObject { ["memoryLimitMiB"] = 2048 }, equal: false);
        Sha(baseSha, new JsonObject { ["exclude"] = new JsonArray("dist/") }, equal: false);

        foreach (var d in DysonGortexSettings.Descriptors)
        {
            var proxy = d.Key is "toolsPreset" or "toolsMode";
            Assert.Equal(proxy ? DysonExtensionRestartScope.Proxies : DysonExtensionRestartScope.Daemon, d.Restarts);
        }

        Assert.DoesNotContain(DysonGortexSettings.Descriptors, d => d.Key == "watch");

        static void Sha(string baseSha, JsonObject s, bool equal)
        {
            var sha = DysonGortexSettings.DaemonConfigSha(
                DysonGortexSettings.ToOptions(DysonGortexSettings.Validate(s).Value), new DysonGortexXdg("/x"));
            Assert.Equal(equal, sha == baseSha);
        }
    }

    [Fact]
    public void Crash_backoff_is_2_10_60_then_stops_and_resets_after_quiet_window()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromSeconds(2), DysonGortexDaemon.NextRestartDelay([], now));
        Assert.Equal(TimeSpan.FromSeconds(10), DysonGortexDaemon.NextRestartDelay([now.AddMinutes(-1)], now));
        Assert.Equal(TimeSpan.FromSeconds(60), DysonGortexDaemon.NextRestartDelay([now.AddMinutes(-2), now.AddMinutes(-1)], now));
        Assert.Null(DysonGortexDaemon.NextRestartDelay([now.AddMinutes(-3), now.AddMinutes(-2), now.AddMinutes(-1)], now));
        Assert.Equal(TimeSpan.FromSeconds(2),
            DysonGortexDaemon.NextRestartDelay([now.AddMinutes(-13), now.AddMinutes(-12), now.AddMinutes(-11)], now));
    }

    // Fix F2 item 1: track exit 75 = retry (state stays Tracking), only other failures are errors.
    [Fact]
    public void Track_exit_75_retries_with_capped_backoff_and_other_exits_fail()
    {
        Assert.Equal(DysonGortexDaemon.TrackOutcome.Ready, DysonGortexDaemon.ClassifyTrackExit(0));
        Assert.Equal(DysonGortexDaemon.TrackOutcome.Retry, DysonGortexDaemon.ClassifyTrackExit(75));
        Assert.Equal(DysonGortexDaemon.TrackOutcome.Fail, DysonGortexDaemon.ClassifyTrackExit(1));
        Assert.Equal(DysonGortexDaemon.TrackOutcome.Fail, DysonGortexDaemon.ClassifyTrackExit(4));
        Assert.Equal(DysonGortexDaemon.TrackOutcome.Fail, DysonGortexDaemon.ClassifyTrackExit(null)); // timeout / cancel

        Assert.Equal(new[] { 1, 2, 4, 8, 15, 15 },
            Enumerable.Range(0, 6).Select(i => (int)DysonGortexDaemon.TrackRetryDelay(i).TotalSeconds).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(15), DysonGortexDaemon.TrackRetryDelay(int.MaxValue));
    }

    // Fix F2 item 3 (bug M1): an intentional stop wins over queued restarts; no work directory → no start.
    [Fact]
    public async Task Daemon_does_not_start_without_workdirs_or_after_an_intentional_stop()
    {
        using var dir = new TempDir();
        await using var daemon = new DysonGortexDaemon(Path.Combine(dir.Path, "gortex"), () => null);

        var empty = await daemon.EnsureStartedAsync(CancellationToken.None);
        Assert.Equal(DysonGortexDaemon.NoWorkdirsMessage, empty.Error);
        Assert.Equal(DysonExtensionDaemonState.Stopped, daemon.GetStatus().DaemonState);

        daemon.SetWorkdir(Guid.NewGuid(), dir.Path);
        var generation = daemon.StopGeneration; // what a crash restart / ApplyOptions restart captures
        await daemon.StopAsync();
        var queued = await daemon.StartIfCurrentAsync(generation, CancellationToken.None);

        Assert.Equal(DysonGortexDaemon.StoppedMessage, queued.Error);
        Assert.Equal(DysonExtensionDaemonState.Stopped, daemon.GetStatus().DaemonState);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "gortex", "xdg")));
    }

    // Fix F2 item 4 (bug M3): a host prepare for a work directory the pipeline does not have enabled is refused.
    [Fact]
    public async Task Prepare_refuses_a_workdir_that_is_not_enabled_and_does_not_re_add_it()
    {
        using var dir = new TempDir();
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var ext = new DysonGortexExtension(pipeline, new HttpClient(), dir.Path);
        Assert.True(ext.Configure(null).IsSuccess);
        var prepare = pipeline.FindServer("gortex", "gortex")!.PrepareAsync!;
        var wd = Guid.NewGuid();

        var result = await prepare(wd, dir.Path, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Empty(ext.GetRuntimeStatus().Workdirs);
    }

    // Fix F3 security H1-b: Gortex tells repos apart by folder name, so a same-name (ignoring case) second folder is refused.
    [Fact]
    public async Task Enable_refuses_a_second_workdir_with_the_same_folder_name()
    {
        using var dir = new TempDir();
        var app = Directory.CreateDirectory(Path.Combine(dir.Path, "x", "app")).FullName;
        var upper = Directory.CreateDirectory(Path.Combine(dir.Path, "y", "App")).FullName;
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var ext = new DysonGortexExtension(pipeline, new HttpClient(), Path.Combine(dir.Path, "ext"));
        Assert.True(ext.Configure(null).IsSuccess);
        var first = Guid.NewGuid();
        Assert.True((await ext.EnableForWorkdirAsync(
            new DysonExtensionWorkdir(first, app, true, DysonCustomMcpIncludeMode.Discover), startNow: false, default)).IsSuccess);

        var second = await ext.EnableForWorkdirAsync(
            new DysonExtensionWorkdir(Guid.NewGuid(), upper, true, DysonCustomMcpIncludeMode.Discover), startNow: false, default);

        Assert.True(second.IsError);
        Assert.Contains("same folder name", second.Error);
        Assert.Contains(app, second.Error);
        Assert.Single(pipeline.GetEnabledWorkdirs("gortex"));
        Assert.Single(ext.GetRuntimeStatus().Workdirs);
        // Re-enabling the same work directory is not a conflict with itself.
        Assert.True((await ext.EnableForWorkdirAsync(
            new DysonExtensionWorkdir(first, app, true, DysonCustomMcpIncludeMode.Include), startNow: false, default)).IsSuccess);
    }

    // Fix F3 security H1-d: a failed untrack while other work directories stay enabled restarts the daemon.
    [Fact]
    public async Task UntrackOrRestart_restarts_on_failure_and_stops_when_none_left()
    {
        var calls = new List<string>();
        Task<VoidResult<string>> Untrack(string r) { calls.Add("untrack " + r); return Task.FromResult(VoidResult<string>.AsError("gortex untrack timed out after 60 s.")); }
        Task<VoidResult<string>> Restart() { calls.Add("restart"); return Task.FromResult(VoidResult<string>.Success); }
        Task Stop() { calls.Add("stop"); return Task.CompletedTask; }

        var restarted = await DysonGortexExtension.UntrackOrRestartAsync("/r", () => 1, Untrack, Restart, Stop);
        Assert.True(restarted.IsSuccess);
        Assert.Equal(new[] { "untrack /r", "restart" }, calls);

        calls.Clear();
        var stopped = await DysonGortexExtension.UntrackOrRestartAsync("/r", () => 0, Untrack, Restart, Stop);
        Assert.True(stopped.IsSuccess);
        Assert.Equal(new[] { "untrack /r", "stop" }, calls);

        calls.Clear();
        var ok = await DysonGortexExtension.UntrackOrRestartAsync(
            "/r", () => 1, r => { calls.Add("untrack " + r); return Task.FromResult(VoidResult<string>.Success); }, Restart, Stop);
        Assert.True(ok.IsSuccess);
        Assert.Equal(new[] { "untrack /r" }, calls);

        var bothFailed = await DysonGortexExtension.UntrackOrRestartAsync(
            "/r", () => 1, Untrack, () => Task.FromResult(VoidResult<string>.AsError("no binary")), Stop);
        Assert.Contains("also failed: no binary", bothFailed.Error);
    }

    // Fix F2 item 6 (security M1): cmd.exe metacharacters in the binary path are refused on Windows only.
    [Theory]
    [InlineData('&')]
    [InlineData('|')]
    [InlineData('<')]
    [InlineData('>')]
    [InlineData('^')]
    [InlineData('%')]
    [InlineData('!')]
    [InlineData('"')]
    [InlineData('(')]
    [InlineData(')')]
    public void CheckLaunchPath_refuses_cmd_metacharacters_on_windows(char c)
    {
        var path = $@"C:\Users\a{c}b\AppData\Local\DysonDev\extensions\gortex\v0.64.14\gortex.exe";

        var refused = DysonGortexSettings.CheckLaunchPath(path, isWindows: true);

        Assert.True(refused.IsError);
        Assert.Contains($"'{c}'", refused.Error);
        Assert.Contains("move Dyson's data folder", refused.Error);
        Assert.True(DysonGortexSettings.CheckLaunchPath(path, isWindows: false).IsSuccess);
        Assert.True(DysonGortexSettings.CheckLaunchPath(
            @"C:\Users\Jane Doe\AppData\Local\DysonDev\extensions\gortex\v0.64.14\gortex.exe", isWindows: true).IsSuccess);
    }

    // Fix F2 item 9: default preset agent with Gortex's raw file tools denied (user-editable).
    [Fact]
    public void Defaults_are_agent_preset_with_file_tools_denied()
    {
        var options = DysonGortexSettings.DefaultOptions();
        Assert.Equal("agent", options.ToolsPreset);
        Assert.Equal(new[] { "edit_file", "write_file", "read_file" }, options.ToolsDeny);

        var op = JsonNode.Parse(DysonGortexSettings.BuildOperatorYaml(options))!;
        Assert.Equal(new[] { "edit_file", "write_file", "read_file" },
            op["mcp"]!["tools"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        // The user can unblock them: an explicit empty list wins over the default.
        var unblocked = DysonGortexSettings.ToOptions(DysonGortexSettings.Validate(
            new JsonObject { ["toolsDeny"] = new JsonArray("edit_file") }).Value);
        Assert.Equal(new[] { "edit_file" }, unblocked.ToolsDeny);
        Assert.Contains("readonly", DysonGortexSettings.Descriptors.Single(d => d.Key == "toolsPreset").Choices!);
    }

    // 15. Validation
    [Theory]
    [InlineData("""{"watch":true}""", "watch")]
    [InlineData("""{"toolsPreset":"everything"}""", "toolsPreset")]
    [InlineData("""{"toolsPreset":1}""", "toolsPreset")]
    [InlineData("""{"semanticSearch":"yes"}""", "semanticSearch")]
    [InlineData("""{"indexWorkers":65}""", "indexWorkers")]
    [InlineData("""{"indexWorkers":1.5}""", "indexWorkers")]
    [InlineData("""{"memoryLimitMiB":100}""", "memoryLimitMiB")]
    [InlineData("""{"toolTimeoutSeconds":4}""", "toolTimeoutSeconds")]
    [InlineData("""{"toolsAllow":["search symbols"]}""", "toolsAllow")]
    [InlineData("""{"toolsDeny":["Edit"]}""", "toolsDeny")]
    [InlineData("""{"toolsDeny":"edit"}""", "toolsDeny")]
    [InlineData("""{"exclude":[1]}""", "exclude")]
    public async Task Configure_rejects_bad_settings_and_keeps_live_settings(string json, string key)
    {
        using var dir = new TempDir();
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var ext = new DysonGortexExtension(pipeline, new HttpClient(), dir.Path);
        Assert.True(ext.Configure(new JsonObject { ["toolsPreset"] = "core" }).IsSuccess);

        var result = ext.Configure((JsonObject)JsonNode.Parse(json)!);

        Assert.True(result.IsError);
        Assert.Contains(key, result.Error);
        Assert.Equal("core", ext.GetSettings()["toolsPreset"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "gortex", "xdg")));
    }

    [Fact]
    public void Validate_accepts_boundaries_and_trims_list_items()
    {
        var ok = DysonGortexSettings.Validate(new JsonObject
        {
            ["memoryLimitMiB"] = 0,
            ["indexWorkers"] = 64,
            ["toolTimeoutSeconds"] = 600,
            ["toolsDeny"] = new JsonArray(" edit_file ", "", "rename_symbol"),
        });

        Assert.True(ok.IsSuccess, ok.IsError ? ok.Error : "");
        Assert.Equal(new[] { "edit_file", "rename_symbol" }, DysonGortexSettings.ToOptions(ok.Value).ToolsDeny);
        Assert.True(DysonGortexSettings.Validate(new JsonObject { ["memoryLimitMiB"] = 256 }).IsSuccess);
    }

    [Fact]
    public void WriteIfChanged_is_atomic_and_skips_identical_content()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "config", "gortex", "config.yaml");
        var content = DysonGortexSettings.BuildConfigYaml(DysonGortexSettings.DefaultOptions(), [dir.Path]);

        Assert.True(DysonGortexSettings.WriteIfChanged(path, content));
        var written = File.GetLastWriteTimeUtc(path);
        Assert.False(DysonGortexSettings.WriteIfChanged(path, content));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.False(doc.RootElement.GetProperty("mcp").GetProperty("allow_embedded").GetBoolean());
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(path)!));
    }

    // 16. Settings round trip through app_settings
    [Fact]
    public async Task Settings_round_trip_through_app_settings_drops_unknown_keys()
    {
        using var dir = new TempDir();
        var accessor = DysonTempDb.OpenMemoryAccessor(out var conn);
        await using var _ = conn;
        var stores = new DysonExtensionStores(
            DysonTempDb.Settings(accessor), DysonTempDb.WorkDirectories(accessor), DysonTempDb.WorkDirectoryConfigurations(accessor));
        var input = new JsonObject { ["toolsPreset"] = "agent", ["exclude"] = new JsonArray("dist/"), ["indexWorkers"] = 2 };

        await using (var pipeline = new DysonRuntimeExtensionMcpPipeline())
        await using (var service = new DysonExtensionService(
                         [new DysonGortexExtension(pipeline, new HttpClient(), dir.Path)], pipeline))
        {
            var saved = await service.SaveSettingsAsync("gortex", input, stores, CancellationToken.None);
            Assert.True(saved.IsSuccess, saved.IsError ? saved.Error : "");
        }

        var stored = await stores.Settings.GetSettingAsync(DysonAppSettingKeys.ExtensionSettings("gortex"));
        var withUnknown = (JsonObject)JsonNode.Parse(stored.Value!)!;
        withUnknown["watch"] = true; // a key from an older build
        await stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionSettings("gortex"), withUnknown.ToJsonString());

        await using var pipeline2 = new DysonRuntimeExtensionMcpPipeline();
        await using var service2 = new DysonExtensionService(
            [new DysonGortexExtension(pipeline2, new HttpClient(), dir.Path)], pipeline2);
        await service2.InitializeAsync(stores, CancellationToken.None);

        var view = service2.GetExtensions().Single();
        var expected = DysonGortexSettings.Validate(input).Value;
        Assert.True(JsonNode.DeepEquals(expected, view.Settings), view.Settings.ToJsonString());
        Assert.False(view.Settings.ContainsKey("watch"));
        Assert.Null(view.Error);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dyson-gortex-test-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // best-effort temp cleanup
            }
        }
    }
}
