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

    /// <summary>Checks <paramref name="args"/> against a schema that lists exactly its top-level keys (nested: unlisted).</summary>
    private Result<string, string> Check(object args)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(args);
        return DysonExtensionToolCallGuard.CheckArguments("read_file", json, _rootA, _others, SchemaFor(json));
    }

    private Result<string, string> CheckJson(string json) =>
        DysonExtensionToolCallGuard.CheckArguments("read_file", json, _rootA, _others, SchemaFor(json));

    private Result<string, string> CheckWith(string schema, string json, params string[] others) =>
        DysonExtensionToolCallGuard.CheckArguments("read_file", json, _rootA, others.Length == 0 ? _others : others, schema);

    private static string SchemaFor(string json)
    {
        var properties = new JsonObject();
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject obj)
                {
                    foreach (var (key, _) in obj)
                        properties[key] = new JsonObject { ["type"] = "string" };
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // invalid arguments: the guard rejects them itself
            }
            catch (ArgumentException)
            {
                // duplicate keys: the guard rejects them itself
            }
        }

        return new JsonObject { ["type"] = "object", ["properties"] = properties }.ToJsonString();
    }

    /// <summary>The real v0.64.14 read_file schema keys (tools/list, readonly preset).</summary>
    private const string ReadFileSchema = """
        {"type":"object","additionalProperties":false,"required":["path"],"properties":{
          "allow_secrets":{"type":"boolean"},"compress_bodies":{"type":"boolean"},"limit":{"type":"number"},
          "offset":{"type":"number"},"path":{"type":"string"},"view":{"type":"object"}}}
        """;

    private const string QueryProjectSchema = """
        {"type":"object","properties":{"limit":{"type":"number"},"project":{"type":"string"},"query":{"type":"string"},"view":{"type":"object"}}}
        """;

    private const string SaveScopeSchema = """
        {"type":"object","properties":{"name":{"type":"string"},"repos":{"type":"string"},"paths":{"type":"string"},"view":{"type":"object"}}}
        """;

    private const string SearchSchema = """
        {"type":"object","properties":{"query":{"type":"string"},"repo":{"type":"string"},"path":{"type":"string"},
          "opts":{"type":"object","properties":{"path":{"type":"string"},"depth":{"type":"number"}}}}}
        """;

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

    /// <summary>Windows-style forms must be rejected on every host OS, not only where the BCL treats them as paths.</summary>
    [Fact]
    public void WindowsStylePaths_AreRejectedOnEveryOs()
    {
        foreach (var bad in new[]
                 {
                     @"..\x", @"sub\..\..\x", @"sub/..\..\x", @"sub\../../x", @"..\..\Windows",
                     "C:x", "C:x/y", @"C:\x", "C:/x", "c:", @"D:..\x", @"\x", @"\\server\share", @"//server/share",
                     @"\\?\C:\x", @"\\.\pipe\x", @"\/server\share", @"/\server\share", "~", @"~\x",
                 })
        {
            AssertRejected(Check(new { path = bad }), "path");
            AssertRejected(Check(new { query = bad }), "query");
        }

        // Backslash is a separator everywhere, so a clean relative path in either style stays inside.
        Assert.True(Check(new { path = @"sub\a.go" }).IsSuccess);
        Assert.True(Check(new { path = @"sub/../a.go" }).IsSuccess);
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
    public void AllowSecrets_IsStrippedAtAnyDepth_AndCaseVariantsAreRejected()
    {
        var result = CheckJson("""{"path":"a.go","allow_secrets":true,"nested":{"allow_secrets":true,"list":[{"all_repos":1}]},"all_repos":true}""");
        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.DoesNotContain("allow_secrets", result.Value, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("all_repos", result.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"path\":\"a.go\"", result.Value, StringComparison.Ordinal);

        // In an object whose schema lists no properties, a case or spelling variant is a look-alike: rejected.
        AssertRejected(CheckJson("""{"path":"a.go","nested":{"Allow_Secrets":true}}"""), "nested.Allow_Secrets");
        AssertRejected(CheckJson("""{"path":"a.go","nested":{"list":[{"ALLOW_SECRETS":1}]}}"""), "nested.list[0].ALLOW_SECRETS");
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
            [new DysonMcpTool { Name = "gortex__read_file", Description = "read", InputSchemaJson = ReadFileSchema }],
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

        // The host passes the slot's tools/list schema: an unlisted (fuzzy-matched) key never reaches the server.
        var misspelled = await host.CallToolAsync("gortex__read_file", """{"pathh":"repoB/b.go"}""");
        Assert.Contains("'pathh' is not in this tool's input schema", misspelled.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_ToolWithoutASchema_FailsClosed()
    {
        var pipeline = new DysonRuntimeExtensionMcpPipeline();
        await using var host = new DysonCustomMcpHost(Guid.NewGuid(), _rootA, mcpActive: true, pipeline);
        host.SetSlotForTest(
            new DysonCustomMcpServerConfig { ServerId = "gortex", ExtensionId = "gortex", Command = "gortex" },
            [new DysonMcpTool { Name = "gortex__read_file", Description = "read", InputSchemaJson = "" }],
            connected: true);

        var result = await host.CallToolAsync("gortex__read_file", """{"path":"a.go"}""");

        Assert.Equal("This tool's input schema is unknown, so the call was not sent.", result.Error);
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
            [new DysonMcpTool { Name = "gortex__read_file", Description = "read", InputSchemaJson = SearchSchema }]);

        var rejected = await host.CallToolAsync("gortex__read_file", """{"path":"repoB/b.go"}""");
        Assert.Equal("Path is outside this work directory: argument 'path'.", rejected.Error);
        var scoped = await host.CallToolAsync("gortex__read_file", """{"query":"x","repo":"repoB"}""");
        Assert.Contains("'repo'", scoped.Error, StringComparison.Ordinal);
    }

    // ---- F3 (second-round review) ----

    [Theory]
    [InlineData("\uFF50ath")]   // fullwidth p
    [InlineData("p\u0430th")]   // Cyrillic a
    [InlineData("pa\u200Bth")]  // zero-width space
    [InlineData("p_ath")]
    [InlineData("pathh")]
    [InlineData("filePath")]
    [InlineData("Path")]
    public void LookAlikePathKeys_NotInTheSchema_AreRejected(string key)
    {
        var json = new JsonObject { [key] = "repoB/notes.txt" }.ToJsonString();
        AssertRejected(CheckWith(ReadFileSchema, json), key);
        // Same key nested in an object whose schema lists no properties (Gortex "view"): the look-alike rule.
        var nested = new JsonObject { ["path"] = "a.go", ["view"] = new JsonObject { [key] = "a.go" } }.ToJsonString();
        AssertRejected(CheckWith(ReadFileSchema, nested), "view." + key);
    }

    [Theory]
    [InlineData("allowSecrets")]
    [InlineData("allow-secrets")]
    [InlineData("allow_secret")]
    [InlineData("ALLOW_SECRETS")]
    [InlineData("allow_s\u0435crets")] // Cyrillic e
    [InlineData("allow_secrets\u200D")]
    public void AllowSecretsVariants_AreRejected(string key)
    {
        var json = new JsonObject { ["path"] = ".env", [key] = true }.ToJsonString();
        AssertRejected(CheckWith(ReadFileSchema, json), key);
        var nested = new JsonObject { ["path"] = ".env", ["view"] = new JsonObject { [key] = true } }.ToJsonString();
        AssertRejected(CheckWith(ReadFileSchema, nested), "view." + key);
    }

    [Theory]
    [InlineData("projectt")]
    [InlineData("\uFF50roject")]
    [InlineData("pr\u043Eject")] // Cyrillic o
    [InlineData("Project")]
    public void ProjectVariants_AreRejected(string key)
    {
        var json = new JsonObject { ["query"] = "Secret", ["project"] = "repoA", [key] = "repoB" }.ToJsonString();
        AssertRejected(CheckWith(QueryProjectSchema, json), key);
    }

    [Fact]
    public void AnyKeyNotInTheSchema_IsRejected_AndAMissingSchemaFailsClosed()
    {
        AssertRejected(CheckWith(ReadFileSchema, """{"path":"a.go","colour":"red"}"""), "colour");
        AssertRejected(CheckWith(SearchSchema, """{"query":"x","opts":{"depth":1,"pathh":"a.go"}}"""), "opts.pathh");
        // An empty top-level property list allows no keys at all.
        AssertRejected(CheckWith("""{"type":"object","properties":{}}""", """{"path":"a.go"}"""), "path");
        Assert.True(CheckWith("""{"type":"object"}""", "{}").IsSuccess);

        foreach (var schema in new string?[] { null, "", "not json", "[1]", """{"properties":[]}""" })
        {
            var result = DysonExtensionToolCallGuard.CheckArguments("read_file", """{"path":"a.go"}""", _rootA, _others, schema);
            Assert.Equal("This tool's input schema is unknown, so the call was not sent.", result.Error);
        }
    }

    [Fact]
    public void SchemaListedInRootCall_Passes()
    {
        var result = CheckWith(ReadFileSchema, """{"path":"sub/x.go","offset":1,"limit":20,"view":{},"allow_secrets":true}""");
        Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
        Assert.DoesNotContain("allow_secrets", result.Value, StringComparison.Ordinal);

        var search = CheckWith(SearchSchema, """{"query":"AlphaFunc","repo":"repoA","opts":{"path":"sub","depth":2}}""");
        Assert.True(search.IsSuccess, search.IsError ? search.Error : "");

        var project = JsonNode.Parse(CheckWith(QueryProjectSchema, """{"query":"Alpha","project":"repoA"}""").Value)!;
        Assert.Equal("repoA", project["project"]!.GetValue<string>());
    }

    [Fact]
    public void QueryProject_SaveScope_SetActiveProject_AreScoped()
    {
        AssertRejected(CheckWith(QueryProjectSchema, """{"query":"x","project":"repoB"}"""), "project");
        AssertRejected(CheckWith(SaveScopeSchema, """{"name":"s","repos":"repoA,repoB"}"""), "repos");
        AssertRejected(
            CheckWith("""{"type":"object","properties":{"project":{"type":"string"}}}""", """{"project":"repoB"}"""), "project");
        var forced = JsonNode.Parse(CheckWith(SaveScopeSchema, """{"name":"s","repos":"repoA","paths":"sub"}""").Value)!;
        Assert.Equal("repoA", forced["repos"]!.GetValue<string>());
    }

    [Fact]
    public void OtherRepoFirstSegment_IsRejectedUnderAnyKey()
    {
        AssertRejected(Check(new { query = "repoB/x" }), "query");
        AssertRejected(Check(new { name = "repoB/main.go::Secret" }), "name");
        AssertRejected(Check(new { ids = new[] { "repoA/a.go::A", "repoB\\b.go" } }), "ids[1]");
        AssertRejected(Check(new { keep = "A, repoB/b.go::B" }), "keep");
        AssertRejected(Check(new { path = "repoB" }), "path");
        // As free text a bare name is just a word.
        Assert.True(Check(new { query = "repoB" }).IsSuccess);
    }

    [Fact]
    public void FreeTextThatIsNotAPath_Passes_ButPathKeysStayStrict()
    {
        Assert.True(Check(new { query = "see http://x/y" }).IsSuccess, Check(new { query = "see http://x/y" }).Error);
        Assert.True(Check(new { query = "kind:function path:sub/" }).IsSuccess);
        AssertRejected(Check(new { query = "C:x/y" }), "query"); // drive-relative stays a rooted reject
        AssertRejected(Check(new { query = "repoB/x" }), "query");
        AssertRejected(Check(new { query = "~/x" }), "query");
        AssertRejected(Check(new { query = @"\\server\share" }), "query");
        AssertRejected(Check(new { query = Path.Combine(_rootB, "b.go") }), "query");
        AssertRejected(Check(new { query = "../../x" }), "query");
        AssertRejected(Check(new { path = "see http://x/y\0" }), "path");
    }

    [Fact]
    public void CaseOnlyOtherRepo_IsComparedExactly()
    {
        var app = Path.Combine(_base, "x", "app");
        var upper = Path.Combine(_base, "y", "App");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(upper);
        var schema = SchemaFor("""{"path":"","query":"","repo":""}""");

        Result<string, string> FromApp(string json) =>
            DysonExtensionToolCallGuard.CheckArguments("read_file", json, app, [upper], schema);

        AssertRejected(FromApp("""{"path":"App/main.go"}"""), "path");
        AssertRejected(FromApp("""{"query":"App/main.go::UpperAppSecret"}"""), "query");
        Assert.True(FromApp("""{"path":"app/main.go"}""").IsSuccess);
        Assert.Equal("app", JsonNode.Parse(FromApp("""{"query":"x","repo":"app"}""").Value)!["repo"]!.GetValue<string>());
    }

    [Fact]
    public void DuplicateKeys_AreRejectedCleanly()
    {
        var result = CheckWith(ReadFileSchema, """{"path":"a.go","path":"repoB/b.go"}""");
        Assert.Equal("Argument 'path' appears more than once, so the call was not sent.", result.Error);
        AssertRejected(CheckWith(ReadFileSchema, """{"path":"a.go","view":{"a":1,"a":2}}"""), "view.a");
    }

    [Theory]
    [InlineData("pathh", true)]
    [InlineData("pth", true)]
    [InlineData("ptah", true)]
    [InlineData("FILE_PATH", true)]
    [InlineData("repoo", true)]
    [InlineData("all-repos", true)]
    [InlineData("caf\u00E9", true)]
    [InlineData("path", false)]
    [InlineData("query", false)]
    [InlineData("limit", false)]
    [InlineData("depth", false)]
    [InlineData("mode", false)]
    public void IsLookAlikeKey_MatchesGuardedNamesWithinOneEdit(string key, bool expected) =>
        Assert.Equal(expected, DysonExtensionToolCallGuard.IsLookAlikeKey(key));

    [Fact]
    public void Output_RedactsRelativeOtherRepoPrefixesAndNodeIds_AtTokenBoundariesOnly()
    {
        var text = """{"id":"repoB/main.go::Secret","file_path":"repoB/main.go"} (repoB/x.go) [repoB/y] a,repoB/z :repoB/w keep repoA/a.go and myrepoB/q and repoBB/q and xrepoB/r""";

        var redacted = DysonExtensionToolCallGuard.RedactOtherRoots(text, _rootA, _others);

        Assert.DoesNotContain("repoB/", redacted.Replace("myrepoB/", "").Replace("xrepoB/", ""), StringComparison.Ordinal);
        Assert.Equal(6, redacted.Split(DysonExtensionToolCallGuard.RedactedPath).Length - 1);
        Assert.Contains("repoA/a.go", redacted, StringComparison.Ordinal);
        Assert.Contains("myrepoB/q", redacted, StringComparison.Ordinal);
        Assert.Contains("repoBB/q", redacted, StringComparison.Ordinal);
        // Exact identifiers: "RepoB/" is not repo B.
        Assert.Equal("see RepoB/x", DysonExtensionToolCallGuard.RedactOtherRoots("see RepoB/x", _rootA, _others));
    }

    [Fact]
    public void FindNameConflict_RefusesASecondFolderWithTheSameNameIgnoringCase()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var app = Path.Combine(_base, "x", "app");
        var upper = Path.Combine(_base, "y", "App");

        var conflict = DysonExtensionToolCallGuard.FindNameConflict(b, upper, [(a, app)]);

        Assert.NotNull(conflict);
        Assert.Contains(app, conflict, StringComparison.Ordinal);
        Assert.Contains(upper, conflict, StringComparison.Ordinal);
        Assert.Null(DysonExtensionToolCallGuard.FindNameConflict(a, app, [(a, app)])); // itself
        Assert.Null(DysonExtensionToolCallGuard.FindNameConflict(b, _rootB, [(a, _rootA)]));
    }
}
