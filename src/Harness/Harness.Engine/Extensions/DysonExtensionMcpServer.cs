namespace DysonHarness;

/// <summary>
/// One MCP server an extension registers with <see cref="DysonRuntimeExtensionMcpPipeline"/>.
/// <see cref="ServerId"/> follows <see cref="DysonCustomMcpConfigLoader.ValidateServerId"/>; it becomes the
/// catalog prefix (<c>gortex__search</c>). <see cref="BuildLaunch"/> maps a work root to launch options.
/// </summary>
public sealed record DysonExtensionMcpServer(string ServerId, Func<string, DysonMcpClientConnectionOptions> BuildLaunch)
{
    /// <summary>
    /// Optional. The host awaits it (60 s cap, ct-linked) before it (re)connects this slot for
    /// (workDirectoryId, workRoot). An error sets the slot to Error with the message and does not connect.
    /// </summary>
    public Func<Guid, string, CancellationToken, Task<VoidResult<string>>>? PrepareAsync { get; init; }

    /// <summary>Optional. A non-null result appears as <c>note</c> on that server's ListCustomMcps row and as Note on the status.</summary>
    public Func<Guid, string?>? StatusNote { get; init; }
}

/// <summary>A work directory an extension is enabled for, with the include mode of its servers there.</summary>
public sealed record DysonExtensionWorkdir(Guid WorkDirectoryId, string WorkRoot, bool McpActive, DysonCustomMcpIncludeMode IncludeMode);

/// <summary>One extension server's live state in one enabled work directory. State null = no live host there.</summary>
public sealed record DysonExtensionMcpWorkdirStatus(
    Guid WorkDirectoryId,
    string ServerId,
    DysonCustomMcpServerConnectionState? State,
    int ToolCount,
    string? LastError,
    int AttachedSessions,
    string? Note);
