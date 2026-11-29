using DysonHarness;

namespace Harness.UI.Remote.Mdns;

/// <summary>
/// Advertises the remote-access endpoint as <c>_dysonharness._tcp</c> through the OS mDNS responder
/// (Windows <c>dnsapi.dll</c>, macOS <c>libsystem_dnssd</c>). Other OSes get a successful no-op with
/// <see cref="Status"/> explaining that the manual address must be used.
/// </summary>
/// <remarks>
/// Not thread-affine; calls are serialized by an internal lock. <see cref="Start"/> blocks for up to ~3 s on
/// Windows while the async registration completes, so call it off the Blazor circuit (<c>Task.Run</c>).
/// </remarks>
public sealed partial class DysonMdnsAdvertiser : IDisposable
{
    /// <summary>DNS-SD service type (domain is always <c>local.</c>).</summary>
    public const string ServiceType = "_dysonharness._tcp";

    public const string NotSupportedMessage = "mDNS not supported on this OS; use manual address";

    private readonly object _gate = new();
    private bool _advertising;
    private string? _status;

    /// <summary>Human-readable state of the advertiser (success detail, "not supported" note, or last error); null before first Start.</summary>
    public string? Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>True only when an OS responder registration is live (never true on unsupported OSes).</summary>
    public bool IsAdvertising
    {
        get { lock (_gate) return _advertising; }
    }

    /// <summary>
    /// Registers <paramref name="instanceName"/> on <paramref name="port"/> with <paramref name="txt"/>.
    /// Starting while already started stops the previous registration first (restart).
    /// On an unsupported OS this succeeds as a no-op and sets <see cref="Status"/> to <see cref="NotSupportedMessage"/>.
    /// </summary>
    public VoidResult<string> Start(string instanceName, int port, IReadOnlyDictionary<string, string> txt)
    {
        if (string.IsNullOrWhiteSpace(instanceName))
            return VoidResult<string>.AsError("mDNS instance name is required.");
        if (port is < 1 or > ushort.MaxValue)
            return VoidResult<string>.AsError("mDNS port must be between 1 and 65535.");
        ArgumentNullException.ThrowIfNull(txt);

        lock (_gate)
        {
            StopLocked();

            VoidResult<string> result;
            if (OperatingSystem.IsWindows())
                result = StartWindows(instanceName.Trim(), port, txt);
            else if (OperatingSystem.IsMacOS())
                result = StartMacOS(instanceName.Trim(), port, txt);
            else
            {
                _status = NotSupportedMessage;
                return VoidResult<string>.Success;
            }

            if (result.IsError)
            {
                _status = result.Error;
                return result;
            }

            _advertising = true;
            _status = $"Advertising \"{instanceName.Trim()}\" as {ServiceType} on port {port}";
            return result;
        }
    }

    /// <summary>Deregisters the service. Safe to call when not started or on unsupported OSes.</summary>
    public VoidResult<string> Stop()
    {
        lock (_gate)
            return StopLocked();
    }

    public void Dispose() => Stop();

    private VoidResult<string> StopLocked()
    {
        var wasAdvertising = _advertising;
        _advertising = false;

        VoidResult<string> result = VoidResult<string>.Success;
        if (OperatingSystem.IsWindows())
            result = StopWindows();
        else if (OperatingSystem.IsMacOS())
            result = StopMacOS();

        if (result.IsError)
            _status = result.Error;
        else if (wasAdvertising)
            _status = "mDNS advertising stopped";
        return result;
    }

    /// <summary>Instance label safe for a single DNS label: no dots, at most 63 UTF-16 chars.</summary>
    internal static string ToInstanceLabel(string instanceName)
    {
        var label = instanceName.Replace('.', '-').Trim();
        return label.Length > 63 ? label[..63] : label;
    }
}
