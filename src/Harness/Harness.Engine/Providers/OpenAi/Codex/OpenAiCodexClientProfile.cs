// Derived from router-for-me/CLIProxyAPI (MIT)
//   internal/auth/codex/openai_auth.go, internal/runtime/executor/codex_executor_request.go
//   @ 6e6afab99a1939525ecb6bb1f0873c8e7a9df877. See THIRD-PARTY-NOTICES.md.

using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>
/// Host-level overrides for the native ChatGPT Codex client identity, bound from config section
/// <see cref="SectionName"/> (env <c>Dyson__OpenAiCodex__UserAgent</c> / <c>Dyson__OpenAiCodex__CodexVersion</c>).
/// Not stored per subject.
/// </summary>
public sealed class OpenAiCodexClientOptions
{
    public const string SectionName = "Dyson:OpenAiCodex";

    /// <summary>Replaces <see cref="OpenAiCodexClientProfile.DefaultUserAgent"/> when non-blank.</summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// Replaces <see cref="OpenAiCodexClientProfile.CodexVersion"/> (the <c>/models</c> <c>client_version</c> query and the
    /// default User-Agent version) when it is <c>major.minor.patch</c>; a <c>-suffix</c> is stripped, anything else is ignored.
    /// </summary>
    public string? CodexVersion { get; set; }
}

/// <summary>
/// The one place that owns ChatGPT Codex OAuth and inference identity constants.
/// Classic Codex CLI login (authorization code + PKCE). SIWC is not implemented.
/// </summary>
public static class OpenAiCodexClientProfile
{
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    public const string AuthorizeUrl = "https://auth.openai.com/oauth/authorize";
    public const string TokenUrl = "https://auth.openai.com/oauth/token";

    /// <summary>Registered redirect. Host spelling is <c>localhost</c>, not <c>127.0.0.1</c>.</summary>
    public const string RedirectUri = "http://localhost:1455/auth/callback";

    public const int CallbackPort = 1455;
    public const string CallbackPath = "/auth/callback";

    public const string AuthorizeScope = "openid email profile offline_access";
    public const string RefreshScope = "openid profile email";

    /// <summary>96 random bytes, base64url without padding (128 characters).</summary>
    public const int PkceVerifierBytes = 96;

    /// <summary>OAuth state entropy (32 bytes).</summary>
    public const int StateBytes = 32;

    public const string InferenceBaseUrl = "https://chatgpt.com/backend-api/codex";
    public const string InferenceHost = "chatgpt.com";

    /// <summary>
    /// Codex CLI version the identity headers and the <c>client_version</c> query claim. The backend filters the
    /// <c>/models</c> list by this version, so an old value hides newer models. Bump it to the latest stable
    /// openai/codex release, or override with <see cref="OpenAiCodexClientOptions.CodexVersion"/>.
    /// </summary>
    public const string CodexVersion = "0.175.0";

    /// <summary>Go const <c>codexUserAgent</c> at <see cref="CodexVersion"/>.</summary>
    public static string DefaultUserAgent => UserAgentFor(CodexVersion);

    private static string UserAgentFor(string version) =>
        "codex-tui/" + version + " (Mac OS 26.5.2; arm64) iTerm.app/3.6.11 (codex-tui; " + version + ")";

    private static readonly Regex VersionPattern = new(@"^([0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9})(?:[-+].*)?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The configured <see cref="OpenAiCodexClientOptions.CodexVersion"/> as bare <c>major.minor.patch</c> (prerelease
    /// suffix stripped, as upstream does), else <see cref="CodexVersion"/>. Invalid input is logged and ignored.
    /// </summary>
    public static string EffectiveCodexVersion(OpenAiCodexClientOptions? options)
    {
        var raw = options?.CodexVersion;
        if (string.IsNullOrWhiteSpace(raw))
            return CodexVersion;

        var match = VersionPattern.Match(raw.Trim());
        if (match.Success)
            return match.Groups[1].Value;

        System.Diagnostics.Debug.WriteLine(
            $"{OpenAiCodexClientOptions.SectionName}:CodexVersion '{raw}' is not major.minor.patch; using {CodexVersion}.");
        return CodexVersion;
    }

    /// <summary>
    /// <c>GET {InferenceBaseUrl}/models?client_version=…</c>. The query is required (400 without it) and it gates which
    /// models the backend lists.
    /// </summary>
    public static string ModelsUrl(OpenAiCodexClientOptions? options) =>
        InferenceBaseUrl + "/models?client_version=" + EffectiveCodexVersion(options);

    /// <summary>Go const <c>codexOriginator</c>. Header name is <c>Originator</c>.</summary>
    public const string Originator = "codex-tui";

    /// <summary>Header name as sent by CLIProxy (not <c>ChatGPT-Account-ID</c>).</summary>
    public const string AccountIdHeader = "Chatgpt-Account-Id";

    public const string SessionIdHeader = "Session-Id";

    /// <summary>Id-token claim object that holds the ChatGPT account.</summary>
    public const string AuthClaim = "https://api.openai.com/auth";

    /// <summary>Refresh when the access token is within this window of expiry.</summary>
    public static readonly TimeSpan RefreshLead = TimeSpan.FromMinutes(5);

    /// <summary>Bounds token and refresh HTTP calls.</summary>
    public static readonly TimeSpan OAuthHttpTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long Connect waits for the browser to hit the loopback callback.</summary>
    public static readonly TimeSpan CallbackWait = TimeSpan.FromMinutes(5);

    public static string EffectiveUserAgent(OpenAiCodexClientOptions? options) =>
        string.IsNullOrWhiteSpace(options?.UserAgent)
            ? UserAgentFor(EffectiveCodexVersion(options))
            : options.UserAgent.Trim();

    /// <summary>
    /// Identity headers for chatgpt.com requests (everything except <c>Authorization</c> and
    /// <see cref="AccountIdHeader"/>, which need the stored credential).
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildHeaders(
        OpenAiCodexClientOptions? options,
        string? accountId,
        string? sessionId,
        bool stream)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = EffectiveUserAgent(options),
            ["Originator"] = Originator,
            ["Accept"] = stream ? "text/event-stream" : "application/json",
            ["Connection"] = "Keep-Alive",
        };

        if (!string.IsNullOrWhiteSpace(accountId))
            headers[AccountIdHeader] = accountId.Trim();
        if (!string.IsNullOrWhiteSpace(sessionId))
            headers[SessionIdHeader] = sessionId.Trim();

        return headers;
    }

    /// <summary>Authorize query (PKCE S256). <paramref name="state"/> and <paramref name="codeChallenge"/> are caller-supplied.</summary>
    public static string BuildAuthorizeUrl(string state, string codeChallenge)
    {
        var query = new (string Key, string Value)[]
        {
            ("response_type", "code"),
            ("client_id", ClientId),
            ("redirect_uri", RedirectUri),
            ("scope", AuthorizeScope),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("state", state),
            ("prompt", "login"),
            ("id_token_add_organizations", "true"),
            ("codex_cli_simplified_flow", "true"),
        };

        return AuthorizeUrl + "?" + string.Join("&", query.Select(p =>
            Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
    }
}
