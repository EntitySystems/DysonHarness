namespace DysonHarness;

/// <summary>User-facing text for the Remote PCs UI: error codes, connection states, manual host:port entry, codes and fingerprints.</summary>
public static class DysonRemotePeerText
{
    /// <summary>Default Remote Device Access listen port (<see cref="DysonAppSettingKeys"/>).</summary>
    public const int DefaultPort = 47100;

    /// <summary>Human text for a connector / pairing / transport / machine error code; anything else is returned unchanged.</summary>
    public static string Describe(string? error) => error switch
    {
        null or "" => "Something went wrong.",
        DysonRemotePeerConnector.UnknownPeerError => "That PC is not paired.",
        DysonRemotePeerConnector.RePairNeededError => "That PC no longer accepts this one. Forget it and pair again.",
        DysonLanHubTransport.IdentityChangedError => "Server identity changed — re-pair. The PC presented a different certificate; forget it and pair again if you trust it.",
        DysonLanHubTransport.UnreachableError => "Could not reach that PC. Check it is on, on this network, and has remote access enabled.",
        DysonLanHubTransport.UnsupportedApiError => "That PC runs an incompatible Dyson version. Update both PCs.",
        DysonLanHubTransport.UnauthorizedError => "That PC rejected this one's token. Pair again.",
        DysonRemotePeerConnector.SelfPeerError => "That's this Dyson. Pick another PC, or another Dyson on this PC.",
        DysonRemotePeerConnector.NoTransportError => "No way to connect to that address.",
        DysonRemotePeerConnector.FingerprintMismatchError => "That PC's certificate is not the one you confirmed. Nothing was sent. Check the address and try again.",
        DysonPeerPairingClient.DeniedError => "The other PC denied the pairing request.",
        DysonPeerPairingClient.ExpiredError => "The pairing request expired before it was approved.",
        DysonPeerPairingClient.CancelledError => "Pairing cancelled.",
        DysonPeerPairingClient.TooManyPendingError => "That PC has too many pending pairing requests. Try again shortly.",
        DysonPeerPairingClient.TicketLostError => "That PC lost the pairing request (it may have restarted). Request again.",
        DysonPeerPairingClient.InvalidRequestError => "That PC rejected the pairing request. It may run an older Dyson: update Dyson on that PC, then try again.",
        DysonPeerPairingClient.DesktopUnsupportedError => "That PC runs an older Dyson that can't pair with desktops yet. Update Dyson on that PC, then try again.",
        "invalid_info" => "That address did not answer like a Dyson PC.",
        "unknown_plan" => "That plan no longer exists on the remote PC.",
        "unknown_session" or "unknown_turn" or "unknown_tool_call" => "That item no longer exists on the remote PC.",
        "not_meta_descendant" or "not_meta_session" => "That agent is not part of this Meta agent.",
        DysonLocalMasterMachine.NotSupportedYetError => "Not supported on a remote PC yet.",
        DysonMasterMachineRegistry.UnknownMachineError => "That PC is not connected.",
        _ => error,
    };

    public static string StateLabel(DysonMachineConnectionState state) => state switch
    {
        DysonMachineConnectionState.Connected => "Connected",
        DysonMachineConnectionState.Connecting => "Connecting",
        DysonMachineConnectionState.Reconnecting => "Reconnecting",
        DysonMachineConnectionState.RePairNeeded => "Re-pair needed",
        DysonMachineConnectionState.IdentityChanged => "Identity changed",
        _ => "Offline",
    };

    /// <summary>
    /// Parses <c>host</c>, <c>host:port</c>, <c>[v6]</c> or <c>[v6]:port</c>. A bare IPv6 address (several colons, no brackets) takes
    /// <paramref name="defaultPort"/>.
    /// </summary>
    public static Result<(string Host, int Port), string> ParseHostPort(string? text, int defaultPort = DefaultPort)
    {
        var s = text?.Trim() ?? "";
        if (s.Length == 0)
            return Result<(string, int), string>.AsError("Enter a host name or address.");

        string host;
        string? portText = null;
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close < 2)
                return Result<(string, int), string>.AsError("Invalid IPv6 address.");
            host = s[1..close];
            var rest = s[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                    return Result<(string, int), string>.AsError("Invalid address.");
                portText = rest[1..];
            }
        }
        else if (s.Count(c => c == ':') == 1)
        {
            var colon = s.IndexOf(':');
            host = s[..colon];
            portText = s[(colon + 1)..];
        }
        else
        {
            host = s;
        }

        if (host.Length == 0 || host.Any(char.IsWhiteSpace) || host.Contains('/'))
            return Result<(string, int), string>.AsError("Invalid host.");

        var port = defaultPort;
        if (portText is not null && (!int.TryParse(portText, out port) || port is < 1 or > 65535))
            return Result<(string, int), string>.AsError("Port must be 1-65535.");

        return Result<(string, int), string>.AsValue((host, port));
    }

    /// <summary><c>123456</c> → <c>123 456</c>.</summary>
    public static string FormatCode(string? code) =>
        code is { Length: 6 } ? $"{code[..3]} {code[3..]}" : code ?? "";

    /// <summary>First 16 hex chars of a fingerprint in groups of 4 (<c>ab12 cd34 …</c>); the full value goes in a tooltip.</summary>
    public static string ShortFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            return "";
        var head = fingerprint.Length > 16 ? fingerprint[..16] : fingerprint;
        return string.Join(' ', head.Chunk(4).Select(c => new string(c)));
    }
}

/// <summary>
/// The remote Meta transcript in display order: a page load replaces it, a <c>TurnUpserted</c> push replaces the turn with the same
/// id in place or appends it. Not thread-safe; the owning page serialises calls (circuit).
/// </summary>
public sealed class DysonRemoteTurnList
{
    private readonly List<TurnDto> _turns = [];

    public IReadOnlyList<TurnDto> Turns => _turns;

    public void Reset(IEnumerable<TurnDto> turns)
    {
        _turns.Clear();
        foreach (var turn in turns)
            Upsert(turn);
    }

    public void Upsert(TurnDto turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var index = _turns.FindIndex(t => t.Id == turn.Id);
        if (index >= 0)
            _turns[index] = turn;
        else
            _turns.Add(turn);
    }
}
