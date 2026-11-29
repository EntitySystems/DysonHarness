using System.Text;
using DysonHarness;

namespace Harness.Tests;

public class DysonMdnsTxtTests
{
    [Fact]
    public void Txt_contains_required_keys_and_fp_is_64_hex()
    {
        var fp = new string('A', 64);
        var longName = new string('é', 40); // 80 UTF-8 bytes
        var txt = DysonRemoteTxtRecord.Build("0f8fad5b-d9cb-469f-a165-70867728950e", longName, "2026.11.1", fp).Value;

        Assert.Equal(["api", "fp", "id", "name", "tls", "ver"], txt.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("1", txt["api"]);
        Assert.Equal("1", txt["tls"]);
        Assert.Matches("^[0-9a-f]{64}$", txt["fp"]);
        Assert.True(Encoding.UTF8.GetByteCount(txt["name"]) <= 63);
        Assert.Equal(31, txt["name"].Length);
        Assert.All(txt, kv => Assert.True(kv.Key.Length + 1 + Encoding.UTF8.GetByteCount(kv.Value) <= 255));

        Assert.True(DysonRemoteTxtRecord.Build("id", "n", "v", "abc").IsError);
        Assert.True(DysonRemoteTxtRecord.Build("id", "n", new string('9', 300), fp).IsError);
    }

    [Fact]
    public void Instance_label_fits_63_utf8_bytes_without_splitting_chars()
    {
        var label = Harness.UI.Remote.Mdns.DysonMdnsAdvertiser.ToInstanceLabel(string.Concat(Enumerable.Repeat("我😀", 30)) + ".x");

        Assert.True(Encoding.UTF8.GetByteCount(label) <= 63);
        Assert.DoesNotContain('.', label);
        Assert.False(char.IsHighSurrogate(label[^1]));
    }
}
