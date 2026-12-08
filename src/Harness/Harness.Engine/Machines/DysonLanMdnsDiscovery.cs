using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace DysonHarness;

/// <summary>
/// LAN discovery over native mDNS: turns raw <see cref="DysonMdnsRecord"/>s of <c>_dysonharness._tcp</c> into
/// Found / Updated / Lost announcements. Records whose TXT does not parse are skipped; the local install is excluded
/// (self-connect guard).
/// </summary>
public sealed class DysonLanMdnsDiscovery : IDysonPeerDiscovery
{
    public const string DiscoveryName = "lan-mdns";
    public const string TransportName = "lan-https-signalr";

    private readonly IDysonMdnsBrowser _browser;
    private readonly Func<CancellationToken, Task<string?>> _localInstallId;

    /// <param name="localInstallId">Resolves this install's id (null while it does not exist yet; asked again for the next record).</param>
    public DysonLanMdnsDiscovery(IDysonMdnsBrowser browser, Func<CancellationToken, Task<string?>> localInstallId)
    {
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
        _localInstallId = localInstallId ?? throw new ArgumentNullException(nameof(localInstallId));
    }

    public DysonLanMdnsDiscovery(IDysonMdnsBrowser browser, string? localInstallId)
        : this(browser, _ => Task.FromResult(localInstallId))
    {
    }

    public string Name => DiscoveryName;

    public async IAsyncEnumerable<DysonPeerAnnouncement> BrowseAsync([EnumeratorCancellation] CancellationToken ct)
    {
        // Last Found/Updated per instance name: Lost needs it, duplicates are dropped against it.
        var known = new Dictionary<string, DysonPeerAnnouncement>(StringComparer.OrdinalIgnoreCase);
        string? self = null;

        await foreach (var rec in _browser.BrowseAsync(DysonRemoteTxtRecord.ServiceType, ct).ConfigureAwait(false))
        {
            if (rec.Lost)
            {
                if (known.Remove(rec.InstanceName, out var gone))
                    yield return gone with { Kind = DysonPeerAnnouncementKind.Lost };
                continue;
            }

            var parsed = DysonRemoteTxtRecord.TryParse(rec.Txt);
            var endpoint = parsed.IsSuccess ? ToEndpoint(rec, parsed.Value) : null;
            if (endpoint is null)
            {
                // A known peer that now advertises garbage is no longer usable.
                if (known.Remove(rec.InstanceName, out var broken))
                    yield return broken with { Kind = DysonPeerAnnouncementKind.Lost };
                continue;
            }

            self ??= await _localInstallId(ct).ConfigureAwait(false);
            if (self is not null && string.Equals(self.Trim(), parsed.Value.PeerId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!known.TryGetValue(rec.InstanceName, out var prev))
            {
                var found = new DysonPeerAnnouncement(DysonPeerAnnouncementKind.Found, endpoint, parsed.Value);
                known[rec.InstanceName] = found;
                yield return found;
                continue;
            }

            if (prev.Endpoint == endpoint && prev.Info == parsed.Value)
                continue;

            if (!string.Equals(prev.Endpoint.PeerId, endpoint.PeerId, StringComparison.OrdinalIgnoreCase))
            {
                // Same instance name, different install: the old peer is gone.
                yield return prev with { Kind = DysonPeerAnnouncementKind.Lost };
                var replaced = new DysonPeerAnnouncement(DysonPeerAnnouncementKind.Found, endpoint, parsed.Value);
                known[rec.InstanceName] = replaced;
                yield return replaced;
                continue;
            }

            var updated = new DysonPeerAnnouncement(DysonPeerAnnouncementKind.Updated, endpoint, parsed.Value);
            known[rec.InstanceName] = updated;
            yield return updated;
        }
    }

    // Host = preferred IPv4 (routable before link-local), else the host name without its root dot. Null = not reachable yet.
    private static DysonPeerEndpoint? ToEndpoint(DysonMdnsRecord rec, DysonPeerInfo info)
    {
        if (rec.Port is < 1 or > ushort.MaxValue)
            return null;

        var v4 = rec.Addresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
            .OrderBy(a => a.GetAddressBytes() is [169, 254, ..])
            .FirstOrDefault();
        var host = v4?.ToString() ?? rec.HostName?.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(host) ? null : new DysonPeerEndpoint(TransportName, host, rec.Port, info.PeerId);
    }
}
