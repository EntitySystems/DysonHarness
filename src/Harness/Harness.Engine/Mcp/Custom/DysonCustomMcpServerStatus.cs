namespace DysonHarness;

public enum DysonCustomMcpServerConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Disabled = 3,
    Error = 4,
}

/// <summary>UI / host status row for one custom MCP server.</summary>
public sealed class DysonCustomMcpServerStatus
{
    public required string ServerId { get; init; }
    public DysonCustomMcpTransportKind Transport { get; init; }
    public DysonCustomMcpServerConnectionState State { get; init; }
    public bool Disabled { get; init; }
    public DysonCustomMcpIncludeMode IncludeMode { get; init; } = DysonCustomMcpIncludeMode.Discover;
    public int ToolCount { get; init; }
    public string? LastError { get; init; }

    /// <summary>Owning extension id (null = <c>.dyson/mcp</c> file server).</summary>
    public string? ExtensionId { get; init; }

    /// <summary>Extension-provided status note (e.g. "still indexing"); null when none.</summary>
    public string? Note { get; init; }

    internal DysonCustomMcpServerStatus WithNote(string? note) => new()
    {
        ServerId = ServerId,
        Transport = Transport,
        State = State,
        Disabled = Disabled,
        IncludeMode = IncludeMode,
        ToolCount = ToolCount,
        LastError = LastError,
        ExtensionId = ExtensionId,
        Note = note,
    };
}
