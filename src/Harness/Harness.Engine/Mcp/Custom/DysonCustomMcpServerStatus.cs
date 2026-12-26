namespace DysonHarness;

public enum DysonCustomMcpServerConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Disabled = 3,
    Error = 4,

    /// <summary>OAuth server that needs the user to sign in (first sign-in, refresh failure or step-up). Never an ordinary error.</summary>
    NeedsAuthorization = 5,

    /// <summary>A sign-in is in flight (browser opened, waiting for the redirect or a pasted URL).</summary>
    Authorizing = 6,
}

/// <summary>Live sign-in overlay a host keeps per server (not persisted).</summary>
internal sealed record DysonMcpAuthUi(bool Authorizing, string? PendingUri, string? Error, bool NeedsClientId);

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

    /// <summary>How the server authenticates: none, OAuth (default for http servers) or an explicit header.</summary>
    public DysonCustomMcpAuthKind Auth { get; init; }

    /// <summary>Expiry of the stored OAuth access token (it refreshes by itself); null when not signed in.</summary>
    public DateTime? AuthorizedUntilUtc { get; init; }

    /// <summary>Authorization URL of the sign-in in flight (state <see cref="DysonCustomMcpServerConnectionState.Authorizing"/>). Not secret: it holds the PKCE challenge and state, never the verifier.</summary>
    public string? PendingAuthorizationUri { get; init; }

    /// <summary>
    /// True when sign-in is impossible until the user pastes a pre-registered client id: the authorization server supports
    /// neither client metadata documents nor dynamic registration. <see cref="LastError"/> then carries the explanation.
    /// </summary>
    public bool NeedsClientId { get; init; }

    /// <summary>A stored OAuth credential exists for this server (sign out keys on this, not on <see cref="AuthorizedUntilUtc"/>).</summary>
    public bool HasCredential { get; init; }

    /// <summary>Punycode host of the MCP url (what the user is about to trust with a sign-in); null for stdio.</summary>
    public string? EndpointHost { get; init; }

    /// <summary>Punycode host of the authorization server (from the stored credential or the last pre-flight); null when unknown.</summary>
    public string? AuthorizationServerHost { get; init; }

    /// <summary>Punycode host of <see cref="PendingAuthorizationUri"/> (what the browser really goes to); null when no sign-in is in flight.</summary>
    public string? PendingAuthorizationHost =>
        Uri.TryCreate(PendingAuthorizationUri, UriKind.Absolute, out var pending) ? pending.IdnHost : null;

    internal DysonCustomMcpServerStatus WithNote(string? note) => Copy(note: note, setNote: true);

    internal DysonCustomMcpServerStatus WithAuthorizationServerHost(string? host) => Copy(note: null, setNote: false, authorizationServerHost: host);

    /// <summary>Overlays the live sign-in state (authorizing / last sign-in error / needs a pasted client id).</summary>
    internal DysonCustomMcpServerStatus WithAuthUi(DysonMcpAuthUi ui) => new()
    {
        ServerId = ServerId,
        Transport = Transport,
        State = ui.Authorizing ? DysonCustomMcpServerConnectionState.Authorizing : State,
        Disabled = Disabled,
        IncludeMode = IncludeMode,
        ToolCount = ToolCount,
        LastError = ui.Error ?? (ui.Authorizing ? null : LastError),
        ExtensionId = ExtensionId,
        Note = Note,
        Auth = Auth,
        AuthorizedUntilUtc = AuthorizedUntilUtc,
        PendingAuthorizationUri = ui.Authorizing ? ui.PendingUri : null,
        NeedsClientId = ui.NeedsClientId,
        HasCredential = HasCredential,
        EndpointHost = EndpointHost,
        AuthorizationServerHost = AuthorizationServerHost,
    };

    private DysonCustomMcpServerStatus Copy(string? note, bool setNote, string? authorizationServerHost = null) => new()
    {
        ServerId = ServerId,
        Transport = Transport,
        State = State,
        Disabled = Disabled,
        IncludeMode = IncludeMode,
        ToolCount = ToolCount,
        LastError = LastError,
        ExtensionId = ExtensionId,
        Note = setNote ? note : Note,
        Auth = Auth,
        AuthorizedUntilUtc = AuthorizedUntilUtc,
        PendingAuthorizationUri = PendingAuthorizationUri,
        NeedsClientId = NeedsClientId,
        HasCredential = HasCredential,
        EndpointHost = EndpointHost,
        AuthorizationServerHost = authorizationServerHost ?? AuthorizationServerHost,
    };
}
