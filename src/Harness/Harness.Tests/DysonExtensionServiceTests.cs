using System.Net.Http;
using System.Text.Json.Nodes;
using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan 558 tests 17–21: workdir config helpers, apply, init, impact, orphan sweep ownership.</summary>
[Collection("DysonCustomMcpHostRegistry")]
public class DysonExtensionServiceTests
{
    // 17. Workdir config helpers
    [Fact]
    public void WorkdirConfig_With_preserves_other_keys_and_TryGet_fails_closed()
    {
        var doc = new JsonObject { ["mcpActive"] = false, ["forkWorktree"] = true, ["extensions"] = new JsonObject { ["other"] = 1 } };

        var updated = DysonExtensionWorkdirConfig.With(doc, "gortex", true, DysonCustomMcpIncludeMode.Include);

        Assert.False(DysonWorkDirectoryConfig.TryGetMcpActive(updated));
        Assert.True(DysonWorkDirectoryConfig.TryGetForkWorktree(updated));
        Assert.Equal(1, updated["extensions"]!["other"]!.GetValue<int>());
        Assert.Equal((true, DysonCustomMcpIncludeMode.Include), DysonExtensionWorkdirConfig.TryGet(updated, "gortex"));
        Assert.Null(doc["extensions"]!["gortex"]); // input not mutated

        Assert.Equal((false, DysonCustomMcpIncludeMode.Discover), DysonExtensionWorkdirConfig.TryGet(null, "gortex"));
        Assert.Equal((false, DysonCustomMcpIncludeMode.Discover), DysonExtensionWorkdirConfig.TryGet(
            JsonNode.Parse("""{"extensions":{"gortex":{"enabled":"yes","includeMode":"include"}}}"""), "gortex"));
        Assert.Equal((true, DysonCustomMcpIncludeMode.Discover), DysonExtensionWorkdirConfig.TryGet(
            JsonNode.Parse("""{"extensions":{"gortex":{"enabled":true,"includeMode":"include"}}}"""), "gortex"));
        Assert.Equal((false, DysonCustomMcpIncludeMode.Discover), DysonExtensionWorkdirConfig.TryGet(
            JsonNode.Parse("""{"extensions":"broken"}"""), "gortex"));
    }

    // 18. Apply: one good row, one missing folder
    [Fact]
    public async Task ApplyWorkdirChanges_applies_good_rows_and_aggregates_errors()
    {
        using var db = new Db();
        var good = await db.AddWorkdirAsync("good");
        var bad = await db.AddWorkdirAsync("bad");
        Directory.Delete(db.PathOf("bad"));
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled("fake"), "true");
        var fake = new FakeExtension { Installed = true };
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService([fake], pipeline);
        await service.InitializeAsync(db.Stores, CancellationToken.None);

        var result = await service.ApplyWorkdirChangesAsync("fake",
        [
            new(good, true, DysonCustomMcpIncludeMode.Include),
            new(bad, true, DysonCustomMcpIncludeMode.Discover),
        ], db.Stores, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("1 of 2", result.Error);
        Assert.Contains("bad", result.Error);
        Assert.DoesNotContain("good", result.Error);
        var stored = await db.Stores.WorkDirectoryConfigs.GetAsync(good);
        Assert.Equal((true, DysonCustomMcpIncludeMode.Include), DysonExtensionWorkdirConfig.TryGet(stored.Value, "fake"));
        Assert.True(DysonWorkDirectoryConfig.TryGetMcpActive(stored.Value));
        var storedBad = await db.Stores.WorkDirectoryConfigs.GetAsync(bad);
        Assert.False(DysonExtensionWorkdirConfig.TryGet(storedBad.Value, "fake").Enabled);
        var enable = Assert.Single(fake.Enabled);
        Assert.Equal(good, enable.Workdir.WorkDirectoryId);
        Assert.True(enable.StartNow);

        var rows = await service.ListWorkdirsAsync("fake", db.Stores, CancellationToken.None);
        Assert.True(rows.IsSuccess);
        Assert.True(rows.Value.Single(r => r.WorkDirectoryId == good).Enabled);
        Assert.False(rows.Value.Single(r => r.WorkDirectoryId == bad).PathExists);

        var disable = await service.ApplyWorkdirChangesAsync("fake",
            [new(good, false, DysonCustomMcpIncludeMode.Include)], db.Stores, CancellationToken.None);
        Assert.True(disable.IsSuccess);
        Assert.Equal(new[] { good }, fake.Disabled);
    }

    // 19. Initialize
    [Fact]
    public async Task Initialize_not_installed_does_not_configure()
    {
        using var db = new Db();
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled("fake"), "true");
        var fake = new FakeExtension { Installed = false };
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService([fake], pipeline);

        await service.InitializeAsync(db.Stores, CancellationToken.None);

        Assert.Equal(0, fake.ConfigureCalls);
        Assert.Empty(fake.Enabled);
        Assert.False(service.GetExtensions().Single().InstallState.Installed);
    }

    [Fact]
    public async Task Initialize_installed_enabled_configures_and_records_without_starting()
    {
        using var db = new Db();
        var on = await db.AddWorkdirAsync("on");
        var off = await db.AddWorkdirAsync("off");
        await db.Stores.WorkDirectoryConfigs.UpsertAsync(on,
            DysonExtensionWorkdirConfig.With(null, "fake", true, DysonCustomMcpIncludeMode.Include));
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled("fake"), "true");
        var fake = new FakeExtension { Installed = true };
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService([fake], pipeline);

        await service.InitializeAsync(db.Stores, CancellationToken.None);

        Assert.Equal(1, fake.ConfigureCalls);
        var e = Assert.Single(fake.Enabled);
        Assert.Equal(on, e.Workdir.WorkDirectoryId);
        Assert.False(e.StartNow);
        Assert.Equal(DysonCustomMcpIncludeMode.Include, e.Workdir.IncludeMode);
        Assert.DoesNotContain(fake.Enabled, x => x.Workdir.WorkDirectoryId == off);
        Assert.Null(service.GetExtensions().Single().Error);
    }

    [Fact]
    public async Task Initialize_real_gortex_registers_and_records_enablement_without_holds()
    {
        using var db = new Db();
        var on = await db.AddWorkdirAsync("repo");
        await db.Stores.WorkDirectoryConfigs.UpsertAsync(on,
            DysonExtensionWorkdirConfig.With(null, "gortex", true, DysonCustomMcpIncludeMode.Discover));
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled("gortex"), "true");
        var extensions = Path.Combine(db.Root, "extensions");
        var binary = DysonGortexPins.ResolveCurrent().Pin?.BinaryName ?? "gortex";
        DysonExtensionInstallerTests.WriteInstall(Path.Combine(extensions, "gortex"), DysonGortexPins.Version,
            $$"""{"version":"{{DysonGortexPins.Version}}"}""", binary: true, binaryName: binary);
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService(
            [new DysonGortexExtension(pipeline, new HttpClient(), extensions)], pipeline);

        await service.InitializeAsync(db.Stores, CancellationToken.None);

        Assert.True(pipeline.IsEnabled("gortex", on));
        Assert.False(DysonCustomMcpHostRegistry.TryGet(on, out _));
        var view = service.GetExtensions().Single();
        Assert.True(view.InstallState.Installed);
        Assert.Equal(1, view.EnabledWorkdirCount);
        Assert.Equal(DysonExtensionDaemonState.Stopped, view.Runtime.DaemonState);
        Assert.Null(view.Error);
    }

    [Fact]
    public async Task Initialize_corrupt_settings_uses_defaults_and_surfaces_error()
    {
        using var db = new Db();
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled("fake"), "true");
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionSettings("fake"), "{ not json");
        var fake = new FakeExtension { Installed = true };
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService([fake], pipeline);

        await service.InitializeAsync(db.Stores, CancellationToken.None);

        var view = service.GetExtensions().Single();
        Assert.NotNull(view.Error);
        Assert.True(JsonNode.DeepEquals(DysonGortexSettings.Defaults(), view.Settings));
        Assert.Equal(1, fake.ConfigureCalls);
    }

    [Fact]
    public async Task SaveSettings_rejected_value_changes_nothing()
    {
        using var db = new Db();
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService([new FakeExtension { Installed = true }], pipeline);

        var result = await service.SaveSettingsAsync("fake", new JsonObject { ["indexWorkers"] = 999 }, db.Stores, CancellationToken.None);

        Assert.True(result.IsError);
        var stored = await db.Stores.Settings.GetSettingAsync(DysonAppSettingKeys.ExtensionSettings("fake"));
        Assert.Null(stored.Value);
    }

    // Fix F2 item 2: the final Changed of an install job already reports Installing == false.
    [Fact]
    public async Task Install_final_changed_reports_not_installing()
    {
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        var fake = new FakeExtension { Installed = false };
        await using var service = new DysonExtensionService([fake], pipeline);
        var finished = new TaskCompletionSource<DysonExtensionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += () =>
        {
            var view = service.GetExtensions().Single();
            if (view.InstallProgress is null)
                finished.TrySetResult(view);
        };

        Assert.True(service.StartInstall("fake").IsSuccess);
        var last = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(last.Installing);
        Assert.Null(last.InstallError);
    }

    // Fix F3 bug 1: an exception after the install (state probe, RequestRestart) must not leave Installing stuck.
    [Fact]
    public async Task Install_that_throws_still_clears_installing_and_reports_the_error()
    {
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        var fake = new FakeExtension { Installed = false, ThrowOnInstallState = true };
        await using var service = new DysonExtensionService([fake], pipeline);
        var finished = new TaskCompletionSource<DysonExtensionView>(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += () =>
        {
            var view = service.GetExtensions().Single();
            if (view.InstallProgress is null && !view.Installing)
                finished.TrySetResult(view);
        };

        Assert.True(service.StartInstall("fake").IsSuccess);
        var last = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(last.Installing);
        Assert.Contains("probe exploded", last.InstallError);
        Assert.True(service.StartInstall("fake").IsSuccess); // not stuck: a retry starts
    }

    // Fix F3 security H1-b: a second work directory with the same folder name (ignoring case) is refused.
    [Fact]
    public async Task ApplyWorkdirChanges_refuses_a_second_folder_with_the_same_name()
    {
        using var db = new Db();
        var first = await db.AddWorkdirAsync(Path.Combine("x", "app"));
        var second = await db.AddWorkdirAsync(Path.Combine("y", "App"));
        var other = await db.AddWorkdirAsync("other");
        await db.Stores.WorkDirectoryConfigs.UpsertAsync(first,
            DysonExtensionWorkdirConfig.With(null, "fake", true, DysonCustomMcpIncludeMode.Discover));
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var service = new DysonExtensionService([new FakeExtension { Installed = true }], pipeline);

        var result = await service.ApplyWorkdirChangesAsync("fake",
            [new(second, true, DysonCustomMcpIncludeMode.Discover), new(other, true, DysonCustomMcpIncludeMode.Discover)],
            db.Stores, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("same folder name", result.Error);
        Assert.Contains(db.PathOf(Path.Combine("x", "app")), result.Error);
        Assert.Contains("1 of 2", result.Error);
        var stored = await db.Stores.WorkDirectoryConfigs.GetAsync(second);
        Assert.False(DysonExtensionWorkdirConfig.TryGet(stored.Value, "fake").Enabled);
        Assert.True(DysonExtensionWorkdirConfig.TryGet((await db.Stores.WorkDirectoryConfigs.GetAsync(other)).Value, "fake").Enabled);

        // Disabling the first in the same batch frees the name.
        var swapped = await service.ApplyWorkdirChangesAsync("fake",
            [new(first, false, DysonCustomMcpIncludeMode.Discover), new(second, true, DysonCustomMcpIncludeMode.Discover)],
            db.Stores, CancellationToken.None);
        Assert.True(swapped.IsSuccess, swapped.IsError ? swapped.Error : "");
    }

    // Fix F2 item 5 (bug M2): deleting a work directory disables its live extensions even without the DB row.
    [Fact]
    public async Task OnWorkdirDeleted_disables_enabled_extensions_and_ignores_others()
    {
        using var db = new Db();
        var gone = await db.AddWorkdirAsync("gone");
        var other = await db.AddWorkdirAsync("other");
        await db.Stores.WorkDirectoryConfigs.UpsertAsync(gone,
            DysonExtensionWorkdirConfig.With(null, "fake", true, DysonCustomMcpIncludeMode.Discover));
        await db.Stores.Settings.SetSettingAsync(DysonAppSettingKeys.ExtensionEnabled("fake"), "true");
        await using var pipeline = new DysonRuntimeExtensionMcpPipeline();
        var fake = new FakeExtension { Installed = true, Pipeline = pipeline };
        await using var service = new DysonExtensionService([fake], pipeline);
        await service.InitializeAsync(db.Stores, CancellationToken.None);
        Assert.True(pipeline.IsEnabled("fake", gone));

        Assert.True((await db.Stores.WorkDirectories.DeleteAsync(gone)).IsSuccess);
        var result = await service.OnWorkdirDeletedAsync(gone, CancellationToken.None);
        var unrelated = await service.OnWorkdirDeletedAsync(other, CancellationToken.None);

        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.True(unrelated.IsSuccess);
        Assert.Equal(new[] { gone }, fake.Disabled);
        Assert.False(pipeline.IsEnabled("fake", gone));
    }

    // 20. DescribeImpact
    [Fact]
    public void DescribeImpact_counts_sessions_only_for_exposure_changes()
    {
        var a = Row("a", enabled: false, DysonCustomMcpIncludeMode.Discover, sessions: 2);
        var b = Row("b", enabled: true, DysonCustomMcpIncludeMode.Discover, sessions: 3);
        var c = Row("c", enabled: true, DysonCustomMcpIncludeMode.Include, sessions: 5);
        var d = Row("d", enabled: false, DysonCustomMcpIncludeMode.Discover, sessions: 7);
        var e = Row("e", enabled: true, DysonCustomMcpIncludeMode.Include, sessions: 11);

        var impact = DysonExtensionService.DescribeImpact([a, b, c, d, e],
        [
            new(a.WorkDirectoryId, true, DysonCustomMcpIncludeMode.Discover),   // enable → 2
            new(b.WorkDirectoryId, true, DysonCustomMcpIncludeMode.Include),    // mode change → 3
            new(c.WorkDirectoryId, true, DysonCustomMcpIncludeMode.Include),    // unchanged
            new(d.WorkDirectoryId, false, DysonCustomMcpIncludeMode.Include),   // still off, mode saved ahead
            new(e.WorkDirectoryId, false, DysonCustomMcpIncludeMode.Include),   // disable → 11
        ]);

        Assert.Equal(16, impact.AffectedSessions);
        Assert.Equal(new[] { "a", "b", "e" }, impact.Rows.Select(r => r.Name).ToArray());
        Assert.True(impact.AnyEnabling);
        Assert.True(impact.AnyDiscover);
        Assert.True(impact.Rows.Single(r => r.Name == "e").Disabling);
        Assert.True(impact.Rows.Single(r => r.Name == "b").IncludeModeChanged);
    }

    // 21. Orphan sweep ownership
    [Fact]
    public void IsOwnedBinary_only_under_root_and_fails_closed()
    {
        var root = Path.Combine(Path.GetTempPath(), "DysonTest", "extensions", "gortex");
        Assert.True(DysonExtensionProcessSweep.IsOwnedBinary(Path.Combine(root, "v0.64.14", "gortex.exe"), root));
        Assert.True(DysonExtensionProcessSweep.IsOwnedBinary(Path.Combine(root, "v0.64.14", "gortex.exe"), root + Path.DirectorySeparatorChar));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary(Path.Combine(root + "-evil", "gortex.exe"), root));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary(Path.Combine(Path.GetTempPath(), "gortex.exe"), root));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary(Path.Combine(root, "..", "gortex.exe"), root));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary(root, root));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary(null, root));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary("", root));
        Assert.False(DysonExtensionProcessSweep.IsOwnedBinary(Path.Combine(root, "gortex"), null));

        var upper = Path.Combine(root.ToUpperInvariant(), "v1", "gortex");
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), DysonExtensionProcessSweep.IsOwnedBinary(upper, root));
    }

    private static DysonExtensionWorkdirRow Row(string name, bool enabled, DysonCustomMcpIncludeMode mode, int sessions) =>
        new(Guid.NewGuid(), name, "/" + name, true, true, enabled, mode, null, 0, sessions, null, null, null);

    /// <summary>Records service calls; no processes, no pipeline registration.</summary>
    private sealed class FakeExtension : IDysonExtension
    {
        public bool Installed { get; set; }
        public bool ThrowOnInstallState { get; set; }
        /// <summary>When set, Configure registers a (never started) server and enable/disable go through the pipeline.</summary>
        public DysonRuntimeExtensionMcpPipeline? Pipeline { get; init; }
        public int ConfigureCalls { get; private set; }
        public List<(DysonExtensionWorkdir Workdir, bool StartNow)> Enabled { get; } = [];
        public List<Guid> Disabled { get; } = [];
        private JsonObject _settings = DysonGortexSettings.Defaults();

        public string Id => "fake";
        public event Action? Changed { add { } remove { } }

        public DysonExtensionInfo GetInfo() =>
            new("fake", "Fake", "", "v1", true, "https://example.test", "MIT", DysonExtensionPlatformSupport.Supported, null);

        public Task<DysonExtensionInstallState> GetInstallStateAsync(CancellationToken ct) =>
            ThrowOnInstallState
                ? throw new InvalidOperationException("probe exploded")
                : Task.FromResult(Installed ? new DysonExtensionInstallState(true, "v1", false, null) : DysonExtensionInstallState.NotInstalled);

        public Task<VoidResult<string>> InstallAsync(IProgress<DysonExtensionInstallProgress>? progress, CancellationToken ct) =>
            Task.FromResult(VoidResult<string>.Success);

        public Task<VoidResult<string>> UninstallAsync(CancellationToken ct) => Task.FromResult(VoidResult<string>.Success);

        public IReadOnlyList<DysonExtensionSettingDescriptor> GetSettingDescriptors() => DysonGortexSettings.Descriptors;

        public JsonObject GetSettings() => (JsonObject)_settings.DeepClone();

        public Result<JsonObject, string> ValidateSettings(JsonObject? settings) => DysonGortexSettings.Validate(settings);

        public VoidResult<string> Configure(JsonObject? settings)
        {
            var v = DysonGortexSettings.Validate(settings);
            if (v.IsError)
                return VoidResult<string>.AsError(v.Error);
            ConfigureCalls++;
            _settings = v.Value;
            return Pipeline?.RegisterMcp("fake", new DysonExtensionMcpServer("fake", root => new DysonMcpClientConnectionOptions
            {
                ServerId = "fake",
                Transport = DysonCustomMcpTransportKind.Stdio,
                Command = "never-started.exe",
                Cwd = root,
            })) ?? VoidResult<string>.Success;
        }

        public Task<VoidResult<string>> EnableForWorkdirAsync(DysonExtensionWorkdir workdir, bool startNow, CancellationToken ct)
        {
            Enabled.Add((workdir, startNow));
            return Pipeline?.EnableForWorkdirAsync("fake", workdir, startNow, ct) ?? Task.FromResult(VoidResult<string>.Success);
        }

        public Task<VoidResult<string>> DisableForWorkdirAsync(Guid workDirectoryId, CancellationToken ct)
        {
            Disabled.Add(workDirectoryId);
            return Pipeline?.DisableForWorkdirAsync("fake", workDirectoryId, ct) ?? Task.FromResult(VoidResult<string>.Success);
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

        public DysonExtensionRuntimeStatus GetRuntimeStatus() => DysonExtensionRuntimeStatus.Idle;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>In-memory DB plus a temp root for work-directory folders.</summary>
    private sealed class Db : IDisposable
    {
        private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;

        public Db()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out _conn);
            Stores = new DysonExtensionStores(
                DysonTempDb.Settings(accessor), DysonTempDb.WorkDirectories(accessor), DysonTempDb.WorkDirectoryConfigurations(accessor));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "dyson-extsvc-test-" + Guid.NewGuid().ToString("N"));

        public DysonExtensionStores Stores { get; }

        public string PathOf(string name) => Path.Combine(Root, name);

        public async Task<Guid> AddWorkdirAsync(string name)
        {
            Directory.CreateDirectory(PathOf(name));
            var created = await Stores.WorkDirectories.CreateAsync(PathOf(name), name);
            Assert.True(created.IsSuccess, created.IsError ? created.Error : "");
            return created.Value;
        }

        public void Dispose()
        {
            _conn.Dispose();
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
