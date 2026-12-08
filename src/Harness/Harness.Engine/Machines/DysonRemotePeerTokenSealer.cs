namespace DysonHarness;

/// <summary>
/// Seals a peer's bearer token for <c>remote_peers.TokenEnvelope</c> with the plugin-variable AES-GCM protector
/// (subject <see cref="DysonSubjects.Local"/>, installation id = peer id, variable <see cref="VariableName"/>), so an envelope
/// cannot be moved between peers. The token is never logged and never leaves this class except as the opened string.
/// </summary>
public sealed class DysonRemotePeerTokenSealer(DysonPluginVariableProtector protector)
{
    public const string VariableName = "remote_peer_token";

    private readonly DysonPluginVariableProtector _protector =
        protector ?? throw new ArgumentNullException(nameof(protector));

    public Result<byte[], string> Seal(Guid peerId, string token)
    {
        if (string.IsNullOrEmpty(token))
            return Result<byte[], string>.AsError("Peer token is required.");
        var sealedToken = _protector.Protect(DysonSubjects.Local, peerId, VariableName, token);
        return sealedToken.IsError
            ? Result<byte[], string>.AsError("Failed to seal the peer token.")
            : sealedToken;
    }

    public Result<string, string> Open(Guid peerId, byte[]? envelope)
    {
        if (envelope is not { Length: > 0 })
            return Result<string, string>.AsError("No peer token stored.");
        var opened = _protector.Unprotect(DysonSubjects.Local, peerId, VariableName, envelope);
        if (opened.IsError)
            return Result<string, string>.AsError("Failed to open the peer token.");
        using var secret = opened.Value;
        var chars = new char[secret.Length];
        secret.CopyTo(chars);
        return Result<string, string>.AsValue(new string(chars));
    }
}
