namespace DysonHarness;

/// <summary>One open client connection as the registry sees it (SignalR today; a relay or mTLS link later).</summary>
public interface IDysonRemotePeer
{
    string ConnectionId { get; }

    DysonRemoteDeviceIdentity Caller { get; }

    /// <summary>Sends one server-to-client event. A gone connection is an error result, never an exception.</summary>
    Task<VoidResult<string>> SendAsync(string method, object?[] args);

    /// <summary>Closes the connection now. Idempotent.</summary>
    void Abort();
}
