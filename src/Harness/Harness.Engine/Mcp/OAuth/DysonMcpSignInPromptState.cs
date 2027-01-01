namespace DysonHarness;

/// <summary>
/// Pure prompt policy for the "Sign in to MCP servers" dialog (no I/O, held per circuit). A visit is one work directory:
/// switching to another work directory clears the dismissed set; a <c>null</c> id (remote page) hides the prompt but
/// keeps the visit, so a remote detour does not resurrect dismissed servers.
/// </summary>
public sealed class DysonMcpSignInPromptState
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _dismissed = new(StringComparer.Ordinal);
    private Guid? _visit;
    private Guid? _current;

    /// <summary>Work directory of the current visit (the last non-null id), or null before the first visit.</summary>
    public Guid? Visit
    {
        get { lock (_gate) return _visit; }
    }

    /// <summary>Called when the focused work directory changes. A different non-null id starts a new visit.</summary>
    public void BeginVisit(Guid? workDirectoryId)
    {
        lock (_gate)
        {
            _current = workDirectoryId is { } g && g != Guid.Empty ? g : null;
            if (_current is { } id && _visit != id)
            {
                _visit = id;
                _dismissed.Clear();
            }
        }
    }

    /// <summary>
    /// Servers to offer: <see cref="DysonCustomMcpServerConnectionState.NeedsAuthorization"/>, OAuth, enabled and not dismissed.
    /// Include mode is ignored on purpose. Nothing for a stale id, or when MCP is off for the work directory.
    /// </summary>
    public IReadOnlyList<DysonCustomMcpServerStatus> Candidates(
        Guid workDirectoryId,
        bool mcpActive,
        IReadOnlyList<DysonCustomMcpServerStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        lock (_gate)
        {
            if (!mcpActive || _current != workDirectoryId || _visit != workDirectoryId)
                return [];

            return statuses
                .Where(s => s.State == DysonCustomMcpServerConnectionState.NeedsAuthorization
                    && !s.Disabled
                    && s.Auth == DysonCustomMcpAuthKind.OAuth
                    && !_dismissed.Contains(s.ServerId))
                .ToList();
        }
    }

    /// <summary>Hides the listed servers for the rest of this visit. A server that newly needs sign-in still prompts.</summary>
    public void Dismiss(IEnumerable<string> serverIds)
    {
        ArgumentNullException.ThrowIfNull(serverIds);
        lock (_gate)
        {
            foreach (var id in serverIds)
                _dismissed.Add(id);
        }
    }
}
