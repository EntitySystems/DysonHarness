using System.Text.Json.Nodes;

using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// Plan 558 F1: <see cref="DysonExtensionToolCallGuard"/> (argument containment, repo scope, secret switches, output
/// redaction) and the host gate in <see cref="DysonCustomMcpHost.CallToolAsync"/>. Two sibling temp work roots
/// (<c>repoA</c>, <c>repoB</c>) stand in for two work directories tracked by one daemon.
/// </summary>
[Collection("DysonCustomMcpHostRegistry")]
public sealed class DysonExtensionToolCallGuardTests : IDisposable
{
    private readonly string _base;
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string[] _others;

    public DysonExtensionToolCallGuardTests()
    {
        _base = Path.Combine(Path.GetTempPath(), "dyson-guard-" + Guid.NewGuid().ToString("N"));
        _rootA = Path.Combine(_base, "repoA");
        _rootB = Path.Combine(_base, "repoB");
        Directory.CreateDirectory(Path.Combine(_rootA, "sub"));
        Directory.CreateDirectory(_rootB);
        File.WriteAllText(Path.Combine(_rootA, "a.go"), "package main");
        File.WriteAllText(Path.Combine(_rootB, "b.go"), "SECRET_B_TOKEN=hunter2");
        _others = [_rootB];
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private Result<string, string> Check(object args) =>
        DysonExtensionToolCallGuard.CheckArguments("read_file", System.Text.Json.JsonSerializer.Serialize(args), _rootA, _others);

    private Result<string, string> CheckJson(string json) =>
        DysonExtensionToolCallGuard.CheckArguments("read_file", json, _rootA, _others);

    private static void AssertRejected(Result<string, string> result, string key)
    {
        Assert.True(result.IsError, result.IsSuccess ? "accepted: " + result.Value : "");
        Assert.Contains($"'{key}'", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossRootRelativePaths_AreRejected()
    {
        AssertRejected(Check(new { path = "../repoB/b.go" }), "path");
        // The daemon resolves a leading repo prefix against that repo, even when it is not a folder in this root.
        AssertRejected(Check(new { path = "repoB/b.go" }), "path");
        AssertRejected(Check(new { path = "repoA/../repoB/b.go" }), "path");
        AssertRejected(Check(new { file_path = "sub/../../repoB/b.go" }), "file_path");
    }

    [Fact]
    public void CrossRootAbsolutePath_IsRejected_AndTheValueIsNeverEchoed()
    {
        var abs = Path.Combine(_rootB, "b.go");
        var result = Check(new { path = abs });
        AssertRejected(result, "path");
        Assert.Equal("Path is outside this work directory: argument 'path'.", result.Error);
        Assert.DoesNotContain(abs, result.Error, StringComparison.OrdinalIgnoreCase);
        AssertRejected(Check(new { path = Path.GetTempPath() }), "path");
    }

    [Fact]
    public void DotDotTraversal_IsRejected()
    {
        AssertRejected(Check(new { path = ".." }), "path");
        AssertRejected(Check(new { path = "sub/../../../x" }), "path");
        AssertRejected(Check(new { dir = "..\\..\\Windows" }), "dir");
    }

    [Fact]
    public void UncAndDevicePaths_AreRejected()
    {
        AssertRejected(Check(new { path = @"\\server\share\x" }), "path");
        AssertRejected(Check(new { path = @"\\?\C:\x" }), "path");
        AssertRejected(Check(new { path = @"\\.\pipe\x" }), "path");
        AssertRejected(Check(new { path = "//server/share/x" }), "path");
    }

    [Fact]
    public void HomePaths_AreRejected()
    {
        AssertRejected(Check(new { path = "~" }), "path");
        AssertRejected(Check(new { path = "~/.ssh/id_rsa" }), "path");
        AssertRejected(Check(new { note = "~/secrets" }), "note");
    }

    [Fact]
    public void NestedObjectsAndArrays_AreChecked()
    {
        AssertRejected(
            Check(new { edits = new object[] { new { file = "a.go" }, new { opts = new { files = new[] { "a.go", "../repoB/b.go" } } } } }),
            "edits[1].opts.files[1]");
        Assert.True(Check(new { edits = new object[] { new { file = "a.go" }, new { files = new[] { "sub/x.go" } } } }).IsSuccess);
    }

    [Fact]
    public void UnknownKeyWithPathShapedValue_IsChecked()
    {
        AssertRejected(Check(new { focus_thing = "../../etc/passwd" }), "focus_thing");
        AssertRejected(Check(new { output_path = Path.Combine(_rootB, "out.txt") }), "output_path");
        AssertRejected(Check(new { symbol_id = "repoB/b.go::Bravo" }), "symbol_id");
        // A bare value under an unknown key is not path-shaped (the documented limit).
        Assert.True(Check(new { name = "b.go" }).IsSuccess);
    }

    [Fact]
    public void RepoScope_IsForcedToThisWorkdir_OrRejected()
    {
        AssertRejected(Check(new { query = "Bravo", repo = "repoB" }), "repo");
        AssertRejected(Check(new { query = "Bravo", repo = "*" }), "repo");
        AssertRejected(Check(new { query = "Bravo", project = "repoA,repoB" }), "project");
        AssertRejected(Check(new { query = "Bravo", workspace = _rootB }), "workspace");
        AssertRejected(Check(new { query = "Bravo", repos = new[] { "repoA", "repoB" } }), "repos");
        AssertRejected(Check(new { query = "Bravo", repo = 5 }), "repo");

        var forced = JsonNode.Parse(Check(new { query = "Alpha", repo = "REPOA" }).Value)!;
        Assert.Equal("repoA", forced["repo"]!.GetValue<string>());
        forced = JsonNode.Parse(Check(new { query = "Alpha", repo = _rootA + Path.DirectorySeparatorChar }).Value)!;
        Assert.Equal("repoA", forced["repo"]!.GetValue<string>());
        Assert.Equal("repoA", DysonExtensionToolCallGuard.RepoIdentifier(_rootA));

        // Changeset / memory modes are not repository selectors.
        var staged = JsonNode.Parse(Check(new { scope = "staged" }).Value)!;
        Assert.Equal("staged", staged["scope"]!.GetValue<string>());
    }

    [Fact]
    public void AllowSecrets_IsStrippedAtAnyDepthAndCase()
    {
        var result = CheckJson("""{"path":"a.go","allow_secrets":true,"nested":{"Allow_Secrets":true,"list":[{"ALLOW_SECRETS":1}]},"all_repos":true}""");
        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.DoesNotContain("allow_secrets", result.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("all_repos", result.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"path\":\"a.go\"", result.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void InRootRelativeAndAbsolutePaths_Pass()
    {
        Assert.True(Check(new { path = "a.go" }).IsSuccess);
        Assert.True(Check(new { path = "./sub/missing/new.go" }).IsSuccess);
        Assert.True(Check(new { path = "repoA/a.go" }).IsSuccess); // the daemon's own repo prefix
        Assert.True(Check(new { path = Path.Combine(_rootA, "a.go") }).IsSuccess);
        Assert.True(Check(new { path = _rootA }).IsSuccess);
        Assert.True(Check(new { glob = "sub/**/*.go" }).IsSuccess);
        Assert.True(Check(new { query = "a/b", text = "multi\nline ../../x" }).IsSuccess);
        Assert.True(Check(new { path = "sub,a.go" }).IsSuccess);
        Assert.True(CheckJson("").IsSuccess);
    }

    [Fact]
    public void GlobsAndCommaListsAreCheckedOnEveryPart()
    {
        AssertRejected(Check(new { glob = "../**/*.go" }), "glob");
        AssertRejected(Check(new { path = "sub,../repoB" }), "path");
        AssertRejected(Check(new { include = new[] { "sub/*", Path.Combine(_rootB, "*") } }), "include[1]");
    }

    [Fact]
    public void LinkInsideTheRootThatPointsOutside_IsRejected()
    {
        var link = Path.Combine(_rootA, "escape");
        try
        {
            Directory.CreateSymbolicLink(link, _rootB);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // creating a link needs a privilege on some Windows setups
        }

        AssertRejected(Check(new { path = "escape/b.go" }), "path");
        AssertRejected(Check(new { path = "escape" }), "path");
        AssertRejected(Check(new { path = "escape/not-yet/created.go" }), "path");
        AssertRejected(Check(new { glob = "escape/**" }), "glob");
        Assert.True(Check(new { path = "a.go" }).IsSuccess);
    }

    [Fact]
    public void OversizedOrTooDeepArguments_FailClosed()
    {
        var deep = string.Concat(Enumerable.Repeat("[", 40)) + string.Concat(Enumerable.Repeat("]", 40));
        Assert.True(CheckJson($$"""{"x":{{deep}}}""").IsError);
        var many = "[" + string.Join(",", Enumerable.Repeat("1", DysonExtensionToolCallGuard.MaxNodes + 1)) + "]";
        Assert.True(CheckJson($$"""{"x":{{many}}}""").IsError);
        Assert.True(CheckJson("not json").IsError);
        Assert.True(CheckJson("[1]").IsError);
    }

    [Fact]
    public void Output_RedactsPathsUnderOtherEnabledRoots()
    {
        var bRaw = Path.Combine(_rootB, "b.go");
        var aRaw = Path.Combine(_rootA, "a.go");
        var escaped = bRaw.Replace("\\", "\\\\");
        var text = $"hit {bRaw} and {{\"p\":\"{escaped}\"}} and {bRaw.Replace('\\', '/')} keep {aRaw} and {_rootB}2/x";

        var redacted = DysonExtensionToolCallGuard.RedactOtherRoots(text, _rootA, _others);

        Assert.DoesNotContain("b.go", redacted, StringComparison.Ordinal);
        Assert.Equal(3, redacted.Split(DysonExtensionToolCallGuard.RedactedPath).Length - 1);
        Assert.Contains(aRaw, redacted, StringComparison.Ordinal);
        Assert.Contains(_rootB + "2/x", redacted, StringComparison.Ordinal); // a sibling with a longer name is not B
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            Assert.Equal(
                DysonExtensionToolCallGuard.RedactedPath,
                DysonExtensionToolCallGuard.RedactOtherRoots(bRaw.ToUpperInvariant(), _rootA, _others));
    }

    [Fact]
    public async Task Host_RejectedCall_NeverReachesTheClient_AndFileServersAreNotGuarded()
    {
        var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var host = new DysonCustomMcpHost(Guid.NewGuid(), _rootA, mcpActive: true, pipeline);
        host.SetSlotForTest(
            new DysonCustomMcpServerConfig { ServerId = "gortex", ExtensionId = "gortex", Command = "gortex" },
            [new DysonMcpTool { Name = "gortex__read_file", Description = "read", InputSchemaJson = "{}" }],
            connected: true);
        host.SetSlotForTest(
            new DysonCustomMcpServerConfig { ServerId = "plain", Command = "x" },
            [new DysonMcpTool { Name = "plain__read_file", Description = "read", InputSchemaJson = "{}" }],
            connected: true);

        // The test slot has no client: reaching it would answer "not connected". The guard answers first.
        var rejected = await host.CallToolAsync("gortex__read_file", """{"path":"../repoB/b.go"}""");
        Assert.True(rejected.IsError);
        Assert.Equal("Path is outside this work directory: argument 'path'.", rejected.Error);

        var allowed = await host.CallToolAsync("gortex__read_file", """{"path":"a.go","allow_secrets":true}""");
        Assert.True(allowed.IsError);
        Assert.Contains("not connected", allowed.Error, StringComparison.Ordinal);

        var fileServer = await host.CallToolAsync("plain__read_file", """{"path":"../repoB/b.go"}""");
        Assert.Contains("not connected", fileServer.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_UsesThePipelinesOtherEnabledRoots_ForRepoPrefixedPaths()
    {
        var pipeline = new DysonRuntimeExtensionMcpPipeline();
        Assert.True(pipeline.RegisterMcp("gortex", new DysonExtensionMcpServer("gortex", root => new DysonMcpClientConnectionOptions
        {
            ServerId = "gortex",
            Transport = DysonCustomMcpTransportKind.Stdio,
            Command = "gortex",
            Cwd = root,
        })).IsSuccess);
        var a = Guid.NewGuid();
        Assert.True((await pipeline.EnableForWorkdirAsync(
            "gortex", new DysonExtensionWorkdir(a, _rootA, true, DysonCustomMcpIncludeMode.Include), startNow: false, default)).IsSuccess);
        Assert.True((await pipeline.EnableForWorkdirAsync(
            "gortex", new DysonExtensionWorkdir(Guid.NewGuid(), _rootB, true, DysonCustomMcpIncludeMode.Include), startNow: false, default)).IsSuccess);

        await using var host = new DysonCustomMcpHost(a, _rootA, mcpActive: true, pipeline);
        host.SetSlotForTest(
            new DysonCustomMcpServerConfig { ServerId = "gortex", ExtensionId = "gortex", Command = "gortex" },
            [new DysonMcpTool { Name = "gortex__read_file", Description = "read", InputSchemaJson = "{}" }]);

        var rejected = await host.CallToolAsync("gortex__read_file", """{"path":"repoB/b.go"}""");
        Assert.Equal("Path is outside this work directory: argument 'path'.", rejected.Error);
        var scoped = await host.CallToolAsync("gortex__read_file", """{"query":"x","repo":"repoB"}""");
        Assert.Contains("'repo'", scoped.Error, StringComparison.Ordinal);
    }
}
