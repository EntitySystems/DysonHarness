namespace DysonHarness;

public enum DysonCustomMcpTransportKind
{
    Stdio = 0,
    HttpAutoDetect = 1,
    HttpStreamable = 2,
    HttpSse = 3,
}

/// <summary>
/// How a server's tools reach a session's catalog. Member names are the wire strings of the
/// <c>includeMode</c> key. <see cref="Discover"/> is the default; only the exact string <c>"Include"</c> opts in.
/// </summary>
public enum DysonCustomMcpIncludeMode
{
    /// <summary>Tools stay out of the catalog until a session calls <c>DiscoverCustomMcp</c>.</summary>
    Discover = 0,

    /// <summary>Tools are in every session catalog that mode/policy/server state permit.</summary>
    Include = 1,
}

/// <summary>Parsed + env-expanded custom MCP server config from <c>.dyson/mcp/{serverId}.json</c>.</summary>
public sealed class DysonCustomMcpServerConfig
{
    public required string ServerId { get; init; }

    public DysonCustomMcpTransportKind Transport { get; init; }

    public bool Disabled { get; init; }

    public DysonCustomMcpIncludeMode IncludeMode { get; init; } = DysonCustomMcpIncludeMode.Discover;

    /// <summary>Owning extension id for servers from <see cref="DysonRuntimeExtensionMcpPipeline"/>; null for <c>.dyson/mcp</c> files.</summary>
    public string? ExtensionId { get; init; }

    /// <summary>Raw JSON text as stored on disk (before expansion), for the settings editor.</summary>
    public string RawJson { get; init; } = "{}";

    // Stdio
    public string? Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    public string? Cwd { get; init; }

    // HTTP
    public string? Url { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
