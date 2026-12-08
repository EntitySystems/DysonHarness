using System.Text;

namespace DysonHarness;

/// <summary>
/// mDNS TXT content for <c>_dysonharness._tcp</c> (contract v1): <c>id</c>, <c>name</c>, <c>ver</c>, <c>api</c>,
/// <c>tls</c>, <c>fp</c>. Pure; the native advertiser in Harness.UI publishes it.
/// </summary>
public static class DysonRemoteTxtRecord
{
    public const string ServiceType = "_dysonharness._tcp";
    public const int ApiVersion = 1;
    public const int MaxNameBytes = 63;
    public const int MaxEntryBytes = 255;

    public static Result<IReadOnlyDictionary<string, string>, string> Build(
        string installId,
        string displayName,
        string version,
        string fingerprintHex)
    {
        if (string.IsNullOrWhiteSpace(installId))
            return Result<IReadOnlyDictionary<string, string>, string>.AsError("Install id is required.");
        if (fingerprintHex is null || fingerprintHex.Length != 64 || !fingerprintHex.All(Uri.IsHexDigit))
            return Result<IReadOnlyDictionary<string, string>, string>.AsError("Fingerprint must be 64 hex chars.");

        var txt = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["id"] = installId,
            ["name"] = TruncateUtf8(displayName ?? "", MaxNameBytes),
            ["ver"] = version ?? "",
            ["api"] = ApiVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["tls"] = "1",
            ["fp"] = fingerprintHex.ToLowerInvariant(),
        };

        foreach (var (key, value) in txt)
        {
            if (Encoding.UTF8.GetByteCount(key) + 1 + Encoding.UTF8.GetByteCount(value) > MaxEntryBytes)
                return Result<IReadOnlyDictionary<string, string>, string>.AsError($"TXT entry '{key}' exceeds 255 bytes.");
        }

        return Result<IReadOnlyDictionary<string, string>, string>.AsValue(txt);
    }

    /// <summary>
    /// Reads a browsed TXT record (keys are case-insensitive, as in DNS-SD). <c>id</c>, <c>api</c>, <c>tls=1</c> and a 64-hex <c>fp</c>
    /// are required; <c>name</c> and <c>ver</c> default to "". Does not judge the api number: the connect step gates it.
    /// </summary>
    public static Result<DysonPeerInfo, string> TryParse(IReadOnlyDictionary<string, string>? txt)
    {
        if (txt is null)
            return Result<DysonPeerInfo, string>.AsError("TXT record is missing.");

        string? Get(string key) =>
            txt.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

        var id = Get("id")?.Trim();
        if (string.IsNullOrEmpty(id))
            return Result<DysonPeerInfo, string>.AsError("TXT 'id' is missing.");
        if (!int.TryParse(Get("api"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var api) || api < 1)
            return Result<DysonPeerInfo, string>.AsError("TXT 'api' is missing or invalid.");
        if (Get("tls") != "1")
            return Result<DysonPeerInfo, string>.AsError("TXT 'tls' must be 1.");
        var fp = Get("fp");
        if (fp is null || fp.Length != 64 || !fp.All(Uri.IsHexDigit))
            return Result<DysonPeerInfo, string>.AsError("TXT 'fp' must be 64 hex chars.");

        return Result<DysonPeerInfo, string>.AsValue(new DysonPeerInfo(id, Get("name") ?? "", Get("ver") ?? "", api, fp.ToLowerInvariant()));
    }

    /// <summary>Longest prefix of <paramref name="text"/> that fits <paramref name="maxBytes"/> UTF-8 bytes without splitting a char.</summary>
    public static string TruncateUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > maxBytes)
                break;
            used += rune.Utf8SequenceLength;
            sb.Append(rune.ToString());
        }

        return sb.ToString();
    }
}
