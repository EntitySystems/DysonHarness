using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DysonHarness;

/// <summary>Include mode for an openrules Rules/Skills entry.</summary>
public static class DysonOpenRulesModes
{
    public const string AutoInclude = "AutoInclude";
    public const string AgentOptional = "AgentOptional";

    public static bool IsKnown(string? mode) =>
        string.Equals(mode, AutoInclude, StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode, AgentOptional, StringComparison.OrdinalIgnoreCase);

    public static bool IsAutoInclude(string? mode) =>
        string.Equals(mode, AutoInclude, StringComparison.OrdinalIgnoreCase);

    public static bool IsAgentOptional(string? mode) =>
        string.Equals(mode, AgentOptional, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Runtime provider ids used by openrules <c>Providers</c> filtering.</summary>
public static class DysonOpenRulesProviders
{
    /// <summary>Dyson harness runtime id.</summary>
    public const string Dyson = "dyson";
}

/// <summary>Raw entry in <c>openrules.json</c> (Rules or Skills).</summary>
public sealed class DysonOpenRulesEntryDto
{
    public string? Path { get; set; }
    public string? Mode { get; set; }
    public string? Description { get; set; }

    /// <summary>
    /// Optional provider filter. Null/empty → all agents; otherwise load only when the
    /// runtime provider id is listed (case-insensitive).
    /// </summary>
    public string[]? Providers { get; set; }

    /// <summary>
    /// Optional agent-mode filter for AutoInclude. Null/empty → all modes; otherwise inject only
    /// when the session agent mode is listed (case- and space-insensitive, e.g. <c>MetaAgent</c>).
    /// </summary>
    public string[]? Modes { get; set; }
}

/// <summary>Raw <c>openrules.json</c> document (PascalCase property names).</summary>
public sealed class DysonOpenRulesDocumentDto
{
    public string? Root { get; set; }
    public List<DysonOpenRulesEntryDto>? Rules { get; set; }
    public List<DysonOpenRulesEntryDto>? Skills { get; set; }
}

/// <summary>Resolved openrules entry with existence check (no file body).</summary>
public sealed class DysonOpenRulesResolvedEntry
{
    public required string Path { get; init; }
    public required string Mode { get; init; }
    public string? Description { get; init; }
    public required bool Exists { get; init; }
    public required bool IsSkill { get; init; }

    /// <summary>True when <see cref="Path"/> is an absolute http(s) URL.</summary>
    public required bool IsUrl { get; init; }

    /// <summary>
    /// Optional provider filter. Null/empty → all agents; otherwise load only when the
    /// runtime provider id is listed (case-insensitive).
    /// </summary>
    public IReadOnlyList<string>? Providers { get; init; }

    /// <summary>
    /// Optional agent-mode filter for AutoInclude. Null/empty → all modes; otherwise inject only
    /// when the session agent mode is listed (case- and space-insensitive).
    /// </summary>
    public IReadOnlyList<string>? Modes { get; init; }
}

/// <summary>Loaded openrules config (manifest or implicit default).</summary>
public sealed class DysonOpenRulesConfig
{
    /// <summary>True when <c>openrules.json</c> was present and parsed.</summary>
    public required bool ManifestPresent { get; init; }

    /// <summary>Work-relative Root path (default <c>AGENTS.md</c>).</summary>
    public required string RootPath { get; init; }

    public required bool RootExists { get; init; }

    public required IReadOnlyList<DysonOpenRulesResolvedEntry> Rules { get; init; }

    public required IReadOnlyList<DysonOpenRulesResolvedEntry> Skills { get; init; }
}

/// <summary>
/// Loads work-root <c>openrules.json</c>, builds AutoInclude system-prompt block, and
/// exposes AgentOptional entries for <see cref="DysonSkillLoader"/> / <c>GetOpenRulesConfig</c>.
/// </summary>
public static class DysonOpenRules
{
    public const string ManifestFileName = "openrules.json";
    public const string DefaultRootPath = "AGENTS.md";

    /// <summary>Canonical EntitySystems openrules skill URL (InitializeOpenRules default).</summary>
    public const string DefaultOpenRulesSkillUrl =
        "https://github.com/EntitySystems/openrules/blob/main/SKILL.md";

    /// <summary>Soft cap per Root/AutoInclude file body (chars).</summary>
    public const int MaxCharsPerFile = 50_000;

    /// <summary>Soft cap for the entire open-rules system-prompt block (chars).</summary>
    public const int MaxTotalChars = 100_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    /// <summary>True when <paramref name="path"/> is an absolute http(s) URL.</summary>
    public static bool IsPathUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (!Uri.TryCreate(path.Trim(), UriKind.Absolute, out var uri))
            return false;
        return uri.Scheme is "http" or "https";
    }

    /// <summary>
    /// Empty/omitted <paramref name="providers"/> → all agents; otherwise case-insensitive
    /// contains match on <paramref name="providerId"/>.
    /// </summary>
    public static bool AppliesToProvider(IReadOnlyList<string>? providers, string? providerId)
    {
        if (providers is null || providers.Count == 0)
            return true;

        var id = string.IsNullOrWhiteSpace(providerId)
            ? DysonOpenRulesProviders.Dyson
            : providerId.Trim();

        for (var i = 0; i < providers.Count; i++)
        {
            var p = providers[i];
            if (!string.IsNullOrWhiteSpace(p)
                && string.Equals(p.Trim(), id, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Convenience overload for resolved entries.</summary>
    public static bool AppliesToProvider(DysonOpenRulesResolvedEntry entry, string? providerId)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return AppliesToProvider(entry.Providers, providerId);
    }

    /// <summary>
    /// Empty/omitted <paramref name="modes"/> → all agent modes. Non-empty → only when
    /// <paramref name="agentMode"/> is listed; a null/blank <paramref name="agentMode"/> is excluded
    /// so a mode-scoped entry never leaks into an unknown context. Comparison ignores case and
    /// spaces, so <c>MetaAgent</c> matches <see cref="DysonAgentModes.MetaAgent"/> (<c>Meta Agent</c>)
    /// but not <c>Meta Agent Drone</c>.
    /// </summary>
    // ponytail: the mode is fixed when the suffix is built (create/load/mode switch) and only work
    // roots whose openrules.json lists the entry get it. dyson-a2ui is also embedded and composed by
    // DysonAgentSystemPrompts.BuildA2uiSkillBlock for every root Meta Agent (deduped against this copy).
    public static bool AppliesToMode(IReadOnlyList<string>? modes, string? agentMode)
    {
        if (modes is null || modes.Count == 0)
            return true;
        if (string.IsNullOrWhiteSpace(agentMode))
            return false;

        var id = agentMode.Replace(" ", "", StringComparison.Ordinal);
        for (var i = 0; i < modes.Count; i++)
        {
            var m = modes[i];
            if (!string.IsNullOrWhiteSpace(m)
                && string.Equals(m.Replace(" ", "", StringComparison.Ordinal), id, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Loads openrules from the work root. Missing manifest → implicit
    /// <c>{ Root: AGENTS.md, Rules: [], Skills: [] }</c> when <c>AGENTS.md</c> exists;
    /// otherwise returns null (no open-rules block).
    /// </summary>
    public static async Task<Result<DysonOpenRulesConfig?, string>> TryLoadAsync(
        IDysonWorkspaceFileSystem fs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fs);
        if (!fs.IsInitialized)
            return Result<DysonOpenRulesConfig?, string>.AsError("Workspace filesystem is not initialized.");

        var manifestExists = await fs.FileExistsAsync(ManifestFileName, cancellationToken)
            .ConfigureAwait(false);
        if (manifestExists.IsError)
            return Result<DysonOpenRulesConfig?, string>.AsError(manifestExists.Error);

        if (!manifestExists.Value)
        {
            var agentsExists = await fs.FileExistsAsync(DefaultRootPath, cancellationToken)
                .ConfigureAwait(false);
            if (agentsExists.IsError)
                return Result<DysonOpenRulesConfig?, string>.AsError(agentsExists.Error);
            if (!agentsExists.Value)
                return Result<DysonOpenRulesConfig?, string>.AsValue(null);

            return Result<DysonOpenRulesConfig?, string>.AsValue(new DysonOpenRulesConfig
            {
                ManifestPresent = false,
                RootPath = DefaultRootPath,
                RootExists = true,
                Rules = [],
                Skills = [],
            });
        }

        var text = await fs.ReadAllTextAsync(ManifestFileName, cancellationToken)
            .ConfigureAwait(false);
        if (text.IsError)
            return Result<DysonOpenRulesConfig?, string>.AsError(text.Error);

        DysonOpenRulesDocumentDto? doc;
        try
        {
            doc = JsonSerializer.Deserialize<DysonOpenRulesDocumentDto>(text.Value, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Result<DysonOpenRulesConfig?, string>.AsError(
                $"Invalid {ManifestFileName}: {ex.Message}");
        }

        doc ??= new DysonOpenRulesDocumentDto();
        var rootPath = string.IsNullOrWhiteSpace(doc.Root)
            ? DefaultRootPath
            : NormalizePath(doc.Root);

        var rootExistsResult = await fs.FileExistsAsync(rootPath, cancellationToken)
            .ConfigureAwait(false);
        var rootExists = !rootExistsResult.IsError && rootExistsResult.Value;

        var rules = await ResolveEntriesAsync(fs, doc.Rules, isSkill: false, cancellationToken)
            .ConfigureAwait(false);
        if (rules.IsError)
            return Result<DysonOpenRulesConfig?, string>.AsError(rules.Error);

        var skills = await ResolveEntriesAsync(fs, doc.Skills, isSkill: true, cancellationToken)
            .ConfigureAwait(false);
        if (skills.IsError)
            return Result<DysonOpenRulesConfig?, string>.AsError(skills.Error);

        return Result<DysonOpenRulesConfig?, string>.AsValue(new DysonOpenRulesConfig
        {
            ManifestPresent = true,
            RootPath = rootPath,
            RootExists = rootExists,
            Rules = rules.Value,
            Skills = skills.Value,
        });
    }

    /// <summary>
    /// Default <c>openrules.json</c> document written by <c>InitializeOpenRules</c> when missing.
    /// Does not include <c>Providers</c> on the seeded skill (universal until authors filter).
    /// </summary>
    public static DysonOpenRulesDocumentDto CreateDefaultDocument() =>
        new()
        {
            Root = DefaultRootPath,
            Rules = [],
            Skills =
            [
                new DysonOpenRulesEntryDto
                {
                    Path = DefaultOpenRulesSkillUrl,
                    Mode = DysonOpenRulesModes.AgentOptional,
                    Description =
                        "OpenRules skill — how agents should load and interpret openrules.json",
                },
            ],
        };

    /// <summary>
    /// If <c>openrules.json</c> exists, returns its contents (<paramref name="created"/> false).
    /// If missing, writes the default document and returns it (<paramref name="created"/> true).
    /// </summary>
    public static async Task<Result<(string Json, bool Created), string>> InitializeOrReadAsync(
        IDysonWorkspaceFileSystem fs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fs);
        if (!fs.IsInitialized)
            return Result<(string, bool), string>.AsError("Workspace filesystem is not initialized.");

        var exists = await fs.FileExistsAsync(ManifestFileName, cancellationToken)
            .ConfigureAwait(false);
        if (exists.IsError)
            return Result<(string, bool), string>.AsError(exists.Error);

        if (exists.Value)
        {
            var text = await fs.ReadAllTextAsync(ManifestFileName, cancellationToken)
                .ConfigureAwait(false);
            if (text.IsError)
                return Result<(string, bool), string>.AsError(text.Error);
            return Result<(string, bool), string>.AsValue((text.Value, false));
        }

        var json = JsonSerializer.Serialize(CreateDefaultDocument(), JsonOptions);
        var write = await fs.WriteAllTextAsync(ManifestFileName, json, cancellationToken)
            .ConfigureAwait(false);
        if (write.IsError)
            return Result<(string, bool), string>.AsError(write.Error);

        return Result<(string, bool), string>.AsValue((json, true));
    }

    /// <summary>
    /// Ensures an AgentOptional Skills row for a work-relative skill markdown path.
    /// Creates <c>openrules.json</c> from <see cref="CreateDefaultDocument"/> when missing.
    /// Returns true when a row was added; false when already referenced.
    /// </summary>
    public static async Task<Result<bool, string>> EnsureAgentOptionalSkillAsync(
        IDysonWorkspaceFileSystem fs,
        string skillMarkdownRelativePath,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        // ponytail: DTO round-trip drops comments/unknown properties. Same serializer as
        // InitializeOrRead. Upgrade path: JsonNode merge.
        ArgumentNullException.ThrowIfNull(fs);
        if (!fs.IsInitialized)
            return Result<bool, string>.AsError("Workspace filesystem is not initialized.");
        if (string.IsNullOrWhiteSpace(skillMarkdownRelativePath))
            return Result<bool, string>.AsError("Skill path is empty.");

        if (IsPathUrl(skillMarkdownRelativePath))
        {
            return Result<bool, string>.AsError(
                "Skill path must be a work-relative path, not a URL.");
        }

        var normalized = StripDotSlashPrefix(NormalizePath(skillMarkdownRelativePath));
        if (string.IsNullOrWhiteSpace(normalized))
            return Result<bool, string>.AsError("Skill path is empty.");
        if (HasDotDotSegment(normalized))
        {
            return Result<bool, string>.AsError(
                $"Skill path must not contain '..' segments: {skillMarkdownRelativePath}");
        }

        var skillMdPath = EnsureSkillMarkdownPath(normalized);
        var resolved = fs.ResolvePath(skillMdPath);
        if (resolved.IsError)
            return Result<bool, string>.AsError(resolved.Error);

        var loaded = await TryReadManifestDocumentAsync(fs, createIfMissing: true, cancellationToken)
            .ConfigureAwait(false);
        if (loaded.IsError)
            return Result<bool, string>.AsError(loaded.Error);

        var doc = loaded.Value;
        doc.Rules ??= [];
        doc.Skills ??= [];

        if (IsAlreadyReferenced(doc, skillMdPath))
            return Result<bool, string>.AsValue(false);

        var desc = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        doc.Skills.Add(new DysonOpenRulesEntryDto
        {
            Path = skillMdPath,
            Mode = DysonOpenRulesModes.AgentOptional,
            Description = desc,
        });

        return await WriteManifestAsync(fs, doc, value: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets Mode on an existing Rules or Skills row. Does not create <c>openrules.json</c>.
    /// Returns true when Mode changed; false when already that mode.
    /// </summary>
    public static async Task<Result<bool, string>> SetEntryModeAsync(
        IDysonWorkspaceFileSystem fs,
        string path,
        bool isSkill,
        string mode,
        CancellationToken cancellationToken = default)
    {
        // ponytail: DTO round-trip drops comments/unknown properties. Same serializer as
        // InitializeOrRead. Upgrade path: JsonNode merge.
        ArgumentNullException.ThrowIfNull(fs);
        if (!fs.IsInitialized)
            return Result<bool, string>.AsError("Workspace filesystem is not initialized.");
        if (string.IsNullOrWhiteSpace(path))
            return Result<bool, string>.AsError("Path is empty.");
        if (!DysonOpenRulesModes.IsKnown(mode))
        {
            return Result<bool, string>.AsError(
                $"Mode must be '{DysonOpenRulesModes.AutoInclude}' or " +
                $"'{DysonOpenRulesModes.AgentOptional}'.");
        }

        var loaded = await TryReadManifestDocumentAsync(fs, createIfMissing: false, cancellationToken)
            .ConfigureAwait(false);
        if (loaded.IsError)
            return Result<bool, string>.AsError(loaded.Error);

        var doc = loaded.Value;
        var list = isSkill ? doc.Skills : doc.Rules;
        var normalized = NormalizePath(path);
        var entry = FindEntry(list, normalized);
        if (entry is null)
        {
            var kind = isSkill ? "Skills" : "Rules";
            return Result<bool, string>.AsError(
                $"No {kind} entry with Path '{normalized}'.");
        }

        var canonical = DysonOpenRulesModes.IsAutoInclude(mode)
            ? DysonOpenRulesModes.AutoInclude
            : DysonOpenRulesModes.AgentOptional;
        if (string.Equals(entry.Mode, canonical, StringComparison.OrdinalIgnoreCase))
            return Result<bool, string>.AsValue(false);

        entry.Mode = canonical;
        return await WriteManifestAsync(fs, doc, value: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// GET <paramref name="url"/> via <see cref="SearchHttp"/>; truncates at
    /// <see cref="MaxCharsPerFile"/>. SSRF-guarded.
    /// </summary>
    public static async Task<Result<string, string>> TryFetchUrlBodyAsync(
        string url,
        CancellationToken cancellationToken = default)
    {
        if (!IsPathUrl(url))
            return Result<string, string>.AsError("Path is not an http(s) URL.");

        var validation = SearchHttp.ValidateUrl(url);
        if (validation.IsError)
            return Result<string, string>.AsError(validation.Error);

        try
        {
            using var response = await SearchHttp.Client
                .GetAsync(url.Trim(), cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Result<string, string>.AsError(
                    $"HTTP {(int)response.StatusCode} fetching openrules Path URL.");
            }

            var body = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);
            if (body.Length > MaxCharsPerFile)
                body = body[..MaxCharsPerFile] + $"\n\n(truncated at {MaxCharsPerFile} characters)";

            return Result<string, string>.AsValue(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Result<string, string>.AsError($"Failed to fetch openrules Path URL: {ex.Message}");
        }
    }

    /// <summary>
    /// Async AutoInclude block: fetches http(s) Path bodies; local files via FS.
    /// </summary>
    public static async Task<string?> BuildSystemPromptBlockAsync(
        IDysonWorkspaceFileSystem fs,
        string? providerId = null,
        string? agentMode = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fs);
        if (!fs.IsInitialized)
            return null;

        var loaded = await TryLoadAsync(fs, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError || loaded.Value is null)
            return null;

        return await BuildSystemPromptBlockCoreAsync(
                loaded.Value,
                fs,
                providerId,
                agentMode,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a local FS for <paramref name="workDirectoryAbsolutePath"/> and builds the block.
    /// Returns null when path is empty, FS init fails, or there is no open-rules content.
    /// No agent mode: entries with <c>Modes</c> are excluded (use the providerId/agentMode overload).
    /// </summary>
    public static async Task<string?> BuildSystemPromptBlockAsync(
        string? workDirectoryAbsolutePath,
        CancellationToken cancellationToken = default) =>
        await BuildSystemPromptBlockAsync(
                workDirectoryAbsolutePath,
                DysonOpenRulesProviders.Dyson,
                agentMode: null,
                cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// Creates a local FS for <paramref name="workDirectoryAbsolutePath"/> and builds the block
    /// filtered for <paramref name="providerId"/> and <paramref name="agentMode"/>.
    /// </summary>
    public static async Task<string?> BuildSystemPromptBlockAsync(
        string? workDirectoryAbsolutePath,
        string? providerId,
        string? agentMode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(workDirectoryAbsolutePath))
            return null;

        var fsResult = await DysonWorkspaceFileSystems
            .CreateLocalAsync(workDirectoryAbsolutePath, cancellationToken)
            .ConfigureAwait(false);
        if (fsResult.IsError)
            return null;

        return await BuildSystemPromptBlockAsync(fsResult.Value, providerId, agentMode, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>AgentOptional Rules + Skills for skill catalog / LoadSkill resolve.</summary>
    public static async Task<IReadOnlyList<DysonOpenRulesResolvedEntry>> ListAgentOptionalAsync(
        IDysonWorkspaceFileSystem fs,
        string? providerId = null,
        CancellationToken cancellationToken = default)
    {
        var loaded = await TryLoadAsync(fs, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError || loaded.Value is null)
            return [];

        var id = string.IsNullOrWhiteSpace(providerId)
            ? DysonOpenRulesProviders.Dyson
            : providerId;

        return loaded.Value.Rules
            .Concat(loaded.Value.Skills)
            .Where(e => DysonOpenRulesModes.IsAgentOptional(e.Mode) && AppliesToProvider(e, id))
            .ToArray();
    }

    /// <summary>
    /// JSON summary for <c>GetOpenRulesConfig</c> (no file bodies). Returns all manifest rows
    /// (no provider filter). Missing manifest notes the implicit Root default when applicable.
    /// </summary>
    public static async Task<string> FormatConfigSummaryJsonAsync(
        IDysonWorkspaceFileSystem fs,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fs);
        if (!fs.IsInitialized)
            return """{"error":"Workspace filesystem is not initialized."}""";

        var loaded = await TryLoadAsync(fs, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
        {
            return JsonSerializer.Serialize(new { error = loaded.Error }, JsonOptions);
        }

        if (loaded.Value is null)
        {
            return JsonSerializer.Serialize(
                new
                {
                    manifestPresent = false,
                    note =
                        $"No {ManifestFileName} and no {DefaultRootPath}; open-rules block omitted.",
                    Root = (string?)null,
                    RootExists = false,
                    Rules = Array.Empty<object>(),
                    Skills = Array.Empty<object>(),
                },
                JsonOptions);
        }

        var config = loaded.Value;
        return JsonSerializer.Serialize(
            new
            {
                manifestPresent = config.ManifestPresent,
                note = config.ManifestPresent
                    ? null
                    : $"No {ManifestFileName}; using implicit Root {DefaultRootPath}.",
                Root = config.RootPath,
                RootExists = config.RootExists,
                Rules = config.Rules.Select(ToSummary).ToArray(),
                Skills = config.Skills.Select(ToSummary).ToArray(),
            },
            JsonOptions);
    }

    /// <summary>
    /// Short catalog id for an AgentOptional entry (slash <c>/skill-</c> token / LoadSkill name).
    /// <c>SKILL.md</c> → parent folder, or GitHub <c>{repo}</c> for github.com URLs; else file stem.
    /// </summary>
    public static string CatalogNameFor(DysonOpenRulesResolvedEntry entry)
    {
        var path = NormalizePath(entry.Path);
        var shortId = TryShortCatalogId(path);
        return string.IsNullOrWhiteSpace(shortId) ? path : shortId;
    }

    /// <summary>Display name: Description if set, else path stem / last URL segment.</summary>
    public static string CatalogDisplayNameFor(DysonOpenRulesResolvedEntry entry)
    {
        if (!string.IsNullOrWhiteSpace(entry.Description))
            return entry.Description.Trim();

        var path = NormalizePath(entry.Path);
        if (entry.IsUrl && Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            var segment = uri.AbsolutePath.Trim('/').Split('/').LastOrDefault();
            if (!string.IsNullOrWhiteSpace(segment))
                return segment;
        }

        var stem = Path.GetFileNameWithoutExtension(path.TrimEnd('/'));
        return string.IsNullOrWhiteSpace(stem) ? path : stem;
    }

    /// <summary>
    /// True when <paramref name="name"/> matches an AgentOptional entry by relative path,
    /// stem, URL, short catalog id, or GitHub repo name when applicable.
    /// </summary>
    public static bool MatchesAgentOptionalName(DysonOpenRulesResolvedEntry entry, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var trimmed = NormalizePath(name);
        var path = NormalizePath(entry.Path);
        if (string.Equals(path, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;

        var catalogName = CatalogNameFor(entry);
        if (string.Equals(catalogName, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;

        if (entry.IsUrl && Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            var segment = uri.AbsolutePath.Trim('/').Split('/').LastOrDefault() ?? "";
            if (!string.IsNullOrWhiteSpace(segment)
                && string.Equals(segment, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (TryGitHubRepoName(uri, out var repo)
                && string.Equals(repo, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var stem = Path.GetFileNameWithoutExtension(path.TrimEnd('/'));
        if (!string.IsNullOrWhiteSpace(stem)
            && string.Equals(stem, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var fileName = Path.GetFileName(path.TrimEnd('/').Replace('\\', '/'));
        if (!string.IsNullOrWhiteSpace(fileName)
            && string.Equals(fileName, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Short id from path/URL: <c>SKILL.md</c> parent folder (or GitHub repo), else file stem.
    /// </summary>
    private static string? TryShortCatalogId(string path)
    {
        var normalized = path.TrimEnd('/').Replace('\\', '/');
        var leaf = Path.GetFileName(normalized);
        var isSkillMd = leaf.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);

        if (isSkillMd)
        {
            // github.com/{owner}/{repo}/…/SKILL.md → repo (parent is usually a branch).
            if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
                && TryGitHubRepoName(uri, out var repo))
            {
                return repo;
            }

            var parent = ParentSegment(normalized);
            if (IsUsableCatalogSegment(parent))
                return parent;
        }

        var stem = Path.GetFileNameWithoutExtension(normalized);
        if (IsUsableCatalogSegment(stem)
            && !(isSkillMd && stem.Equals("SKILL", StringComparison.OrdinalIgnoreCase)))
        {
            return stem;
        }

        return null;
    }

    private static bool TryGitHubRepoName(Uri uri, out string repo)
    {
        repo = "";
        if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        // github.com/{owner}/{repo}/…
        if (segments.Length < 2 || string.IsNullOrWhiteSpace(segments[1]))
            return false;

        repo = segments[1];
        return true;
    }

    private static string ParentSegment(string normalizedPath)
    {
        var slash = normalizedPath.LastIndexOf('/');
        if (slash <= 0)
            return "";

        var withoutLeaf = normalizedPath[..slash];
        var parentSlash = withoutLeaf.LastIndexOf('/');
        return parentSlash < 0 ? withoutLeaf : withoutLeaf[(parentSlash + 1)..];
    }

    private static bool IsUsableCatalogSegment(string? segment) =>
        !string.IsNullOrWhiteSpace(segment)
        && segment is not "." and not "..";

    private static async Task<string?> BuildSystemPromptBlockCoreAsync(
        DysonOpenRulesConfig config,
        IDysonWorkspaceFileSystem fs,
        string? providerId,
        string? agentMode,
        CancellationToken cancellationToken)
    {
        // Pre-fetch URL AutoInclude bodies that apply to this provider.
        var id = string.IsNullOrWhiteSpace(providerId)
            ? DysonOpenRulesProviders.Dyson
            : providerId;
        var urlBodies = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in config.Rules.Concat(config.Skills)
                     .Where(e => DysonOpenRulesModes.IsAutoInclude(e.Mode)
                         && e.IsUrl
                         && AppliesToProvider(e, id)
                         && AppliesToMode(e.Modes, agentMode)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (urlBodies.ContainsKey(entry.Path))
                continue;
            var fetched = await TryFetchUrlBodyAsync(entry.Path, cancellationToken)
                .ConfigureAwait(false);
            urlBodies[entry.Path] = fetched.IsError ? null : fetched.Value;
            if (fetched.IsError)
                urlBodies[entry.Path + "\0error"] = fetched.Error;
        }

        return await BuildSystemPromptBlockCoreAsync(
            config,
            fs,
            providerId,
            agentMode,
            urlPath =>
            {
                if (urlBodies.TryGetValue(urlPath, out var body) && body is not null)
                    return Result<string, string>.AsValue(body);
                var errKey = urlPath + "\0error";
                var err = urlBodies.TryGetValue(errKey, out var e) && e is not null
                    ? e
                    : "URL body unavailable";
                return Result<string, string>.AsError(err);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> BuildSystemPromptBlockCoreAsync(
        DysonOpenRulesConfig config,
        IDysonWorkspaceFileSystem fs,
        string? providerId,
        string? agentMode,
        Func<string, Result<string, string>>? urlBodyLoader,
        CancellationToken cancellationToken)
    {
        var id = string.IsNullOrWhiteSpace(providerId)
            ? DysonOpenRulesProviders.Dyson
            : providerId;

        var sb = new StringBuilder();
        sb.AppendLine("## OpenRules");
        sb.AppendLine();
        sb.AppendLine(
            "Always includes the work-root openrules.json file (or a missing warning), then Root, " +
            "then AutoInclude bodies. AgentOptional bodies remain on-demand via LoadSkill / " +
            "composer /skill- and summarized by GetOpenRulesConfig.");
        sb.AppendLine();

        var remaining = MaxTotalChars;
        remaining = await AppendFileSectionAsync(
            sb,
            remaining,
            header: $"[OpenRules Manifest: {ManifestFileName}]",
            path: ManifestFileName,
            description: null,
            fs,
            exists: config.ManifestPresent,
            isUrl: false,
            urlBodyLoader,
            cancellationToken).ConfigureAwait(false);

        remaining = await AppendFileSectionAsync(
            sb,
            remaining,
            header: $"[OpenRules Root: {config.RootPath}]",
            path: config.RootPath,
            description: null,
            fs,
            exists: config.RootExists,
            isUrl: false,
            urlBodyLoader,
            cancellationToken).ConfigureAwait(false);

        foreach (var entry in config.Rules.Where(e =>
                     DysonOpenRulesModes.IsAutoInclude(e.Mode)
                     && AppliesToProvider(e, id)
                     && AppliesToMode(e.Modes, agentMode)))
        {
            remaining = await AppendFileSectionAsync(
                sb,
                remaining,
                header: $"[OpenRules AutoInclude Rule: {entry.Path}]",
                path: entry.Path,
                description: entry.Description,
                fs,
                exists: entry.Exists,
                isUrl: entry.IsUrl,
                urlBodyLoader,
                cancellationToken).ConfigureAwait(false);
            if (remaining <= 0)
                break;
        }

        foreach (var entry in config.Skills.Where(e =>
                     DysonOpenRulesModes.IsAutoInclude(e.Mode)
                     && AppliesToProvider(e, id)
                     && AppliesToMode(e.Modes, agentMode)))
        {
            remaining = await AppendFileSectionAsync(
                sb,
                remaining,
                header: $"[OpenRules AutoInclude Skill: {entry.Path}]",
                path: entry.Path,
                description: entry.Description,
                fs,
                exists: entry.Exists,
                isUrl: entry.IsUrl,
                urlBodyLoader,
                cancellationToken).ConfigureAwait(false);
            if (remaining <= 0)
                break;
        }

        if (remaining <= 0)
        {
            sb.AppendLine();
            sb.AppendLine(
                $"(OpenRules block truncated at {MaxTotalChars} characters.)");
        }

        var result = sb.ToString().TrimEnd();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static object ToSummary(DysonOpenRulesResolvedEntry e) =>
        new
        {
            e.Path,
            e.Mode,
            e.Description,
            exists = e.Exists,
            isUrl = e.IsUrl,
            Providers = e.Providers is { Count: > 0 } ? e.Providers : null,
            Modes = e.Modes is { Count: > 0 } ? e.Modes : null,
        };

    private static async Task<Result<IReadOnlyList<DysonOpenRulesResolvedEntry>, string>> ResolveEntriesAsync(
        IDysonWorkspaceFileSystem fs,
        List<DysonOpenRulesEntryDto>? entries,
        bool isSkill,
        CancellationToken cancellationToken)
    {
        if (entries is null || entries.Count == 0)
            return Result<IReadOnlyList<DysonOpenRulesResolvedEntry>, string>.AsValue([]);

        var list = new List<DysonOpenRulesResolvedEntry>();
        foreach (var raw in entries)
        {
            if (raw is null || string.IsNullOrWhiteSpace(raw.Path))
                continue;

            var mode = string.IsNullOrWhiteSpace(raw.Mode) ? null : raw.Mode.Trim();
            if (!DysonOpenRulesModes.IsKnown(mode))
            {
                return Result<IReadOnlyList<DysonOpenRulesResolvedEntry>, string>.AsError(
                    $"{ManifestFileName}: Mode must be '{DysonOpenRulesModes.AutoInclude}' or " +
                    $"'{DysonOpenRulesModes.AgentOptional}' (got '{raw.Mode}' for Path '{raw.Path}').");
            }

            var isUrl = IsPathUrl(raw.Path);
            var path = NormalizePath(raw.Path);
            bool exists;
            if (isUrl)
            {
                // Well-formed http(s) URL → Exists; do not probe workspace FS.
                exists = true;
            }
            else
            {
                exists = false;
                var existsFile = await fs.FileExistsAsync(path, cancellationToken)
                    .ConfigureAwait(false);
                if (!existsFile.IsError)
                {
                    exists = existsFile.Value;
                    if (!exists)
                    {
                        var existsDir = await fs.DirectoryExistsAsync(path, cancellationToken)
                            .ConfigureAwait(false);
                        if (!existsDir.IsError)
                            exists = existsDir.Value;
                    }
                }
                // Path escape / resolve errors → treat as missing (do not fail session create).
            }

            IReadOnlyList<string>? providers = null;
            if (raw.Providers is { Length: > 0 })
            {
                providers = raw.Providers
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Trim())
                    .ToArray();
                if (providers.Count == 0)
                    providers = null;
            }

            IReadOnlyList<string>? modes = null;
            if (raw.Modes is { Length: > 0 })
            {
                modes = raw.Modes
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Select(m => m.Trim())
                    .ToArray();
                if (modes.Count == 0)
                    modes = null;
            }

            list.Add(new DysonOpenRulesResolvedEntry
            {
                Path = path,
                Mode = string.Equals(mode, DysonOpenRulesModes.AutoInclude, StringComparison.OrdinalIgnoreCase)
                    ? DysonOpenRulesModes.AutoInclude
                    : DysonOpenRulesModes.AgentOptional,
                Description = string.IsNullOrWhiteSpace(raw.Description) ? null : raw.Description.Trim(),
                Exists = exists,
                IsSkill = isSkill,
                IsUrl = isUrl,
                Providers = providers,
                Modes = modes,
            });
        }

        return Result<IReadOnlyList<DysonOpenRulesResolvedEntry>, string>.AsValue(list);
    }

    private static async Task<int> AppendFileSectionAsync(
        StringBuilder sb,
        int remaining,
        string header,
        string path,
        string? description,
        IDysonWorkspaceFileSystem fs,
        bool exists,
        bool isUrl,
        Func<string, Result<string, string>>? urlBodyLoader,
        CancellationToken cancellationToken)
    {
        if (remaining <= 0)
            return remaining;

        sb.AppendLine(header);
        if (!string.IsNullOrWhiteSpace(description))
            sb.AppendLine($"Description: {description.Trim()}");

        if (!exists)
        {
            var warn = $"(missing: {path})";
            sb.AppendLine(warn);
            sb.AppendLine();
            return remaining - header.Length - warn.Length - 8;
        }

        string body;
        if (isUrl)
        {
            if (urlBodyLoader is null)
            {
                var warn = $"(unreadable url: {path} — URL body unavailable)";
                sb.AppendLine(warn);
                sb.AppendLine();
                return remaining - header.Length - warn.Length - 8;
            }

            var fetched = urlBodyLoader(path);
            if (fetched.IsError)
            {
                var warn = $"(unreadable url: {path} — {fetched.Error})";
                sb.AppendLine(warn);
                sb.AppendLine();
                return remaining - header.Length - warn.Length - 8;
            }

            body = fetched.Value;
        }
        else
        {
            var text = await fs.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            if (text.IsError)
            {
                var warn = $"(unreadable: {path} — {text.Error})";
                sb.AppendLine(warn);
                sb.AppendLine();
                return remaining - header.Length - warn.Length - 8;
            }

            body = text.Value;
            if (body.Length > MaxCharsPerFile)
                body = body[..MaxCharsPerFile] + $"\n\n(truncated at {MaxCharsPerFile} characters)";
        }

        if (body.Length > remaining)
            body = body[..Math.Max(0, remaining)] + $"\n\n(truncated at {MaxTotalChars} total characters)";

        sb.AppendLine(body.TrimEnd());
        sb.AppendLine();
        return remaining - header.Length - body.Length - 8;
    }

    private static async Task<Result<DysonOpenRulesDocumentDto, string>> TryReadManifestDocumentAsync(
        IDysonWorkspaceFileSystem fs,
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        var exists = await fs.FileExistsAsync(ManifestFileName, cancellationToken).ConfigureAwait(false);
        if (exists.IsError)
            return Result<DysonOpenRulesDocumentDto, string>.AsError(exists.Error);

        if (!exists.Value)
        {
            if (!createIfMissing)
                return Result<DysonOpenRulesDocumentDto, string>.AsError("openrules.json is missing.");
            return Result<DysonOpenRulesDocumentDto, string>.AsValue(CreateDefaultDocument());
        }

        var text = await fs.ReadAllTextAsync(ManifestFileName, cancellationToken).ConfigureAwait(false);
        if (text.IsError)
            return Result<DysonOpenRulesDocumentDto, string>.AsError(text.Error);

        try
        {
            var doc = JsonSerializer.Deserialize<DysonOpenRulesDocumentDto>(text.Value, JsonOptions)
                      ?? new DysonOpenRulesDocumentDto();
            return Result<DysonOpenRulesDocumentDto, string>.AsValue(doc);
        }
        catch (JsonException ex)
        {
            return Result<DysonOpenRulesDocumentDto, string>.AsError(
                $"Invalid {ManifestFileName}: {ex.Message}");
        }
    }

    private static async Task<Result<bool, string>> WriteManifestAsync(
        IDysonWorkspaceFileSystem fs,
        DysonOpenRulesDocumentDto doc,
        bool value,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(doc, JsonOptions);
        var write = await fs.WriteAllTextAsync(ManifestFileName, json, cancellationToken)
            .ConfigureAwait(false);
        if (write.IsError)
            return Result<bool, string>.AsError(write.Error);
        return Result<bool, string>.AsValue(value);
    }

    private static DysonOpenRulesEntryDto? FindEntry(
        List<DysonOpenRulesEntryDto>? entries,
        string normalizedPath)
    {
        if (entries is null)
            return null;

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                continue;
            if (string.Equals(NormalizePath(entry.Path), normalizedPath, StringComparison.OrdinalIgnoreCase))
                return entry;
        }

        return null;
    }

    private static bool IsAlreadyReferenced(DysonOpenRulesDocumentDto doc, string skillMdPath)
    {
        var parent = SkillParentDirectory(skillMdPath);
        return EntryPathMatches(doc.Rules, skillMdPath, parent)
            || EntryPathMatches(doc.Skills, skillMdPath, parent);
    }

    private static bool EntryPathMatches(
        List<DysonOpenRulesEntryDto>? entries,
        string skillMdPath,
        string? parentDirectory)
    {
        if (entries is null)
            return false;

        foreach (var entry in entries)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                continue;

            var existing = NormalizePath(entry.Path);
            if (string.Equals(existing, skillMdPath, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(parentDirectory)
                && string.Equals(existing, parentDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string EnsureSkillMarkdownPath(string normalizedPath)
    {
        var trimmed = StripDotSlashPrefix(normalizedPath).TrimEnd('/');
        var leaf = Path.GetFileName(trimmed);
        if (leaf.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            return trimmed;
        return trimmed + "/SKILL.md";
    }

    private static string? SkillParentDirectory(string skillMdPath)
    {
        const string suffix = "/SKILL.md";
        return skillMdPath.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? skillMdPath[..^suffix.Length]
            : null;
    }

    private static string StripDotSlashPrefix(string path)
    {
        var current = path;
        while (current.StartsWith("./", StringComparison.Ordinal))
            current = current[2..];
        return current;
    }

    private static bool HasDotDotSegment(string normalizedPath)
    {
        foreach (var segment in normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
                return true;
        }

        return false;
    }

    /// <summary>Normalizes work-relative paths; leaves absolute http(s) URLs intact.</summary>
    private static string NormalizePath(string path)
    {
        var trimmed = path.Trim();
        if (IsPathUrl(trimmed))
            return trimmed;
        return trimmed.Replace('\\', '/').TrimStart('/');
    }
}
