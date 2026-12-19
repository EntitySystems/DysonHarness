using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>Typed, validated Gortex settings (plan 558 §5 settings table, D7: no <c>watch</c>).</summary>
public sealed record DysonGortexOptions(
    string ToolsPreset,
    string ToolsMode,
    IReadOnlyList<string> ToolsAllow,
    IReadOnlyList<string> ToolsDeny,
    bool SemanticSearch,
    string LspSweep,
    bool EagerLsp,
    int IndexWorkers,
    int MemoryLimitMiB,
    int ToolTimeoutSeconds,
    IReadOnlyList<string> Exclude,
    bool AllowModelDownloads);

/// <summary>Private XDG layout under <c>{extensions}/gortex/xdg</c>, shared by the daemon and every proxy.</summary>
public sealed record DysonGortexXdg(string Root)
{
    public string Config => Path.Combine(Root, "config");
    public string Data => Path.Combine(Root, "data");
    public string Cache => Path.Combine(Root, "cache");
    public string ConfigYamlPath => Path.Combine(Config, "gortex", "config.yaml");
    public string OperatorYamlPath => Path.Combine(Config, "gortex", ".gortex.yaml");
    public string SocketPath => Path.Combine(Cache, "gortex", "daemon.sock");
}

/// <summary>
/// Descriptors, validation and the pure launch/config builders for Gortex. Config files are JSON
/// (a YAML 1.2 subset Gortex parses; slice 0). Never emits <c>GORTEX_ALLOW_LOCAL_*</c>.
/// </summary>
public static partial class DysonGortexSettings
{
    public const string ToolsPreset = "toolsPreset";
    public const string ToolsMode = "toolsMode";
    public const string ToolsAllow = "toolsAllow";
    public const string ToolsDeny = "toolsDeny";
    public const string SemanticSearch = "semanticSearch";
    public const string LspSweep = "lspSweep";
    public const string EagerLsp = "eagerLsp";
    public const string IndexWorkers = "indexWorkers";
    public const string MemoryLimitMiB = "memoryLimitMiB";
    public const string ToolTimeoutSeconds = "toolTimeoutSeconds";
    public const string Exclude = "exclude";
    public const string AllowModelDownloads = "allowModelDownloads";

    public const string DefaultToolsPreset = "agent";

    /// <summary>
    /// Default <c>toolsDeny</c>: Gortex's raw file tools, so the default <c>agent</c> preset cannot write files behind
    /// Dyson's file-change tracking and file reads go through Dyson. User-editable in Configure.
    /// </summary>
    public static IReadOnlyList<string> DefaultToolsDeny { get; } = ["edit_file", "write_file", "read_file"];

    /// <summary>Characters cmd.exe treats specially; the MCP SDK runs stdio servers as <c>cmd.exe /c</c> on Windows.</summary>
    private static readonly char[] UnsafeWindowsPathChars = ['&', '|', '<', '>', '^', '%', '!', '"', '(', ')'];

    private const int MaxListItems = 200;
    private const int MaxTextLength = 512;

    public static IReadOnlyList<DysonExtensionSettingDescriptor> Descriptors { get; } =
    [
        new(ToolsPreset, "Tool preset",
            "Which Gortex tools sessions see. agent (default) is search, navigation and change analysis; its file tools are blocked by Denied tools. readonly is search and navigation only; facade-v1, core, edit and full can edit files outside Dyson's file-change tracking.",
            DysonExtensionSettingKind.Choice, DefaultToolsPreset,
            Choices: ["readonly", "facade-v1", "agent", "core", "nav", "localization", "edit", "full"],
            Restarts: DysonExtensionRestartScope.Proxies),
        new(ToolsMode, "Tool mode", "hide removes tools outside the preset; defer lists them as deferred.",
            DysonExtensionSettingKind.Choice, "hide", Choices: ["hide", "defer"],
            Restarts: DysonExtensionRestartScope.Proxies),
        new(ToolsAllow, "Allowed tools", "Extra tool names to allow (one per line). Ignored by facade-v1.",
            DysonExtensionSettingKind.TextList, new JsonArray()),
        new(ToolsDeny, "Denied tools",
            "Tool names to hide and refuse (one per line). The default blocks edit_file, write_file and read_file so sessions use Dyson's own file tools; remove a name to allow it. Ignored by facade-v1.",
            DysonExtensionSettingKind.TextList, new JsonArray([.. DefaultToolsDeny.Select(t => (JsonNode?)JsonValue.Create(t))])),
        new(SemanticSearch, "Semantic search", "Use Gortex's embedded embedding model for semantic search.",
            DysonExtensionSettingKind.Bool, true),
        new(LspSweep, "LSP sweep", "When Gortex runs language servers over the index.",
            DysonExtensionSettingKind.Choice, "demand", Choices: ["demand", "full", "off"]),
        new(EagerLsp, "Eager LSP", "Start language servers at index time instead of on first use.",
            DysonExtensionSettingKind.Bool, false),
        new(IndexWorkers, "Index workers", "Parallel indexing workers (0 = CPU count).",
            DysonExtensionSettingKind.Int, 0, Min: 0, Max: 64),
        new(MemoryLimitMiB, "Memory limit (MiB)", "Soft memory limit for the Gortex daemon (0 = Go default, otherwise 256–65536).",
            DysonExtensionSettingKind.Int, 4096, Min: 0, Max: 65536),
        new(ToolTimeoutSeconds, "Tool timeout (s)", "Maximum time for one Gortex tool call.",
            DysonExtensionSettingKind.Int, 60, Min: 5, Max: 600),
        new(Exclude, "Exclude patterns", "gitignore-style patterns Gortex never indexes (one per line).",
            DysonExtensionSettingKind.TextList, new JsonArray()),
        new(AllowModelDownloads, "Allow model downloads", "Let Gortex download optional models. Off blocks every download.",
            DysonExtensionSettingKind.Bool, false),
    ];

    public static JsonObject Defaults()
    {
        var obj = new JsonObject();
        foreach (var d in Descriptors)
            obj[d.Key] = d.Default?.DeepClone();
        return obj;
    }

    [GeneratedRegex("^[a-z0-9_]+$")]
    private static partial Regex ToolNameRegex();

    /// <summary>
    /// Validates user settings and returns the effective object (defaults merged). Rejects unknown keys,
    /// wrong types, out-of-range ints, unknown choices and bad list items, naming the key.
    /// </summary>
    public static Result<JsonObject, string> Validate(JsonObject? settings)
    {
        var effective = Defaults();
        if (settings is null)
            return Result<JsonObject, string>.AsValue(effective);

        foreach (var (key, node) in settings)
        {
            var d = Descriptors.FirstOrDefault(x => x.Key == key);
            if (d is null)
                return Result<JsonObject, string>.AsError($"Unknown setting '{key}'.");
            var value = ValidateValue(d, node);
            if (value.IsError)
                return Result<JsonObject, string>.AsError(value.Error);
            effective[key] = value.Value;
        }

        return Result<JsonObject, string>.AsValue(effective);
    }

    /// <summary>Drops keys no descriptor knows (stored settings from another version), keeping the rest for validation.</summary>
    public static JsonObject DropUnknownKeys(JsonObject settings)
    {
        var kept = new JsonObject();
        foreach (var (key, node) in settings)
        {
            if (Descriptors.Any(d => d.Key == key))
                kept[key] = node?.DeepClone();
        }

        return kept;
    }

    private static Result<JsonNode, string> ValidateValue(DysonExtensionSettingDescriptor d, JsonNode? node)
    {
        var kind = node?.GetValueKind() ?? JsonValueKind.Null;
        switch (d.Kind)
        {
            case DysonExtensionSettingKind.Bool:
                return kind is JsonValueKind.True or JsonValueKind.False
                    ? Result<JsonNode, string>.AsValue(JsonValue.Create(kind == JsonValueKind.True))
                    : Result<JsonNode, string>.AsError($"'{d.Key}' must be true or false.");

            case DysonExtensionSettingKind.Int:
                if (kind != JsonValueKind.Number || !node!.AsValue().TryGetValue<int>(out var n))
                    return Result<JsonNode, string>.AsError($"'{d.Key}' must be a whole number.");
                var inRange = d.Key == MemoryLimitMiB
                    ? n == 0 || n is >= 256 and <= 65536
                    : n >= (d.Min ?? int.MinValue) && n <= (d.Max ?? int.MaxValue);
                return inRange
                    ? Result<JsonNode, string>.AsValue(JsonValue.Create(n))
                    : Result<JsonNode, string>.AsError(d.Key == MemoryLimitMiB
                        ? $"'{d.Key}' must be 0 or between 256 and 65536."
                        : $"'{d.Key}' must be between {d.Min} and {d.Max}.");

            case DysonExtensionSettingKind.Choice:
                var choice = kind == JsonValueKind.String ? node!.GetValue<string>() : null;
                return choice is not null && d.Choices!.Contains(choice, StringComparer.Ordinal)
                    ? Result<JsonNode, string>.AsValue(JsonValue.Create(choice)!)
                    : Result<JsonNode, string>.AsError($"'{d.Key}' must be one of: {string.Join(", ", d.Choices!)}.");

            case DysonExtensionSettingKind.Text:
                var text = kind == JsonValueKind.String ? node!.GetValue<string>() : null;
                return text is not null && text.Length <= MaxTextLength && !text.Any(char.IsControl)
                    ? Result<JsonNode, string>.AsValue(JsonValue.Create(text)!)
                    : Result<JsonNode, string>.AsError($"'{d.Key}' must be a single line of text.");

            case DysonExtensionSettingKind.TextList:
                if (node is not JsonArray array)
                    return Result<JsonNode, string>.AsError($"'{d.Key}' must be a list of text.");
                if (array.Count > MaxListItems)
                    return Result<JsonNode, string>.AsError($"'{d.Key}' has more than {MaxListItems} items.");
                var items = new JsonArray();
                foreach (var item in array)
                {
                    var s = item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>().Trim() : null;
                    if (s is null)
                        return Result<JsonNode, string>.AsError($"'{d.Key}' must contain only text.");
                    if (s.Length == 0)
                        continue;
                    var isTool = d.Key is ToolsAllow or ToolsDeny;
                    if (isTool ? !ToolNameRegex().IsMatch(s) : s.Length > MaxTextLength || s.Any(char.IsControl))
                    {
                        return Result<JsonNode, string>.AsError(isTool
                            ? $"'{d.Key}': '{s}' is not a tool name (lowercase letters, digits and _ only)."
                            : $"'{d.Key}': '{s}' is not a valid pattern.");
                    }

                    items.Add(s);
                }

                return Result<JsonNode, string>.AsValue(items);

            default:
                return Result<JsonNode, string>.AsError($"'{d.Key}' has an unsupported kind.");
        }
    }

    /// <summary>Typed view of a validated effective object (from <see cref="Validate"/>).</summary>
    public static DysonGortexOptions ToOptions(JsonObject effective) => new(
        effective[ToolsPreset]!.GetValue<string>(),
        effective[ToolsMode]!.GetValue<string>(),
        List(effective, ToolsAllow),
        List(effective, ToolsDeny),
        effective[SemanticSearch]!.GetValue<bool>(),
        effective[LspSweep]!.GetValue<string>(),
        effective[EagerLsp]!.GetValue<bool>(),
        effective[IndexWorkers]!.GetValue<int>(),
        effective[MemoryLimitMiB]!.GetValue<int>(),
        effective[ToolTimeoutSeconds]!.GetValue<int>(),
        List(effective, Exclude),
        effective[AllowModelDownloads]!.GetValue<bool>());

    public static DysonGortexOptions DefaultOptions() => ToOptions(Defaults());

    private static IReadOnlyList<string> List(JsonObject obj, string key) =>
        (obj[key] as JsonArray)?.Select(n => n!.GetValue<string>()).ToArray() ?? [];

    /// <summary>
    /// Security M1: on Windows the MCP SDK starts stdio servers through <c>cmd.exe /c</c> without escaping, so a binary
    /// path with a cmd metacharacter (from the profile path or <c>DYSON_DATA_ROOT</c>) could run something else.
    /// Pure; refuses such paths on Windows (<paramref name="isWindows"/> defaults to the current OS).
    /// </summary>
    public static VoidResult<string> CheckLaunchPath(string absoluteBinaryPath, bool? isWindows = null)
    {
        if (!(isWindows ?? OperatingSystem.IsWindows()))
            return VoidResult<string>.Success;
        var bad = absoluteBinaryPath.IndexOfAny(UnsafeWindowsPathChars);
        return bad < 0
            ? VoidResult<string>.Success
            : VoidResult<string>.AsError(
                $"Gortex cannot run from a path containing '{absoluteBinaryPath[bad]}'; move Dyson's data folder ({absoluteBinaryPath}).");
    }

    /// <summary>
    /// Launch of the per-work-directory <c>gortex mcp --proxy</c> child: absolute binary, argument list, cwd = work root,
    /// private XDG env. No config SHA env, so daemon-only setting changes never reconnect proxies.
    /// </summary>
    public static DysonMcpClientConnectionOptions BuildLaunch(
        string binaryPath, DysonGortexOptions o, DysonGortexXdg xdg, string workRoot) => new()
    {
        ServerId = DysonGortexExtension.ExtensionId,
        Transport = DysonCustomMcpTransportKind.Stdio,
        Command = Path.GetFullPath(binaryPath),
        Args = BuildProxyArgs(o),
        Env = BuildProxyEnv(o, xdg),
        Cwd = workRoot,
    };

    /// <summary>Proxy args: <c>mcp --proxy --tools &lt;preset&gt; --tools-mode &lt;mode&gt;</c> (one element each, no shell).</summary>
    public static IReadOnlyList<string> BuildProxyArgs(DysonGortexOptions o) =>
        ["mcp", "--proxy", "--tools", o.ToolsPreset, "--tools-mode", o.ToolsMode];

    /// <summary>Overlay env for every <c>gortex mcp --proxy</c> child (the SDK adds its curated defaults).</summary>
    public static Dictionary<string, string> BuildProxyEnv(DysonGortexOptions o, DysonGortexXdg xdg)
    {
        var env = BaseEnv(xdg);
        env["GORTEX_MCP_TOOL_TIMEOUT"] = $"{o.ToolTimeoutSeconds}s";
        return env;
    }

    /// <summary>Overlay env for the daemon and its track/untrack CLI children.</summary>
    public static Dictionary<string, string> BuildDaemonEnv(DysonGortexOptions o, DysonGortexXdg xdg)
    {
        var env = BaseEnv(xdg);
        if (!o.AllowModelDownloads)
            env["GORTEX_POTION_DOWNLOAD"] = "0";
        if (o.MemoryLimitMiB > 0)
            env["GOMEMLIMIT"] = $"{o.MemoryLimitMiB}MiB";
        if (o.IndexWorkers > 0)
            env["GORTEX_INDEX_WORKERS"] = o.IndexWorkers.ToString(System.Globalization.CultureInfo.InvariantCulture);
        env["GORTEX_MCP_TOOL_TIMEOUT"] = $"{o.ToolTimeoutSeconds}s";
        env["GORTEX_LSP_EAGER"] = o.EagerLsp ? "1" : "0";
        env["GORTEX_LSP_SWEEP"] = o.LspSweep;
        return env;
    }

    private static Dictionary<string, string> BaseEnv(DysonGortexXdg xdg) => new(StringComparer.Ordinal)
    {
        ["XDG_CONFIG_HOME"] = xdg.Config,
        ["XDG_DATA_HOME"] = xdg.Data,
        ["XDG_CACHE_HOME"] = xdg.Cache,
        ["GORTEX_AUTOSTART"] = "0",
        ["DO_NOT_TRACK"] = "1",
    };

    /// <summary>
    /// Full child-process environment: the SDK's curated OS allowlist (PATH, SYSTEMROOT, HOME, …) minus any
    /// inherited <c>GORTEX_*</c>, plus <paramref name="overlay"/>. Never inherits the ambient env wholesale.
    /// </summary>
    public static Dictionary<string, string> BuildProcessEnv(
        IEnumerable<KeyValuePair<string, string?>> curatedBase, IReadOnlyDictionary<string, string> overlay)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in curatedBase)
        {
            if (value is not null && !key.StartsWith("GORTEX_", StringComparison.OrdinalIgnoreCase))
                env[key] = value;
        }

        foreach (var (key, value) in overlay)
            env[key] = value;
        return env;
    }

    /// <summary><c>config/gortex/config.yaml</c> (JSON): embedded mode off, global excludes, tracked repos.</summary>
    public static string BuildConfigYaml(DysonGortexOptions o, IEnumerable<string> repoRoots)
    {
        var repos = new JsonArray();
        foreach (var root in repoRoots)
            repos.Add(new JsonObject { ["path"] = root });
        var doc = new JsonObject
        {
            ["mcp"] = new JsonObject { ["allow_embedded"] = false },
            ["exclude"] = StringArray(o.Exclude),
            ["repos"] = repos,
        };
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary><c>config/gortex/.gortex.yaml</c> (JSON): operator tool allow/deny and semantic search.</summary>
    public static string BuildOperatorYaml(DysonGortexOptions o)
    {
        var doc = new JsonObject
        {
            ["mcp"] = new JsonObject
            {
                ["tools"] = new JsonObject
                {
                    ["allow"] = StringArray(o.ToolsAllow),
                    ["deny"] = StringArray(o.ToolsDeny),
                },
            },
            ["semantic"] = new JsonObject { ["enabled"] = o.SemanticSearch },
        };
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonArray StringArray(IEnumerable<string> items) =>
        new(items.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    /// <summary>
    /// SHA over everything that needs a daemon restart: daemon env + operator config + config.yaml without repos
    /// (repos change on track/untrack, which never restarts the daemon).
    /// </summary>
    public static string DaemonConfigSha(DysonGortexOptions o, DysonGortexXdg xdg)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in BuildDaemonEnv(o, xdg).OrderBy(p => p.Key, StringComparer.Ordinal))
            sb.Append(k).Append('=').Append(v).Append('\n');
        sb.Append(BuildOperatorYaml(o)).Append('\n').Append(BuildConfigYaml(o, []));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>Atomic write (temp + move) only when the content differs. Returns true when the file was written.</summary>
    public static bool WriteIfChanged(string path, string content)
    {
        if (File.Exists(path) && string.Equals(File.ReadAllText(path), content, StringComparison.Ordinal))
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
        return true;
    }
}
