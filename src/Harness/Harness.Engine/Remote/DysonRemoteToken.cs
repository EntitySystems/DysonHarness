using System.Buffers.Text;
using System.Security.Cryptography;

namespace DysonHarness;

/// <summary>
/// Remote Device Access secrets. Token format <c>dyson1.{tokenId}.{secret}</c> (16 + 32 random bytes, base64url, no
/// padding). Tickets are 32 random bytes base64url (43 chars). Only hex SHA-256 hashes are stored.
/// </summary>
public static class DysonRemoteToken
{
    public const string Prefix = "dyson1.";
    private const int TicketBytes = 32;
    private const int TokenIdBytes = 16;
    private const int SecretBytes = 32;

    public sealed record MintedToken(string Token, string TokenId, string SecretHash);

    public sealed record ParsedToken(string TokenId, byte[] Secret);

    /// <summary>New ticket (43 chars) and its stored hash.</summary>
    public static (string Ticket, string TicketHash) NewTicket()
    {
        var bytes = RandomNumberGenerator.GetBytes(TicketBytes);
        return (Base64Url.EncodeToString(bytes), HexSha256(bytes));
    }

    /// <summary>Hash of a presented ticket; error when it is not 32 base64url bytes.</summary>
    public static Result<string, string> HashTicket(string? ticket)
    {
        var bytes = Decode(ticket, TicketBytes);
        return bytes is null
            ? Result<string, string>.AsError("invalid_ticket")
            : Result<string, string>.AsValue(HexSha256(bytes));
    }

    public static MintedToken Mint()
    {
        var tokenId = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenIdBytes));
        var secret = RandomNumberGenerator.GetBytes(SecretBytes);
        var token = Prefix + tokenId + "." + Base64Url.EncodeToString(secret);
        var hash = HexSha256(secret);
        CryptographicOperations.ZeroMemory(secret);
        return new MintedToken(token, tokenId, hash);
    }

    public static Result<ParsedToken, string> Parse(string? token)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return Result<ParsedToken, string>.AsError("invalid_token");
        var rest = token.AsSpan(Prefix.Length);
        var dot = rest.IndexOf('.');
        if (dot <= 0)
            return Result<ParsedToken, string>.AsError("invalid_token");
        var tokenId = rest[..dot].ToString();
        if (Decode(tokenId, TokenIdBytes) is null)
            return Result<ParsedToken, string>.AsError("invalid_token");
        var secret = Decode(rest[(dot + 1)..].ToString(), SecretBytes);
        return secret is null
            ? Result<ParsedToken, string>.AsError("invalid_token")
            : Result<ParsedToken, string>.AsValue(new ParsedToken(tokenId, secret));
    }

    /// <summary>Constant-time compare of SHA-256(<paramref name="secret"/>) with the stored hex hash.</summary>
    public static bool VerifySecret(byte[] secret, string storedHexHash)
    {
        byte[] stored;
        try
        {
            stored = Convert.FromHexString(storedHexHash ?? "");
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = SHA256.HashData(secret);
        return stored.Length == actual.Length && CryptographicOperations.FixedTimeEquals(actual, stored);
    }

    public static string HexSha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[]? Decode(string? text, int expectedBytes)
    {
        if (string.IsNullOrEmpty(text) || text.Length != Base64Url.GetEncodedLength(expectedBytes))
            return null;
        if (!Base64Url.IsValid(text.AsSpan(), out var decodedLength) || decodedLength != expectedBytes)
            return null;
        var buffer = new byte[expectedBytes];
        return Base64Url.TryDecodeFromChars(text, buffer, out var written) && written == expectedBytes
            ? buffer
            : null;
    }
}
