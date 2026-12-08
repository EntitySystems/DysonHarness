using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// Which PC a work directory lives on: <see cref="Local"/> (this process) or <see cref="Remote"/> (a paired peer, by its install id).
/// <see cref="Guid.Empty"/> is the local machine, so <c>default</c> is <see cref="Local"/>.
/// </summary>
public readonly record struct DysonMachineId(Guid PeerId)
{
    public const string LocalText = "local";

    public static DysonMachineId Local => default;

    /// <summary><see cref="Guid.Empty"/> yields <see cref="Local"/>.</summary>
    public static DysonMachineId Remote(Guid peerId) => new(peerId);

    public bool IsLocal => PeerId == Guid.Empty;

    /// <summary><c>local</c> or the peer id (<c>D</c> format); round-trips <see cref="Parse"/>.</summary>
    public override string ToString() => IsLocal ? LocalText : PeerId.ToString("D");

    public static Result<DysonMachineId, string> Parse(string? text)
    {
        if (string.Equals(text?.Trim(), LocalText, StringComparison.OrdinalIgnoreCase))
            return Result<DysonMachineId, string>.AsValue(Local);
        if (Guid.TryParse(text, out var peerId) && peerId != Guid.Empty)
            return Result<DysonMachineId, string>.AsValue(Remote(peerId));
        return Result<DysonMachineId, string>.AsError("Invalid machine id.");
    }
}

/// <summary>What the UI carries to point at one work directory on one machine.</summary>
public readonly record struct DysonWorkDirectoryRef(DysonMachineId Machine, Guid WorkDirectoryId);

/// <summary>What a machine lets this client do. The local machine has <see cref="All"/>.</summary>
[Flags]
public enum DysonMachineCapabilities
{
    None = 0,
    NormalSessions = 1,
    ManageWorkDirectories = 2,
    SecureData = 4,
    Voice = 8,
    BrowserWindow = 16,
    ChangesStream = 32,
    All = NormalSessions | ManageWorkDirectories | SecureData | Voice | BrowserWindow | ChangesStream,
}

public enum DysonMachineConnectionState
{
    Connected,
    Connecting,
    Reconnecting,
    Offline,
    RePairNeeded,
    IdentityChanged,
}

public enum DysonPeerChannelState
{
    Connecting,
    Connected,
    Reconnecting,
    Closed,
}

/// <summary>Where a peer can be reached. <see cref="Transport"/> is the opaque name of the <see cref="IDysonPeerTransport"/> that understands it.</summary>
public sealed record DysonPeerEndpoint(string Transport, string Host, int Port, string PeerId);

/// <summary>What a peer says about itself (mDNS TXT or <c>GET /api/remote/info</c>). <see cref="Fingerprint"/> is lowercase hex SHA-256 of the leaf certificate.</summary>
public sealed record DysonPeerInfo(string PeerId, string Name, string Version, int Api, string Fingerprint);

public enum DysonPeerAnnouncementKind
{
    Found,
    Updated,
    Lost,
}

/// <summary>One discovery event. <see cref="Info"/> is null for <see cref="DysonPeerAnnouncementKind.Lost"/> when the provider only knows the endpoint.</summary>
public sealed record DysonPeerAnnouncement(DysonPeerAnnouncementKind Kind, DysonPeerEndpoint Endpoint, DysonPeerInfo? Info);

/// <summary>A prompt to the Meta root of a channel: plain text, or text with images (C23), or text with staged uploads (C33), never both.</summary>
public sealed record DysonMetaPromptRequest(
    string Text,
    string? ClientMessageId = null,
    IReadOnlyList<PromptImageDto>? Images = null,
    IReadOnlyList<Guid>? UploadIds = null);

/// <summary>C40: one Meta scratch file in a list, without its body.</summary>
public sealed record ScratchFileSummaryDto(long Id, string Title, DateTime UpdatedUtc, int Chars);

/// <summary>C41: one session todo. <see cref="Status"/> is the <see cref="DysonSessionTodoStatus"/> name.</summary>
public sealed record TodoDto(
    string TaskCode,
    string DisplayName,
    string Status,
    IReadOnlyList<string> Comments,
    DateTime UpdatedUtc);

/// <summary>
/// A media request answer (C32 shape): status 200 / 206 / 304 / 416, the headers a player needs, and the body.
/// Dispose to release the body (file handle or buffer).
/// </summary>
public sealed class DysonMachineMediaResponse(
    int statusCode,
    string? contentType,
    long? contentLength,
    string? etag,
    string? contentRange,
    Stream body) : IAsyncDisposable
{
    public int StatusCode { get; } = statusCode;
    public string? ContentType { get; } = contentType;
    public long? ContentLength { get; } = contentLength;

    /// <summary>The header value, quoted.</summary>
    public string? Etag { get; } = etag;

    /// <summary>The <c>Content-Range</c> header value (206 and 416 only).</summary>
    public string? ContentRange { get; } = contentRange;

    public Stream Body { get; } = body;

    public ValueTask DisposeAsync() => Body.DisposeAsync();
}
