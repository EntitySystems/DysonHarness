using System.Net;

namespace DysonHarness;

/// <summary>
/// One raw DNS-SD observation of a service instance. <see cref="Lost"/> records only carry <see cref="InstanceName"/>.
/// </summary>
/// <param name="InstanceName">The instance label (e.g. <c>Office PC</c>), without service type or domain; the key of a peer.</param>
/// <param name="HostName">Target host (e.g. <c>MYPC.local</c>), when the resolver knows it.</param>
/// <param name="Port">Service port, 0 when unknown.</param>
/// <param name="Addresses">Resolved addresses (any family, any order); may be empty.</param>
/// <param name="Txt">Decoded TXT key/values.</param>
/// <param name="Lost">The instance went away.</param>
public sealed record DysonMdnsRecord(
    string InstanceName,
    string? HostName,
    int Port,
    IReadOnlyList<IPAddress> Addresses,
    IReadOnlyDictionary<string, string> Txt,
    bool Lost = false);

/// <summary>
/// Native mDNS / DNS-SD browser port (implemented per OS in Harness.UI). Never throws except
/// <see cref="OperationCanceledException"/>; an unusable platform or OS error ends the stream (empty) after a log line.
/// </summary>
public interface IDysonMdnsBrowser
{
    /// <summary>Streams instance observations of <paramref name="serviceType"/> (e.g. <c>_dysonharness._tcp</c>) until <paramref name="ct"/> is cancelled; releases native handles on exit.</summary>
    IAsyncEnumerable<DysonMdnsRecord> BrowseAsync(string serviceType, CancellationToken ct);
}
