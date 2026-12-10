using DysonHarness;

namespace Harness.Tests;

public class DysonRemoteTxtRecordTests
{
    private static readonly string Fp = new('A', 64);

    private static Dictionary<string, string> Built(string name = "Office PC")
    {
        var built = DysonRemoteTxtRecord.Build("install-1", name, "1.2.3", Fp);
        Assert.True(built.IsSuccess, built.IsError ? built.Error : null);
        return new Dictionary<string, string>(built.Value);
    }

    [Fact]
    public void TryParse_round_trips_Build()
    {
        var parsed = DysonRemoteTxtRecord.TryParse(Built());

        Assert.True(parsed.IsSuccess, parsed.IsError ? parsed.Error : null);
        Assert.Equal(new DysonPeerInfo("install-1", "Office PC", "1.2.3", DysonRemoteTxtRecord.ApiVersion, Fp.ToLowerInvariant()), parsed.Value);
    }

    [Fact]
    public void TryParse_reads_keys_case_insensitively_and_defaults_name_and_version()
    {
        var txt = Built();
        txt.Remove("name");
        txt.Remove("ver");
        var upper = txt.ToDictionary(p => p.Key.ToUpperInvariant(), p => p.Value);

        var parsed = DysonRemoteTxtRecord.TryParse(upper);

        Assert.True(parsed.IsSuccess, parsed.IsError ? parsed.Error : null);
        Assert.Equal("", parsed.Value.Name);
        Assert.Equal("", parsed.Value.Version);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("api")]
    [InlineData("tls")]
    [InlineData("fp")]
    public void TryParse_fails_when_a_required_key_is_missing(string key)
    {
        var txt = Built();
        txt.Remove(key);

        var parsed = DysonRemoteTxtRecord.TryParse(txt);

        Assert.True(parsed.IsError);
        Assert.Contains(key, parsed.Error);
    }

    [Theory]
    [InlineData("api", "x")]
    [InlineData("api", "0")]
    [InlineData("api", "-1")]
    [InlineData("tls", "0")]
    [InlineData("fp", "abc")]
    [InlineData("fp", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("id", "  ")]
    public void TryParse_fails_on_a_bad_value(string key, string value)
    {
        var txt = Built();
        txt[key] = value;

        Assert.True(DysonRemoteTxtRecord.TryParse(txt).IsError);
    }

    [Fact]
    public void TryParse_fails_on_a_null_record()
    {
        Assert.True(DysonRemoteTxtRecord.TryParse(null).IsError);
    }
}
