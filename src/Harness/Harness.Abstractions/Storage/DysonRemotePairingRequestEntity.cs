namespace DysonHarness;

/// <summary>Lifecycle of a remote-device pairing ticket. Stored as int.</summary>
public enum DysonRemotePairingStatus
{
    Pending = 0,
    Accepted = 1,
    Denied = 2,
    Expired = 3,
    /// <summary>The accepted token was delivered to the phone exactly once.</summary>
    Collected = 4,
    /// <summary>The phone cancelled while pending. Polls return 404.</summary>
    Cancelled = 5,
}

/// <summary>
/// EF row for table <c>remote_pairing_requests</c>: one phone pairing ticket. The ticket itself is never stored,
/// only its hex SHA-256 (<see cref="TicketHash"/>).
/// </summary>
public sealed class DysonRemotePairingRequestEntity
{
    /// <summary>Internal id; also what the desktop modal decides on.</summary>
    public Guid Id { get; set; }

    public string SubjectId { get; set; } = "";

    /// <summary>Hex SHA-256 of the ticket bytes (64 chars). Unique.</summary>
    public string TicketHash { get; set; } = "";

    public string DeviceName { get; set; } = "";

    /// <summary><c>android</c> or <c>ios</c>.</summary>
    public string Platform { get; set; } = "";

    public string AppVersion { get; set; } = "";

    /// <summary>Six digits, shown on the phone and in the desktop modal.</summary>
    public string PairingCode { get; set; } = "";

    public string RemoteAddress { get; set; } = "";

    public DysonRemotePairingStatus Status { get; set; }

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; set; }

    /// <summary>UTC. Set when allowed, denied or cancelled.</summary>
    public DateTime? DecidedUtc { get; set; }

    /// <summary>UTC.</summary>
    public DateTime ExpiresUtc { get; set; }

    /// <summary>Set at collection.</summary>
    public Guid? DeviceId { get; set; }
}
