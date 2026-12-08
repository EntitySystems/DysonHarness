using System.Net;
using System.Threading.Channels;
using DysonHarness;

namespace Harness.Tests.Machines;

public class DysonLanMdnsDiscoveryTests
{
    private const string Fp = "ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12";
    private const string Self = "11111111-1111-1111-1111-111111111111";
    private const string Peer = "22222222-2222-2222-2222-222222222222";

    private sealed class FakeBrowser(IEnumerable<DysonMdnsRecord> records) : IDysonMdnsBrowser
    {
        public string? ServiceType { get; private set; }

        public async IAsyncEnumerable<DysonMdnsRecord> BrowseAsync(
            string serviceType, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            ServiceType = serviceType;
            foreach (var r in records)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return r;
            }
        }
    }

    private static Dictionary<string, string> Txt(string id = Peer, string name = "Office PC", string ver = "1.0.0") =>
        new() { ["id"] = id, ["name"] = name, ["ver"] = ver, ["api"] = "1", ["tls"] = "1", ["fp"] = Fp };

    private static DysonMdnsRecord Rec(
        string instance = "Office PC",
        Dictionary<string, string>? txt = null,
        string? host = "OFFICE.local.",
        int port = 47100,
        string[]? addresses = null) =>
        new(instance, host, port, (addresses ?? []).Select(IPAddress.Parse).ToList(), txt ?? Txt());

    private static async Task<List<DysonPeerAnnouncement>> RunAsync(params DysonMdnsRecord[] records)
    {
        var discovery = new DysonLanMdnsDiscovery(new FakeBrowser(records), Self);
        var result = new List<DysonPeerAnnouncement>();
        await foreach (var a in discovery.BrowseAsync(CancellationToken.None))
            result.Add(a);
        return result;
    }

    [Fact]
    public async Task Found_maps_endpoint_and_info_and_browses_the_dyson_service_type()
    {
        var browser = new FakeBrowser([Rec(addresses: ["192.168.1.20"])]);
        var discovery = new DysonLanMdnsDiscovery(browser, Self);

        var list = new List<DysonPeerAnnouncement>();
        await foreach (var a in discovery.BrowseAsync(CancellationToken.None))
            list.Add(a);

        var found = Assert.Single(list);
        Assert.Equal("lan-mdns", discovery.Name);
        Assert.Equal("_dysonharness._tcp", browser.ServiceType);
        Assert.Equal(DysonPeerAnnouncementKind.Found, found.Kind);
        Assert.Equal(new DysonPeerEndpoint("lan-https-signalr", "192.168.1.20", 47100, Peer), found.Endpoint);
        Assert.Equal(new DysonPeerInfo(Peer, "Office PC", "1.0.0", 1, Fp), found.Info);
    }

    [Fact]
    public async Task Updated_when_txt_changes_and_duplicates_are_dropped()
    {
        var list = await RunAsync(
            Rec(addresses: ["192.168.1.20"]),
            Rec(addresses: ["192.168.1.20"]),
            Rec(txt: Txt(ver: "2.0.0"), addresses: ["192.168.1.20"]));

        Assert.Equal([DysonPeerAnnouncementKind.Found, DysonPeerAnnouncementKind.Updated], list.Select(a => a.Kind));
        Assert.Equal("2.0.0", list[1].Info!.Version);
    }

    [Fact]
    public async Task Lost_carries_the_last_known_endpoint_and_a_second_lost_is_ignored()
    {
        var gone = new DysonMdnsRecord("Office PC", null, 0, [], new Dictionary<string, string>(), Lost: true);

        var list = await RunAsync(Rec(addresses: ["192.168.1.20"]), gone, gone);

        Assert.Equal([DysonPeerAnnouncementKind.Found, DysonPeerAnnouncementKind.Lost], list.Select(a => a.Kind));
        Assert.Equal("192.168.1.20", list[1].Endpoint.Host);
        Assert.Equal(Peer, list[1].Endpoint.PeerId);
    }

    [Fact]
    public async Task Bad_txt_is_skipped()
    {
        var noFp = Txt();
        noFp.Remove("fp");

        var list = await RunAsync(Rec(txt: noFp, addresses: ["192.168.1.20"]), Rec("Other", Txt(), addresses: ["192.168.1.21"]));

        var only = Assert.Single(list);
        Assert.Equal("192.168.1.21", only.Endpoint.Host);
    }

    [Fact]
    public async Task Local_install_is_excluded()
    {
        var list = await RunAsync(Rec(txt: Txt(id: Self.ToUpperInvariant()), addresses: ["192.168.1.20"]));

        Assert.Empty(list);
    }

    [Fact]
    public async Task Self_is_resolved_lazily_from_the_callback()
    {
        var discovery = new DysonLanMdnsDiscovery(
            new FakeBrowser([Rec(txt: Txt(id: Self), addresses: ["192.168.1.20"])]),
            _ => Task.FromResult<string?>(Self));

        var list = new List<DysonPeerAnnouncement>();
        await foreach (var a in discovery.BrowseAsync(CancellationToken.None))
            list.Add(a);

        Assert.Empty(list);
    }

    [Fact]
    public async Task Ipv4_is_preferred_over_ipv6_and_link_local_then_host_name()
    {
        var mixed = await RunAsync(Rec("A", addresses: ["fe80::1", "169.254.3.4", "10.0.0.5"]));
        var v6Only = await RunAsync(Rec("B", host: "OFFICE.local.", addresses: ["fe80::1"]));
        var none = await RunAsync(Rec("C", host: null, addresses: []));

        Assert.Equal("10.0.0.5", Assert.Single(mixed).Endpoint.Host);
        Assert.Equal("OFFICE.local", Assert.Single(v6Only).Endpoint.Host);
        Assert.Empty(none);
    }

    [Fact]
    public async Task Cancellation_ends_browsing_with_OperationCanceledException()
    {
        var channel = Channel.CreateUnbounded<DysonMdnsRecord>();
        var discovery = new DysonLanMdnsDiscovery(new ChannelBrowser(channel.Reader), Self);
        using var cts = new CancellationTokenSource();

        var consume = Task.Run(async () =>
        {
            await foreach (var _ in discovery.BrowseAsync(cts.Token))
            {
            }
        });
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consume);
    }

    // Manual live check against the real OS browser: set DYSON_MDNS_LIVE=1 and run this test with output (about 6 s).
    [Fact]
    public async Task Live_os_browse_prints_advertised_peers_when_DYSON_MDNS_LIVE_is_set()
    {
        if (Environment.GetEnvironmentVariable("DYSON_MDNS_LIVE") != "1")
            return;

        var browser = new Harness.UI.Remote.Mdns.DysonMdnsBrowser();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var lines = new List<string>();
        try
        {
            await foreach (var r in browser.BrowseAsync(DysonRemoteTxtRecord.ServiceType, cts.Token))
                lines.Add($"RAW lost={r.Lost} name='{r.InstanceName}' host={r.HostName} port={r.Port} addrs=[{string.Join(",", r.Addresses)}] txt=[{string.Join(",", r.Txt.Select(p => p.Key + "=" + p.Value))}]");
        }
        catch (OperationCanceledException)
        {
        }

        var disco = new DysonLanMdnsDiscovery(browser, (string?)null);
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            await foreach (var a in disco.BrowseAsync(cts2.Token))
                lines.Add($"ANN {a.Kind} {a.Endpoint} {a.Info}");
        }
        catch (OperationCanceledException)
        {
        }

        File.WriteAllLines(Environment.GetEnvironmentVariable("DYSON_MDNS_LIVE_OUT") ?? Path.Combine(Path.GetTempPath(), "dyson-mdns-live.txt"), lines.Count == 0 ? ["(no records)"] : lines);
    }

    private sealed class ChannelBrowser(ChannelReader<DysonMdnsRecord> reader) : IDysonMdnsBrowser
    {
        public IAsyncEnumerable<DysonMdnsRecord> BrowseAsync(string serviceType, CancellationToken ct) =>
            reader.ReadAllAsync(ct);
    }
}
