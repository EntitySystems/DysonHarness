using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// The canonical skills/dyson-a2ui entry skill is embedded in Harness.Engine and composed into the root
/// Meta Agent system prompt, so the first provider request has it in any work directory (no openrules,
/// LoadSkill, repo file or network), once, and only while RenderA2ui is on the catalog.
/// </summary>
public class DysonA2uiBuiltInSkillTests
{
    private const string SkillTitle = "# Dyson A2UI (RenderA2ui)";

    [Fact]
    public async Task Clean_workdir_meta_first_request_has_skill_once_without_openrules()
    {
        var root = Path.Combine(Path.GetTempPath(), "dyson-a2ui-clean-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var suffix = await DysonAgentSystemPrompts.BuildSessionSystemPromptSuffixAsync(
                null, DysonProviderKinds.Demo, root, DysonAgentModes.MetaAgent);
            Assert.True(suffix is null || !suffix.Contains(SkillTitle, StringComparison.Ordinal));

            var meta = new StubSession(DysonAgentModes.MetaAgent, suffix: suffix);
            Assert.True(meta.McpPipeline.Tools.ContainsKey("RenderA2ui"));
            var system = OpenAiCacheFriendlyTranscriptBuilder.BuildSystemText(meta);
            Assert.Equal(1, Count(system, DysonAgentSystemPrompts.A2uiSkillBlockHeader));
            Assert.Equal(1, Count(system, SkillTitle));
            Assert.Contains(DysonA2uiProtocol.DysonCatalogId, system, StringComparison.Ordinal);
            Assert.Contains("Prefer omitting `catalogId`", system, StringComparison.Ordinal);
            Assert.Contains("\"id\":\"root\"", system, StringComparison.Ordinal);
            Assert.Contains("| Dyson | `ActionButton`", system, StringComparison.Ordinal);
            // Long reference stays on demand.
            Assert.DoesNotContain("# Dyson A2UI reference", system, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task Repo_autoinclude_dedupes_to_one_copy()
    {
        var repoRoot = RepoRoot();
        var suffix = await DysonAgentSystemPrompts.BuildSessionSystemPromptSuffixAsync(
            null, DysonProviderKinds.Demo, repoRoot, DysonAgentModes.MetaAgent);
        Assert.Contains(SkillTitle, suffix, StringComparison.Ordinal);

        var meta = new StubSession(DysonAgentModes.MetaAgent, suffix: suffix);
        Assert.Equal(1, Count(meta.SystemPrompt, SkillTitle));
        Assert.DoesNotContain(DysonAgentSystemPrompts.A2uiSkillBlockHeader, meta.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Stale_or_truncated_repo_copy_does_not_suppress_the_built_in_skill()
    {
        var body = DysonSkillLoader.IncludedMarkdown(DysonAgentSystemPrompts.A2uiSkillStem)!;
        var truncated = body[..(body.Length / 2)];
        var stale = SkillTitle + "\n\nOld guidance without catalogId advice.";
        foreach (var suffix in new[] { truncated, stale })
            Assert.NotNull(DysonAgentSystemPrompts.BuildA2uiSkillBlock(DysonAgentModes.MetaAgent, renderA2uiOn: true, suffix));

        // Same canonical body with other line endings still dedupes.
        var crlf = body.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.Null(DysonAgentSystemPrompts.BuildA2uiSkillBlock(DysonAgentModes.MetaAgent, renderA2uiOn: true, "prefix\r\n" + crlf));
    }

    [Fact]
    public void Only_root_meta_mode_and_only_when_RenderA2ui_is_enabled()
    {
        foreach (var mode in new[] { DysonAgentModes.Work, DysonAgentModes.MetaAgentDrone, DysonAgentModes.Explore, DysonAgentModes.VoiceSidecar })
            Assert.DoesNotContain(SkillTitle, new StubSession(mode).SystemPrompt, StringComparison.Ordinal);

        // Keyed on the live catalog: a session whose catalog lost RenderA2ui gets no block on its next recompose.
        Assert.Null(DysonAgentSystemPrompts.BuildA2uiSkillBlock(DysonAgentModes.MetaAgent, renderA2uiOn: false, null));
        var stripped = new StubSession(DysonAgentModes.MetaAgent);
        stripped.McpPipeline.Tools.Remove("RenderA2ui");
        Assert.True(stripped.ReplaceSystemPromptSuffix(null).IsSuccess);
        Assert.DoesNotContain(SkillTitle, stripped.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Suffix_rebuild_and_mode_switch_keep_or_drop_the_block()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        Assert.True(session.ReplaceSystemPromptSuffix("rebuilt suffix (resume / worktree rebind)").IsSuccess);
        Assert.Equal(1, Count(session.SystemPrompt, SkillTitle));

        // Meta sessions are mode-locked; the harness-only demotion path still rebuilds the prompt.
        Assert.True(session.ApplyAgentModeUnguarded(DysonAgentModes.Work).IsSuccess);
        Assert.DoesNotContain(SkillTitle, session.SystemPrompt, StringComparison.Ordinal);

        Assert.True(session.ApplyAgentModeUnguarded(DysonAgentModes.MetaAgent).IsSuccess);
        Assert.Equal(1, Count(session.SystemPrompt, SkillTitle));
    }

    [Fact]
    public async Task Embedded_skill_matches_canonical_file_and_loads_without_workdir()
    {
        var repoRoot = RepoRoot();
        var canonical = await File.ReadAllTextAsync(Path.Combine(repoRoot, "skills", "dyson-a2ui", "SKILL.md"));
        Assert.Equal(Normalize(canonical), Normalize(DysonSkillLoader.IncludedMarkdown(DysonAgentSystemPrompts.A2uiSkillStem)!));

        var entry = await DysonSkillLoader.ResolveAndLoadAsync("dyson-a2ui", loadIndexOnly: true, fs: null);
        Assert.True(entry.IsSuccess);
        Assert.Equal(DysonSkillSource.Included, entry.Value.Source);

        var reference = await DysonSkillLoader.ResolveAndLoadAsync("dyson-a2ui-reference", loadIndexOnly: true, fs: null);
        Assert.True(reference.IsSuccess);
        var canonicalRef = await File.ReadAllTextAsync(Path.Combine(repoRoot, "skills", "dyson-a2ui", "reference.md"));
        Assert.Equal(Normalize(canonicalRef), Normalize(reference.Value.Markdown));
    }

    [Theory]
    [InlineData("catalogId")]
    [InlineData("@catalogId")]
    public void Shorthand_catalog_is_rejected_with_full_literals_and_no_echo(string field)
    {
        const string bad = "dyson<script>";
        var json = field == "catalogId"
            ? DysonA2uiValidatorTests.Create("""{"id":"root","component":"ActionButton","label":"Plan","func":"open_plan:1"}""", $",\"catalogId\":\"{bad}\"")
            : DysonA2uiValidatorTests.Create($$"""{"id":"root","component":"ActionButton","@catalogId":"{{bad}}","label":"Plan","func":"open_plan:1"}""");
        var result = DysonA2uiValidator.Parse(json);
        Assert.True(result.IsError);
        Assert.Equal(DysonA2uiProtocol.ValidationFailed, result.Error.Code);
        Assert.EndsWith("/" + field, result.Error.Path, StringComparison.Ordinal);
        Assert.Contains("omit it", result.Error.Message, StringComparison.Ordinal);
        Assert.Contains(DysonA2uiProtocol.DysonCatalogId, result.Error.Message, StringComparison.Ordinal);
        Assert.Contains(DysonA2uiProtocol.BasicCatalogId, result.Error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(bad, result.Error.Message, StringComparison.Ordinal);

        // Exact shorthand from the RealStrategy failure stays rejected (no new alias).
        Assert.True(DysonA2uiValidator.Parse(DysonA2uiValidatorTests.Create(
            """{"id":"root","component":"Text","text":"x"}""", ",\"catalogId\":\"dyson\"")).IsError);

        // Corrected first call: omit catalogId (or the full Dyson literal) and the Dyson component passes.
        foreach (var extra in new[] { "", $",\"catalogId\":\"{DysonA2uiProtocol.DysonCatalogId}\"" })
        {
            var ok = DysonA2uiValidator.Parse(DysonA2uiValidatorTests.Create(
                """{"id":"root","component":"ActionButton","label":"Plan","func":"open_plan:1"}""", extra));
            Assert.True(ok.IsSuccess, ok.IsError ? ok.Error.ToWireJson() : null);
        }
    }

    [Fact]
    public void RenderA2ui_description_prefers_omitting_catalogId()
    {
        var meta = DysonSessionToolsetBuilder.Build(new DysonAgentSessionConfig(), DysonAgentModes.MetaAgent);
        var description = meta.Tools["RenderA2ui"].Description;
        Assert.Contains("Omit catalogId (default Dyson)", description, StringComparison.Ordinal);
        Assert.True(description.Length <= 1000, $"RenderA2ui description is {description.Length} chars.");
    }

    private static string Normalize(string s) => s.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    private static int Count(string? text, string needle)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "openrules.json"))
                && Directory.Exists(Path.Combine(dir.FullName, "src", "Harness")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repo root not found.");
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession(string mode, DysonAgentSessionConfig? config = null, string? suffix = null)
        : DysonAgentSession(mode, config ?? new DysonAgentSessionConfig(), new StubProvider(), suffix)
    {
        public override Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
            string agentMode,
            string task,
            string? context = null,
            IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
            string? modelSlug = null,
            string? reasoningEffort = null,
            IReadOnlyList<string>? contextFiles = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
