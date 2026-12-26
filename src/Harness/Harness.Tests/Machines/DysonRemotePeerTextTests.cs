using DysonHarness;

namespace Harness.Tests.Machines;

public class DysonRemotePeerTextTests
{
    [Theory]
    [InlineData("pc1", "pc1", 47100)]
    [InlineData("pc1:5000", "pc1", 5000)]
    [InlineData("192.168.1.5:47101", "192.168.1.5", 47101)]
    [InlineData("[fe80::1]:47102", "fe80::1", 47102)]
    [InlineData("[fe80::1]", "fe80::1", 47100)]
    [InlineData("fe80::1", "fe80::1", 47100)]
    [InlineData("  host.local  ", "host.local", 47100)]
    public void ParseHostPort_accepts_host_forms(string text, string host, int port)
    {
        var parsed = DysonRemotePeerText.ParseHostPort(text);
        Assert.True(parsed.IsSuccess);
        Assert.Equal((host, port), parsed.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("pc1:")]
    [InlineData("pc1:0")]
    [InlineData("pc1:70000")]
    [InlineData("pc1:abc")]
    [InlineData("[fe80::1")]
    [InlineData("[fe80::1]x")]
    [InlineData("a b:1")]
    [InlineData("http://pc1")]
    public void ParseHostPort_rejects_bad_input(string text) =>
        Assert.True(DysonRemotePeerText.ParseHostPort(text).IsError);

    [Fact]
    public void Describe_maps_known_codes_and_passes_unknown_through()
    {
        Assert.Contains("denied", DysonRemotePeerText.Describe(DysonPeerPairingClient.DeniedError));
        Assert.Contains("re-pair", DysonRemotePeerText.Describe(DysonLanHubTransport.IdentityChangedError));
        Assert.NotEqual("unreachable", DysonRemotePeerText.Describe("unreachable"));
        Assert.Equal("some other error", DysonRemotePeerText.Describe("some other error"));
        Assert.Contains("plan", DysonRemotePeerText.Describe("unknown_plan"));
    }

    [Fact]
    public void Old_host_rejection_says_update_dyson()
    {
        Assert.Contains("Update Dyson on that PC", DysonRemotePeerText.Describe(DysonPeerPairingClient.DesktopUnsupportedError));
        Assert.Contains("older Dyson", DysonRemotePeerText.Describe(DysonPeerPairingClient.InvalidRequestError));
    }

    [Fact]
    public void IsSelf_matches_install_id_or_own_certificate_only()
    {
        var info = new DysonPeerInfo("57f8f24b-b3fc-4451-bfb6-c330023c8fb0", "PC", "1", 1, "6f9236fc" + new string('a', 56));

        Assert.True(DysonRemotePeerConnector.IsSelf(info, null, "6F9236FC" + new string('A', 56)));
        Assert.True(DysonRemotePeerConnector.IsSelf(info, "57F8F24B-B3FC-4451-BFB6-C330023C8FB0", null));
        // Another instance on the same PC: own id and certificate.
        Assert.False(DysonRemotePeerConnector.IsSelf(info, Guid.NewGuid().ToString(), new string('b', 64)));
        Assert.False(DysonRemotePeerConnector.IsSelf(info, null, null));
    }

    [Fact]
    public void Formats_code_and_fingerprint()
    {
        Assert.Equal("123 456", DysonRemotePeerText.FormatCode("123456"));
        Assert.Equal("12345", DysonRemotePeerText.FormatCode("12345"));
        Assert.Equal("ab12 cd34 ef56 7890", DysonRemotePeerText.ShortFingerprint("ab12cd34ef567890ffff"));
        Assert.Equal("", DysonRemotePeerText.ShortFingerprint(null));
    }

    [Fact]
    public void TurnList_upserts_in_place_and_appends_new()
    {
        TurnDto Turn(Guid id, string text) => new(id, "Normal", "q", text, null, DateTime.UtcNow, null, 0, null, null);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var list = new DysonRemoteTurnList();
        list.Reset([Turn(a, "1"), Turn(b, "2")]);

        list.Upsert(Turn(a, "1b"));
        list.Upsert(Turn(Guid.NewGuid(), "3"));

        Assert.Equal(["1b", "2", "3"], list.Turns.Select(t => t.AssistantText));
    }
}
