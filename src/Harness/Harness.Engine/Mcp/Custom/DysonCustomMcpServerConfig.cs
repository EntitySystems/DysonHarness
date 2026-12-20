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

/// <summary>
/// Optional <c>oauth</c> block of an http/sse server. Never holds a secret (the file is copied into worktrees and may be
/// committed). <c>ClientId</c> is a pre-registered public client id.
/// </summary>
public sealed record DysonMcpOAuthConfig(
    string? ClientId = null,
    IReadOnlyList<string>? Scopes = null,
    int CallbackPort = 0,
    string? ClientMetadataUrl = null);

/// <summary>How a server authenticates, for status display.</summary>
public enum DysonCustomMcpAuthKind
{
    None = 0,
    OAuth = 1,
    Header = 2,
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

    /// <summary>
    /// OAuth settings; null = OAuth off (stdio, <c>"oauth": false</c>, or an explicit <c>headers.Authorization</c>).
    /// On by default for every http/sse/auto server.
    /// </summary>
    public DysonMcpOAuthConfig? OAuth { get; init; }

    /// <summary>Non-fatal parse notes (for example a url the SDK would reject against the server's resource).</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    // HTTP
    public string? Url { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
