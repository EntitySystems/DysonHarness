using ModelContextProtocol.Authentication;

namespace DysonHarness;

/// <summary>
/// Runtime-ready MCP connection options shared by user-authored custom MCP and managed plugin MCP.
/// Callers are responsible for applying their source-specific validation and expansion rules first.
/// </summary>
public sealed record DysonMcpClientConnectionOptions
{
    public required string ServerId { get; init; }
    public required DysonCustomMcpTransportKind Transport { get; init; }
    public string? Command { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public IReadOnlyDictionary<string, string> Env { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    public string? Cwd { get; init; }
    public string? Url { get; init; }
    public IReadOnlyDictionary<string, string> Headers { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public bool DisableAutoRedirect { get; init; }

    /// <summary>SDK OAuth options for http/sse servers; null = no OAuth (plugin MCP always passes null).</summary>
    public ClientOAuthOptions? OAuth { get; init; }

    /// <summary>Overrides the 30 s initialize timeout (interactive sign-in waits for the user).</summary>
    public TimeSpan? InitializationTimeout { get; init; }

    /// <summary>Test seam: replaces the transport's HTTP handler so tests run without sockets. Not disposed with the client.</summary>
    internal HttpMessageHandler? HttpHandlerOverride { get; init; }
}
