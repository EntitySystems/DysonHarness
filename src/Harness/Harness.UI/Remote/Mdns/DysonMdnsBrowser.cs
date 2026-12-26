using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using DysonHarness;
using Microsoft.Extensions.Logging;

namespace Harness.UI.Remote.Mdns;

/// <summary>
/// Browses DNS-SD service instances through the OS mDNS responder (Windows <c>dnsapi.dll</c>, macOS <c>libsystem_dnssd</c>),
/// the counterpart of <see cref="DysonMdnsAdvertiser"/>. Other OSes yield an empty stream (manual address is used).
/// </summary>
/// <remarks>
/// <see cref="BrowseAsync"/> never throws except <see cref="OperationCanceledException"/>: an unusable platform or OS error
/// logs one line and ends the stream. Native handles are released when the enumeration ends or is cancelled.
/// Callbacks run on OS threads and only write to an unbounded channel, so nothing here touches the Blazor circuit.
/// </remarks>
public sealed partial class DysonMdnsBrowser : IDysonMdnsBrowser
{
    public const string NotSupportedMessage = "mDNS browse not supported on this OS; use manual address";

    private readonly ILogger? _log;

    public DysonMdnsBrowser(ILogger<DysonMdnsBrowser>? log = null) => _log = log;

    public async IAsyncEnumerable<DysonMdnsRecord> BrowseAsync(string serviceType, [EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<DysonMdnsRecord>(new UnboundedChannelOptions { SingleReader = true });
        var session = await Task.Run(() => Start(serviceType, channel.Writer), ct).ConfigureAwait(false);
        if (session is null)
            yield break;

        try
        {
            await foreach (var record in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                yield return record;
        }
        finally
        {
            session.Dispose();
        }
    }

    private IDisposable? Start(string serviceType, ChannelWriter<DysonMdnsRecord> writer)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return StartWindows(serviceType, writer);
            if (OperatingSystem.IsMacOS())
                return StartMacOS(serviceType, writer);
            Log(NotSupportedMessage, debug: true);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException)
        {
            Log("mDNS browse: the OS DNS-SD library is unavailable: " + ex.Message);
        }
        catch (Exception ex)
        {
            Log("mDNS browse failed to start: " + ex.Message);
        }

        return null;
    }

    private void Log(string message, bool debug = false)
    {
        if (_log is null)
            Trace.WriteLine(message);
        else if (debug)
            _log.LogDebug("{Message}", message);
        else
            _log.LogWarning("{Message}", message);
    }
}
