using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace DysonHarness;

/// <summary>Fixed values of the MCP OAuth client identity.</summary>
public static class DysonMcpOAuthDefaults
{
    /// <summary>
    /// Client ID Metadata Document (CIMD, draft-ietf-oauth-client-id-metadata-document). Served as application/json by
    /// GitHub Pages of <c>EntitySystems/dysonharness-oauth-client</c>; this repo holds no copy of the JSON.
    /// </summary>
    public const string ClientMetadataUrl = "https://entitysystems.github.io/dysonharness-oauth-client/client.json";

    public const string ClientUri = "https://entitysystems.github.io/dysonharness-oauth-client/";

    public const string ClientName = "Dyson Harness";

    public const string CallbackPath = "/callback";

    public static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);
}

/// <summary>Result of a connect without the user: a client, a needed sign-in, or an ordinary error.</summary>
internal sealed record DysonMcpSilentConnect(
    McpClient? Client,
    string? Error,
    bool NeedsAuthorization,
    bool NeedsClientId,
    DateTime? AuthorizedUntilUtc,
    bool HasCredential = false,
    string? AuthorizationServerHost = null);

/// <summary>What the pre-flight learned about a server's authorization server (own DTO: the SDK's is internal).</summary>
internal sealed record DysonMcpOAuthPreflight(
    bool AuthRequired,
    string? Issuer,
    bool Cimd,
    string? RegistrationEndpoint,
    string? RevocationEndpoint,
    bool S256);

/// <summary>
/// Browser OAuth for remote custom MCP servers. The SDK runs the protocol (discovery, PKCE, state, iss, resource, refresh);
/// this adds the callback, the encrypted token cache, the silent-vs-interactive split, client choice and revocation.
/// A browser opens only inside <see cref="AuthorizeAsync(Guid, string, CancellationToken)"/> (a user click). Every
/// public method is circuit-safe: its I/O runs behind one <see cref="Task.Run(Func{Task})"/>.
/// </summary>
public sealed class DysonMcpOAuthService
{
    public const string CloudUnavailableMessage = "MCP sign-in is not available in cloud mode yet";

    private readonly IDysonMcpOAuthCredentialRepository _repository;
    private readonly DysonPluginVariableProtector _protector;
    private readonly DysonMcpOAuthClientStore _clients;
    private readonly DysonHostingMode _mode;
    private readonly string _subjectId;
    private readonly ConcurrentDictionary<(Guid, string), Pending> _pending = new();

    public DysonMcpOAuthService(
        IDysonMcpOAuthCredentialRepository repository,
        DysonPluginVariableProtector protector,
        DysonHostingMode mode = DysonHostingMode.Local,
        string? subjectId = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _mode = mode;
        _subjectId = string.IsNullOrWhiteSpace(subjectId) ? DysonSubjects.Local : subjectId;
        _clients = new DysonMcpOAuthClientStore(repository, protector, _subjectId);
    }

    /// <summary>Test seam: opens the authorization URL. Production is the OS browser.</summary>
    internal Func<string, Task<VoidResult<string>>> OpenUrl { get; set; } = DysonOsLauncher.OpenUrlAsync;

    /// <summary>Test seam: HTTP handler for the SDK transport, the pre-flight and revocation (not disposed). Null = real sockets.</summary>
    internal Func<HttpMessageHandler?>? HttpHandler { get; set; }

    internal TimeSpan SignInTimeout { get; set; } = DysonMcpOAuthDefaults.SignInTimeout;

    public bool IsCloud => _mode == DysonHostingMode.Cloud;

    // ---- silent (every refresh / reconnect) ---------------------------------------------------------------------

    /// <summary>
    /// Connects without the user, straight through the SDK. The handler never opens anything, and the SDK never registers a
    /// client: it runs DCR before the handler only when it has no client id, so silent mode always supplies one
    /// (cached token's, <c>oauth.clientId</c>, the stored DCR client of the pinned issuer, else a sentinel the handler never uses).
    /// <c>NeedsAuthorization</c> is reported only when the SDK actually invoked the silent handler; only then does the
    /// pre-flight run, to tell "sign in" from "no client possible" and "no PKCE S256".
    /// OAuth needs an https MCP endpoint, or a loopback http one; the config loader turns OAuth off for other http urls.
    /// </summary>
    internal async Task<DysonMcpSilentConnect> ConnectSilentAsync(
        Guid workDirectoryId,
        DysonCustomMcpServerConfig config,
        string workRoot,
        Action? onLiveNeedsAuthorization,
        CancellationToken cancellationToken)
    {
        if (IsCloud)
        {
            // Cloud: no tokens, no SDK OAuth (it could register clients from the operator's host). A 401 is explained.
            var plain = await DysonCustomMcpClientFactory.ConnectAsync(config, workRoot, null, HttpHandler?.Invoke(), null, cancellationToken)
                .ConfigureAwait(false);
            if (plain.IsSuccess)
                return new DysonMcpSilentConnect(plain.Value, null, false, false, null);
            return new DysonMcpSilentConnect(
                null,
                plain.Error.Contains("401", StringComparison.Ordinal) || plain.Error.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase)
                    ? CloudUnavailableMessage
                    : plain.Error,
                false, false, null);
        }

        var oauth = config.OAuth!;
        var checkedEndpoint = CheckEndpoint(config.Url);
        if (checkedEndpoint.IsError)
            return new DysonMcpSilentConnect(null, checkedEndpoint.Error, false, false, null);
        var endpoint = checkedEndpoint.Value;
        var endpointLoopback = DysonCustomMcpConfigLoader.IsLoopbackEndpoint(endpoint);

        var cache = NewCache(workDirectoryId, config.ServerId, ResourceOf(endpoint));
        var stored = await cache.LoadAsync(cancellationToken).ConfigureAwait(false);
        var credential = stored.IsSuccess ? stored.Value : null;
        var hasCredential = credential is not null;

        // The SDK ignores a cached token's client id when options.ClientId is set, so the cached id is passed explicitly.
        var pinned = credential is null ? null : Normalize(credential.Tokens.AuthorizationServer ?? credential.AuthorizationServer);
        var clientId = credential?.Tokens.ClientId;
        var clientSecret = credential?.Tokens.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            clientSecret = null;
            clientId = oauth.ClientId;
        }

        if (string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrEmpty(pinned))
        {
            var known = await GetClientAsync(pinned, cancellationToken).ConfigureAwait(false);
            if (known is not null && !IsExpired(known))
            {
                clientId = known.ClientId;
                clientSecret = known.ClientSecret;
            }
        }

        // Any client id keeps the SDK from registering one; the silent handler below never lets a sign-in start.
        if (string.IsNullOrWhiteSpace(clientId))
        {
            clientId = SilentClientId;
            clientSecret = null;
        }

        var asHost = HostOf(pinned);
        var needsAuthorization = false;
        var live = false;
        var options = new ClientOAuthOptions
        {
            RedirectUri = new Uri("http://127.0.0.1" + DysonMcpOAuthDefaults.CallbackPath),
            ClientId = clientId,
            ClientSecret = clientSecret,
            TokenCache = cache,
            AuthServerSelector = servers => SelectIssuer(servers, pinned, endpointLoopback),
            AuthorizationCallbackHandler = (_, _) =>
            {
                needsAuthorization = true;
                if (live)
                    onLiveNeedsAuthorization?.Invoke();
                return Task.FromResult<AuthorizationResult?>(null);
            },
        };
        ApplyScopes(options, oauth);

        var connected = await DysonCustomMcpClientFactory
            .ConnectAsync(config, workRoot, options, NewGate(endpointLoopback), null, cancellationToken)
            .ConfigureAwait(false);
        live = true;
        if (connected.IsError)
        {
            if (!needsAuthorization)
                return new DysonMcpSilentConnect(null, SanitizeMessage(connected.Error), false, false, null, hasCredential, asHost);

            if (credential is null && string.IsNullOrWhiteSpace(oauth.ClientId))
            {
                // ponytail: only a cold server that asked for sign-in pays for this (up to 4 small requests per refresh while it
                // waits). Ceiling: one extra round trip per refresh. Upgrade path: an SDK hook that supplies a client per AS.
                // A pre-flight failure here is not an error: the server did ask for authorization.
                var pre = await PreflightAsync(config, cancellationToken).ConfigureAwait(false);
                if (pre.IsSuccess && pre.Value.AuthRequired)
                {
                    asHost = HostOf(pre.Value.Issuer);
                    if (!pre.Value.S256)
                        return new DysonMcpSilentConnect(null, NoS256Message, false, false, null, hasCredential, asHost);
                    if (!pre.Value.Cimd && pre.Value.RegistrationEndpoint is null)
                        return new DysonMcpSilentConnect(null, NoClientMessage(config.ServerId), true, true, null, hasCredential, asHost);
                }
            }

            return new DysonMcpSilentConnect(null, null, true, false, null, hasCredential, asHost);
        }

        var after = await cache.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new DysonMcpSilentConnect(
            connected.Value, null, false, false, after.IsSuccess ? after.Value?.ExpiresUtc : null, after.IsSuccess ? after.Value is not null : hasCredential, asHost);
    }

    internal const string SilentClientId = "dyson-silent-no-client";

    private const string NoS256Message = "The authorization server does not advertise PKCE S256, so sign-in is refused.";

    /// <summary>The SDK's issuer choice, pinned: only <paramref name="pinned"/> (null = first acceptable, silent cold connect only), https, else null (fail closed).</summary>
    private static Uri? SelectIssuer(IReadOnlyList<Uri> servers, string? pinned, bool endpointLoopback)
    {
        foreach (var server in servers)
        {
            // The pin is the issuer text as the PRM wrote it (OriginalString); a pin the SDK recorded may be its canonical form, so both match.
            if (UrlAllowed(server, endpointLoopback)
                && (pinned is null
                    || string.Equals(Normalize(server.OriginalString), pinned, StringComparison.Ordinal)
                    || string.Equals(Normalize(server.AbsoluteUri), pinned, StringComparison.Ordinal)))
                return server;
        }

        return null;
    }

    private static string Normalize(string? issuer) => (issuer ?? "").TrimEnd('/');

    /// <summary>Punycode host (<see cref="Uri.IdnHost"/>), so a look-alike Unicode host is shown as what it really is.</summary>
    internal static string? HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.IdnHost : null;

    /// <summary>DCR client of an issuer; the issuer is keyed with or without a trailing slash depending on who wrote it.</summary>
    private async Task<DysonMcpOAuthClientRegistration?> GetClientAsync(string issuer, CancellationToken cancellationToken)
    {
        var plain = Normalize(issuer);
        foreach (var key in new[] { plain, plain + "/" })
        {
            var found = await _clients.GetAsync(key, cancellationToken).ConfigureAwait(false);
            if (found.IsSuccess && found.Value is not null)
                return found.Value;
        }

        return null;
    }

    /// <summary>Url must pass the shared SSRF check and be an https MCP endpoint (or loopback http). Other http endpoints get no OAuth.</summary>
    private static Result<Uri, string> CheckEndpoint(string? url)
    {
        var valid = SearchHttp.ValidateUrlAllowingLocal(url ?? "");
        if (valid.IsError || !Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var endpoint))
            return Result<Uri, string>.AsError("MCP server url is invalid.");
        if (endpoint.Scheme != Uri.UriSchemeHttps && !DysonCustomMcpConfigLoader.IsLoopbackEndpoint(endpoint))
            return Result<Uri, string>.AsError("OAuth sign-in needs an https MCP url (or http on localhost).");
        return Result<Uri, string>.AsValue(endpoint);
    }

    // The SDK's own texts for a metadata document without PKCE S256 (its long text would be cut before the useful part).
    private const string SdkNoPkceMethods = "does not include 'code_challenge_methods_supported'";
    private const string SdkNoPkceS256 = "does not advertise required PKCE method 'S256'";

    // "... failed with status 400 (BadRequest). <body>" / "... failed with status 400: <body>": keep the status, drop what follows.
    private static readonly Regex FailedWithStatus = new(
        "failed with status\\s+\\d{3}(\\s*\\([A-Za-z]+\\))?", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Strips response bodies (cut at <c>Response body:</c> and after <c>failed with status N</c>, whatever the content type),
    /// bidi / control characters, and caps the length: SDK messages can carry the server's reply text.
    /// </summary>
    internal static string SanitizeMessage(string? message)
    {
        var text = (message ?? "").Trim();
        if (text.Contains(SdkNoPkceMethods, StringComparison.Ordinal) || text.Contains(SdkNoPkceS256, StringComparison.Ordinal))
            return NoS256Message;
        var body = text.IndexOf("Response body:", StringComparison.OrdinalIgnoreCase);
        if (body >= 0)
            text = text[..body];
        var status = FailedWithStatus.Match(text);
        if (status.Success)
            text = text[..(status.Index + status.Length)];
        var cut = text.IndexOfAny(['\r', '\n', '{', '<']);
        if (cut >= 0)
            text = text[..cut];
        text = string.Concat(text.Where(c => !char.IsControl(c)
            && CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)))
            .Trim().TrimEnd(' ', ':', '-');
        if (text.Length > 200)
            text = text[..200];
        return text.Length == 0 ? "Sign-in failed." : text;
    }

    // ---- interactive --------------------------------------------------------------------------------------------

    /// <summary>
    /// Signs in: opens the system browser, waits for the loopback redirect (or a pasted URL), lets the SDK finish the
    /// token exchange, then asks the host to reconnect. Does not touch the catalog, discovery or the mode.
    /// </summary>
    public Task<VoidResult<string>> AuthorizeAsync(Guid workDirectoryId, string serverId, CancellationToken cancellationToken = default) =>
        DysonCustomMcpHostRegistry.TryGet(workDirectoryId, out var host) && host is not null
            ? AuthorizeAsync(host, serverId, cancellationToken)
            : Task.FromResult(VoidResult<string>.AsError("Open the work directory first."));

    internal Task<VoidResult<string>> AuthorizeAsync(DysonCustomMcpHost host, string serverId, CancellationToken cancellationToken = default) =>
        Task.Run(() => AuthorizeCoreAsync(host, serverId, cancellationToken), CancellationToken.None);

    private async Task<VoidResult<string>> AuthorizeCoreAsync(DysonCustomMcpHost host, string serverId, CancellationToken cancellationToken)
    {
        if (IsCloud)
            return VoidResult<string>.AsError(CloudUnavailableMessage + ".");

        var loaded = DysonCustomMcpConfigLoader.LoadOne(host.WorkRoot, serverId);
        if (loaded.IsError)
            return VoidResult<string>.AsError(loaded.Error);
        var config = loaded.Value;
        if (config.OAuth is null || config.Transport == DysonCustomMcpTransportKind.Stdio)
            return VoidResult<string>.AsError($"MCP server '{serverId}' does not use OAuth sign-in.");
        var checkedEndpoint = CheckEndpoint(config.Url);
        if (checkedEndpoint.IsError)
            return VoidResult<string>.AsError(checkedEndpoint.Error);
        var endpoint = checkedEndpoint.Value;
        var endpointLoopback = DysonCustomMcpConfigLoader.IsLoopbackEndpoint(endpoint);

        var pending = new Pending(host.WorkDirectoryId, config.ServerId) { EndpointLoopback = endpointLoopback };
        if (!_pending.TryAdd((host.WorkDirectoryId, config.ServerId), pending))
            return VoidResult<string>.AsError($"A sign-in for '{config.ServerId}' is already in progress.");

        host.SetAuthUi(config.ServerId, new DysonMcpAuthUi(true, null, null, false));
        string? failure = null;
        var needsClientId = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pending.Cts.Token);
            var pre = await PreflightAsync(config, linked.Token).ConfigureAwait(false);
            if (pre.IsError)
            {
                failure = pre.Error;
                return VoidResult<string>.AsError(failure);
            }

            if (!pre.Value.AuthRequired)
            {
                failure = "This server did not ask for authorization.";
                return VoidResult<string>.AsError(failure);
            }

            if (!pre.Value.S256)
            {
                failure = NoS256Message;
                return VoidResult<string>.AsError(failure);
            }

            var pinnedIssuer = Normalize(pre.Value.Issuer);

            // The host the user saw may not be the one asked now (a changed PRM): never open a browser for a server they did not see.
            var newHost = HostOf(pre.Value.Issuer);
            var shownHost = host.GetStatuses().FirstOrDefault(s => string.Equals(s.ServerId, config.ServerId, StringComparison.Ordinal))?.AuthorizationServerHost;
            if (shownHost is not null && newHost is not null && !string.Equals(shownHost, newHost, StringComparison.OrdinalIgnoreCase))
            {
                host.SetAuthorizationServerHost(config.ServerId, newHost);
                failure = $"The sign-in server changed to {newHost}. Check it and click Sign in again.";
                return VoidResult<string>.AsError(failure);
            }

            // The old credential stays until the new tokens are stored (an upsert replaces the row): a failed or cancelled sign-in
            // loses nothing. The SDK still starts from an empty cache, or it would reuse the old token instead of signing in.
            var cache = NewCache(host.WorkDirectoryId, config.ServerId, ResourceOf(endpoint), startEmpty: true);

            for (var attempt = 0; attempt < 2; attempt++)
            {
                pending.RedirectUri = null; // a paste for the previous attempt's redirect must not be accepted
                pending.AuthorizationUri = null;
                var prepared = await PrepareAttemptAsync(config, pre.Value, linked.Token).ConfigureAwait(false);
                if (prepared.IsError)
                {
                    failure = prepared.Error;
                    needsClientId = prepared.Error.StartsWith(NoClientPrefix(config.ServerId), StringComparison.Ordinal);
                    return VoidResult<string>.AsError(failure);
                }

                var run = prepared.Value;
                pending.Callback = run.Callback;
                var options = new ClientOAuthOptions
                {
                    RedirectUri = new Uri(run.RedirectUri),
                    ClientId = run.ClientId,
                    ClientSecret = run.ClientSecret,
                    ClientMetadataDocumentUri = run.Cimd,
                    TokenCache = cache,
                    AuthServerSelector = servers => SelectIssuer(servers, pinnedIssuer, endpointLoopback),
                    AuthorizationCallbackHandler = (ctx, ct) => InteractiveHandlerAsync(host, pending, ctx, ct),
                };
                if (run.Registration is { } reg)
                {
                    options.DynamicClientRegistration = new DynamicClientRegistrationOptions
                    {
                        ClientName = DysonMcpOAuthDefaults.ClientName,
                        ClientUri = new Uri(DysonMcpOAuthDefaults.ClientUri),
                        ApplicationType = "native",
                        ResponseDelegate = (response, ct) => PersistRegistrationAsync(pre.Value, reg, response, ct),
                    };
                }

                ApplyScopes(options, config.OAuth);

                McpClient? client = null;
                string? error = null;
                try
                {
                    var connected = await DysonCustomMcpClientFactory
                        .ConnectAsync(config, host.WorkRoot, options, NewGate(endpointLoopback), SignInTimeout + TimeSpan.FromMinutes(1), linked.Token)
                        .ConfigureAwait(false);
                    if (connected.IsSuccess)
                        client = connected.Value;
                    else
                        error = connected.Error;
                }
                catch (OperationCanceledException)
                {
                    error = pending.Reason ?? CancelledText;
                }
                finally
                {
                    if (pending.Callback is { } cb)
                        await cb.DisposeAsync().ConfigureAwait(false);
                    pending.Callback = null;
                }

                if (client is not null)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    var endpoints = await cache.SetEndpointsAsync(
                        pre.Value.RevocationEndpoint, run.Registration is null || run.Port <= 0 ? null : run.Port, CancellationToken.None).ConfigureAwait(false);
                    if (cache.LastPersistError is not null || endpoints.IsError)
                    {
                        // The tokens would be lost at the next restart (or could not be revoked later): say so now, not then.
                        failure = "Signed in, but the credential could not be saved: " + SanitizeMessage(cache.LastPersistError ?? endpoints.Error);
                        return VoidResult<string>.AsError(failure);
                    }

                    host.SetAuthUi(config.ServerId, null, raise: false);
                    host.RequestRestart(config.ServerId);
                    return VoidResult<string>.Success;
                }

                var raw = error ?? "Sign-in failed."; // the AS's invalid_client lives in the body that SanitizeMessage cuts
                error = pending.Reason ?? SanitizeMessage(raw);
                if (attempt == 0 && run.UsedStoredDcrClient && pending.Reason is null && IsInvalidClient(raw))
                {
                    // The AS forgot our registered client: forget it too and register once more.
                    var forgotten = await DeleteClientAsync(pre.Value.Issuer ?? "", CancellationToken.None).ConfigureAwait(false);
                    if (forgotten.IsError)
                    {
                        failure = forgotten.Error;
                        return VoidResult<string>.AsError(failure);
                    }

                    continue;
                }

                failure = error;
                return VoidResult<string>.AsError(failure);
            }

            failure = "Sign-in failed.";
            return VoidResult<string>.AsError(failure);
        }
        catch (OperationCanceledException)
        {
            failure = pending.Reason ?? CancelledText;
            return VoidResult<string>.AsError(failure);
        }
        catch (Exception ex)
        {
            failure = $"Sign-in failed: {SanitizeMessage(ex.Message)}";
            return VoidResult<string>.AsError(failure);
        }
        finally
        {
            _pending.TryRemove((host.WorkDirectoryId, config.ServerId), out _);
            if (pending.Callback is { } leftover)
                await leftover.DisposeAsync().ConfigureAwait(false);
            pending.Cts.Dispose();
            if (failure == CancelledText)
                host.SetAuthUi(config.ServerId, null); // the user's own cancel is not an error to show
            else if (failure is not null)
                host.SetAuthUi(config.ServerId, new DysonMcpAuthUi(false, null, failure, needsClientId));
        }
    }

    private async Task<AuthorizationResult?> InteractiveHandlerAsync(
        DysonCustomMcpHost host,
        Pending pending,
        AuthorizationCallbackContext context,
        CancellationToken cancellationToken)
    {
        var uri = context.AuthorizationUri;
        // Only https goes to the browser (http loopback only when the MCP endpoint itself is loopback).
        if (!UrlAllowed(uri, pending.EndpointLoopback))
        {
            pending.Reason = "The authorization URL is not https; refusing to open it.";
            return null;
        }

        pending.RedirectUri = context.RedirectUri.ToString();
        pending.AuthorizationUri = uri.AbsoluteUri;
        // Only a redirect carrying this transaction's state may finish the wait (a stray or forged request gets a 400).
        if (pending.Callback is { } stateCallback)
            stateCallback.ExpectedState = DysonLoopbackOAuthCallback.GetQueryValue(uri.Query, "state");
        host.SetAuthUi(pending.ServerId, new DysonMcpAuthUi(true, uri.AbsoluteUri, null, false));
        // A failed launch is not fatal: the panel offers Open again / Copy link / paste-back.
        _ = await OpenUrl(uri.AbsoluteUri).ConfigureAwait(false);

        var callback = pending.Callback;
        if (callback is null)
            return null;
        var result = await callback.WaitAsync(SignInTimeout, cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
        {
            pending.Reason = result.Error switch
            {
                "cancelled" => CancelledText,
                "timed out" => "Sign-in timed out after 5 minutes.",
                var other => $"Sign-in was not completed ({Trim(other)}).",
            };
            return null;
        }

        // Verbatim: the SDK validates state and iss.
        return new AuthorizationResult { Code = result.Code, State = result.State, Iss = result.Iss };
    }

    /// <summary>Feeds a pasted redirect URL into the pending sign-in. Scheme, host and path must match; the port is ignored.</summary>
    public VoidResult<string> SubmitRedirectUrl(Guid workDirectoryId, string serverId, string url)
    {
        if (!_pending.TryGetValue((workDirectoryId, serverId), out var pending) || pending.Callback is null || pending.RedirectUri is null)
            return VoidResult<string>.AsError("No sign-in is waiting for a redirect.");
        if (pending.Callback.ExpectedState is null)
            return VoidResult<string>.AsError("The sign-in is not ready for a redirect yet.");
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var pasted)
            || !Uri.TryCreate(pending.RedirectUri, UriKind.Absolute, out var expected))
            return VoidResult<string>.AsError("That is not a redirect URL.");
        if (!string.Equals(pasted.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(pasted.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(pasted.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal))
            return VoidResult<string>.AsError("That URL is not this sign-in's redirect (check the address starts with " + expected.GetLeftPart(UriPartial.Path) + ").");

        var parsed = DysonLoopbackOAuthCallback.ParseQuery(pasted.Query);
        if (!string.Equals(parsed.State, pending.Callback.ExpectedState, StringComparison.Ordinal))
            return VoidResult<string>.AsError("That URL does not belong to this sign-in (state mismatch).");
        return pending.Callback.Complete(parsed)
            ? VoidResult<string>.Success
            : VoidResult<string>.AsError("The sign-in already finished.");
    }

    /// <summary>Cancels the pending sign-in of one server (no-op when none).</summary>
    public VoidResult<string> CancelAuthorize(Guid workDirectoryId, string serverId)
    {
        if (_pending.TryGetValue((workDirectoryId, serverId), out var pending))
        {
            pending.Reason ??= CancelledText;
            pending.Callback?.Cancel();
            try
            {
                pending.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }

        return VoidResult<string>.Success;
    }

    public bool IsAuthorizing(Guid workDirectoryId, string serverId) => _pending.ContainsKey((workDirectoryId, serverId));

    // ---- client choice -------------------------------------------------------------------------------------------

    private sealed record Attempt(
        string RedirectUri,
        int Port,
        DysonLoopbackOAuthCallback Callback,
        string? ClientId,
        string? ClientSecret,
        Uri? Cimd,
        DcrPlan? Registration,
        bool UsedStoredDcrClient);

    private sealed record DcrPlan(string RedirectUri);

    private async Task<Result<Attempt, string>> PrepareAttemptAsync(
        DysonCustomMcpServerConfig config,
        DysonMcpOAuthPreflight pre,
        CancellationToken cancellationToken)
    {
        var oauth = config.OAuth!;

        // An explicit pre-registered client id is always honoured.
        if (!string.IsNullOrWhiteSpace(oauth.ClientId))
        {
            var (cb, port) = BindCallback(oauth.CallbackPort);
            return Result<Attempt, string>.AsValue(new Attempt(RedirectFor(port), port, cb, oauth.ClientId, null, null, null, false));
        }

        if (pre.Cimd)
        {
            var (cb, port) = BindCallback(oauth.CallbackPort);
            return Result<Attempt, string>.AsValue(new Attempt(
                RedirectFor(port), port, cb, null, null, new Uri(oauth.ClientMetadataUrl ?? DysonMcpOAuthDefaults.ClientMetadataUrl), null, false));
        }

        if (pre.RegistrationEndpoint is not null)
        {
            var issuer = pre.Issuer ?? "";
            var stored = await GetClientAsync(issuer, cancellationToken).ConfigureAwait(false);
            if (stored is not null && IsExpired(stored))
            {
                var dropped = await DeleteClientAsync(issuer, cancellationToken).ConfigureAwait(false);
                if (dropped.IsError)
                    return Result<Attempt, string>.AsError(dropped.Error);
                stored = null;
            }

            if (stored is not null)
            {
                // A port-less redirect (paste-only registration) means "no stored port": Uri.Port would say 80.
                var storedPort = Uri.TryCreate(stored.RedirectUri, UriKind.Absolute, out var u) && !u.IsDefaultPort ? u.Port : 0;
                var (cb, port) = BindCallback(storedPort);
                if (port == storedPort && storedPort != 0)
                    return Result<Attempt, string>.AsValue(new Attempt(stored.RedirectUri, port, cb, stored.ClientId, stored.ClientSecret, null, null, true));

                // The registered port is busy: the registration is bound to it, so register again on a new port.
                await cb.DisposeAsync().ConfigureAwait(false);
                var dropped = await DeleteClientAsync(issuer, cancellationToken).ConfigureAwait(false);
                if (dropped.IsError)
                    return Result<Attempt, string>.AsError(dropped.Error);
            }

            var (fresh, freshPort) = BindCallback(oauth.CallbackPort);
            var redirect = RedirectFor(freshPort);
            return Result<Attempt, string>.AsValue(new Attempt(redirect, freshPort, fresh, null, null, null, new DcrPlan(redirect), false));
        }

        return Result<Attempt, string>.AsError(NoClientMessage(config.ServerId));
    }

    private static string RedirectFor(int port) =>
        port > 0 ? $"http://127.0.0.1:{port}{DysonMcpOAuthDefaults.CallbackPath}" : "http://127.0.0.1" + DysonMcpOAuthDefaults.CallbackPath;

    /// <summary>Binds 127.0.0.1:{port} (0 = ephemeral). When nothing binds, returns a paste-only callback and port 0.</summary>
    private static (DysonLoopbackOAuthCallback Callback, int Port) BindCallback(int port)
    {
        var cb = new DysonLoopbackOAuthCallback(port, DysonMcpOAuthDefaults.CallbackPath, "MCP") { RequireState = true };
        if (cb.Start().IsSuccess)
            return (cb, cb.BoundPort);

        // Paste-back only: same wait/complete channel, no listener.
        return (new DysonLoopbackOAuthCallback(
            () => Result<System.Net.Sockets.TcpListener, string>.AsError("no listener"),
            DysonMcpOAuthDefaults.CallbackPath, "MCP") { RequireState = true }, 0);
    }

    private async Task PersistRegistrationAsync(
        DysonMcpOAuthPreflight pre,
        DcrPlan plan,
        DynamicClientRegistrationResponse response,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(response.ClientId))
            return;
        DateTime? expires = response.ClientSecretExpiresAt is > 0 and var at
            ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime
            : null;
        // Accept the auth method the AS assigned (the SDK always asks for client_secret_post); the secret is stored encrypted.
        await _clients.UpsertAsync(
            new DysonMcpOAuthClientRegistration(
                pre.Issuer ?? "",
                response.ClientId,
                response.ClientSecret,
                pre.RegistrationEndpoint ?? "",
                plan.RedirectUri,
                response.TokenEndpointAuthMethod ?? "client_secret_post",
                expires),
            cancellationToken).ConfigureAwait(false);
    }

    // ---- pre-flight ----------------------------------------------------------------------------------------------

    private sealed class AsMetadata
    {
        [JsonPropertyName("issuer")] public string? Issuer { get; set; }
        [JsonPropertyName("registration_endpoint")] public string? RegistrationEndpoint { get; set; }
        [JsonPropertyName("revocation_endpoint")] public string? RevocationEndpoint { get; set; }
        [JsonPropertyName("code_challenge_methods_supported")] public List<string>? CodeChallengeMethods { get; set; }
        [JsonPropertyName("client_id_metadata_document_supported")] public bool ClientIdMetadataDocumentSupported { get; set; }
    }

    private sealed class PrmMetadata
    {
        [JsonPropertyName("authorization_servers")] public List<string>? AuthorizationServers { get; set; }
    }

    private static readonly Regex ResourceMetadataParam = new(
        "resource_metadata\\s*=\\s*\"([^\"]+)\"", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// One unauthenticated POST for the 401, then PRM and AS metadata as plain JSON, to pick the client before any
    /// browser opens. The SDK still performs and validates the real discovery during the flow.
    /// ponytail: duplicates about 40 lines of the SDK's discovery (its metadata type is internal). Ceiling: up to three
    /// small GETs per sign-in or cold refresh. Upgrade path: an SDK hook that supplies a client per authorization server.
    /// </summary>
    private async Task<Result<DysonMcpOAuthPreflight, string>> PreflightAsync(DysonCustomMcpServerConfig config, CancellationToken cancellationToken)
    {
        var checkedEndpoint = CheckEndpoint(config.Url);
        if (checkedEndpoint.IsError)
            return Result<DysonMcpOAuthPreflight, string>.AsError(checkedEndpoint.Error);
        var endpoint = checkedEndpoint.Value;
        var loopback = DysonCustomMcpConfigLoader.IsLoopbackEndpoint(endpoint);
        try
        {
            using var http = NewHttpClient();
            using var response = await SendProbeAsync(http, config, endpoint, loopback, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
            {
                return response.IsSuccessStatusCode
                    ? Result<DysonMcpOAuthPreflight, string>.AsValue(new DysonMcpOAuthPreflight(false, null, false, null, null, true))
                    : Result<DysonMcpOAuthPreflight, string>.AsError($"MCP server answered {(int)response.StatusCode}.");
            }

            string? metadataUrl = null;
            foreach (var challenge in response.Headers.WwwAuthenticate)
            {
                var match = ResourceMetadataParam.Match(challenge.ToString());
                if (match.Success)
                {
                    metadataUrl = match.Groups[1].Value;
                    break;
                }
            }

            var prmCandidates = new List<Uri>();
            if (metadataUrl is not null && Uri.TryCreate(metadataUrl, UriKind.Absolute, out var fromHeader))
                prmCandidates.Add(fromHeader);
            var origin = endpoint.GetLeftPart(UriPartial.Authority);
            var path = endpoint.AbsolutePath.TrimEnd('/');
            if (path.Length > 0)
                prmCandidates.Add(new Uri($"{origin}/.well-known/oauth-protected-resource{path}"));
            prmCandidates.Add(new Uri($"{origin}/.well-known/oauth-protected-resource"));

            PrmMetadata? prm = null;
            foreach (var candidate in prmCandidates)
            {
                prm = await GetJsonAsync<PrmMetadata>(http, candidate, loopback, cancellationToken).ConfigureAwait(false);
                if (prm is not null)
                    break;
            }

            var issuerText = prm?.AuthorizationServers is { Count: > 0 } servers ? servers[0] : origin;
            if (!Uri.TryCreate(issuerText, UriKind.Absolute, out var issuerUri) || !UrlAllowed(issuerUri, loopback))
                return Result<DysonMcpOAuthPreflight, string>.AsError("The authorization server address is not https.");

            var issuerOrigin = issuerUri.GetLeftPart(UriPartial.Authority);
            var issuerPath = issuerUri.AbsolutePath.TrimEnd('/');
            var asCandidates = new List<Uri>
            {
                new($"{issuerOrigin}/.well-known/oauth-authorization-server{issuerPath}"),
                new($"{issuerOrigin}/.well-known/openid-configuration{issuerPath}"),
                new($"{issuerOrigin}{issuerPath}/.well-known/openid-configuration"),
            };
            AsMetadata? meta = null;
            foreach (var candidate in asCandidates)
            {
                meta = await GetJsonAsync<AsMetadata>(http, candidate, loopback, cancellationToken).ConfigureAwait(false);
                if (meta is not null)
                    break;
            }

            if (meta is null)
                return Result<DysonMcpOAuthPreflight, string>.AsError("The authorization server metadata could not be fetched.");

            // The metadata must be about the issuer it was fetched for (RFC 8414 §3.3), or a hostile PRM could pin another one.
            if (!string.Equals(meta.Issuer, issuerText, StringComparison.Ordinal))
                return Result<DysonMcpOAuthPreflight, string>.AsError("The authorization server metadata names a different issuer; sign-in is refused.");

            var registration = ValidOrNull(meta.RegistrationEndpoint, loopback);
            var revocation = ValidOrNull(meta.RevocationEndpoint, loopback);
            return Result<DysonMcpOAuthPreflight, string>.AsValue(new DysonMcpOAuthPreflight(
                true,
                issuerText,
                meta.ClientIdMetadataDocumentSupported,
                registration,
                revocation,
                meta.CodeChallengeMethods?.Contains("S256", StringComparer.Ordinal) == true));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return Result<DysonMcpOAuthPreflight, string>.AsError($"Could not reach the MCP server: {ex.Message}");
        }
    }

    internal const string ProbeId = "dyson-preflight";

    /// <summary>
    /// The unauthenticated probe: the same first request the SDK sends (<c>initialize</c>, which every MCP server must accept),
    /// with the server's own headers (API keys decide whether it answers 401 at all). Redirects are followed by hand, same
    /// origin only and at most 3, so a <c>/mcp</c> to <c>/mcp/</c> redirect works but the probe never leaves the endpoint's origin.
    /// </summary>
    private static async Task<HttpResponseMessage> SendProbeAsync(
        HttpClient http, DysonCustomMcpServerConfig config, Uri endpoint, bool loopback, CancellationToken cancellationToken)
    {
        var target = endpoint;
        for (var hop = 0; ; hop++)
        {
            using var probe = new HttpRequestMessage(HttpMethod.Post, target)
            {
                Content = new StringContent(
                    "{\"jsonrpc\":\"2.0\",\"id\":\"" + ProbeId + "\",\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},"
                    + "\"clientInfo\":{\"name\":\"" + DysonMcpOAuthDefaults.ClientName + "\",\"version\":\"1\"}}}",
                    Encoding.UTF8, "application/json"),
            };
            probe.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            probe.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            foreach (var (name, value) in config.Headers)
                probe.Headers.TryAddWithoutValidation(name, value);

            var response = await http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 301 and <= 308 && hop < 3 && response.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(target, location);
                if (string.Equals(next.GetLeftPart(UriPartial.Authority), endpoint.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
                    && UrlAllowed(next, loopback))
                {
                    response.Dispose();
                    target = next;
                    continue;
                }
            }

            return response;
        }
    }

    private static string? ValidOrNull(string? url, bool endpointLoopback) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && UrlAllowed(u, endpointLoopback) ? u.AbsoluteUri : null;

    private static async Task<T?> GetJsonAsync<T>(HttpClient http, Uri url, bool endpointLoopback, CancellationToken cancellationToken)
        where T : class
    {
        if (!UrlAllowed(url, endpointLoopback))
            return null;
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        await response.Content.LoadIntoBufferAsync(256 * 1024, cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(text, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Metadata, authorization and revocation URLs: pass the shared SSRF check and be https. http to a loopback host is
    /// allowed only when the MCP endpoint itself is loopback (a local dev server and its own authorization server).
    /// </summary>
    internal static bool UrlAllowed(Uri uri, bool endpointLoopback) =>
        SearchHttp.ValidateUrlAllowingLocal(uri.AbsoluteUri).IsSuccess
        && (uri.Scheme == Uri.UriSchemeHttps
            || (endpointLoopback && uri.Scheme == Uri.UriSchemeHttp && DysonCustomMcpConfigLoader.IsLoopbackEndpoint(uri)));

    /// <summary>
    /// The SDK transport's handler for an OAuth connect: <see cref="DysonMcpOAuthGateHandler"/> over the sockets handler (no
    /// auto-redirect), or over the test handler, so tests prove the gate. The transport disposes the gate; the test handler is not disposed.
    /// </summary>
    private DysonMcpOAuthGateHandler NewGate(bool endpointLoopback)
    {
        var inner = HttpHandler?.Invoke();
        return new DysonMcpOAuthGateHandler(
            inner ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) },
            endpointLoopback,
            ownsInner: inner is null);
    }

    private HttpClient NewHttpClient()
    {
        var handler = HttpHandler?.Invoke();
        var http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) }, disposeHandler: true)
            : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(15);
        return http;
    }

    // ---- disconnect / delete / client id --------------------------------------------------------------------------

    /// <summary>
    /// Signs out: best-effort RFC 7009 revoke at the discovered <c>revocation_endpoint</c>, always deletes the local
    /// row, then reconnects the server. Value = a warning to show (revoke failed), or null.
    /// </summary>
    public Task<Result<string?, string>> DisconnectAsync(Guid workDirectoryId, string serverId, CancellationToken cancellationToken = default) =>
        Task.Run(() => DisconnectCoreAsync(workDirectoryId, serverId, cancellationToken), CancellationToken.None);

    private async Task<Result<string?, string>> DisconnectCoreAsync(Guid workDirectoryId, string serverId, CancellationToken cancellationToken)
    {
        var row = await _repository.GetAsync(_subjectId, workDirectoryId, serverId, cancellationToken).ConfigureAwait(false);
        if (row.IsError)
            return Result<string?, string>.AsError(row.Error);

        DysonCustomMcpHost? host = DysonCustomMcpHostRegistry.TryGet(workDirectoryId, out var found) ? found : null;
        string? warning = null;
        if (row.Value is { } entity)
        {
            // The live client goes first: while it runs, a refresh could store tokens again right after the delete.
            if (host is not null)
                await host.StopServerClientAsync(serverId).ConfigureAwait(false);

            var cache = NewCache(workDirectoryId, serverId, entity.ResourceUri);
            var loaded = await cache.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.IsSuccess && loaded.Value is { } credential)
                warning = await RevokeAsync(credential, entity.AuthorizationServer, entity.ResourceUri, cancellationToken).ConfigureAwait(false);
            else
                warning = SignedOutLocally;

            var deleted = await cache.DeleteAsync(cancellationToken).ConfigureAwait(false);
            if (deleted.IsError)
                return Result<string?, string>.AsError(deleted.Error);

            // The DCR client of that issuer goes with the last credential that used it (plan 546 §3.6).
            var issuer = Normalize(entity.AuthorizationServer);
            if (issuer.Length > 0)
            {
                var remaining = await _repository.CountByAuthorizationServerAsync(_subjectId, issuer, cancellationToken).ConfigureAwait(false);
                if (remaining.IsError)
                    return Result<string?, string>.AsError(remaining.Error);
                if (remaining.Value == 0)
                {
                    var dropped = await DeleteClientAsync(issuer, cancellationToken).ConfigureAwait(false);
                    if (dropped.IsError)
                        return Result<string?, string>.AsError(dropped.Error);
                }
            }
        }

        host?.RequestRestart(serverId);
        return Result<string?, string>.AsValue(warning);
    }

    internal const string SignedOutLocally = "Signed out locally; revoke the connection in the provider's account settings.";

    private async Task<string?> RevokeAsync(
        DysonMcpOAuthStoredCredential credential, string rowAuthorizationServer, string resourceUri, CancellationToken cancellationToken)
    {
        // Only an https endpoint (loopback http for a loopback MCP server) whose host is the host of the authorization server
        // the SDK recorded with the tokens, and that is the one on the row: a stored endpoint can never aim the tokens elsewhere.
        var resourceLoopback = Uri.TryCreate(resourceUri, UriKind.Absolute, out var resource) && DysonCustomMcpConfigLoader.IsLoopbackEndpoint(resource);
        if (!Uri.TryCreate(credential.RevocationEndpoint, UriKind.Absolute, out var endpoint) || !UrlAllowed(endpoint, resourceLoopback))
            return SignedOutLocally;
        var asHost = HostOf(credential.Tokens.AuthorizationServer);
        if (asHost is null
            || !string.Equals(asHost, HostOf(rowAuthorizationServer), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(asHost, endpoint.IdnHost, StringComparison.OrdinalIgnoreCase))
            return SignedOutLocally;

        try
        {
            using var http = NewHttpClient();
            var tokens = credential.Tokens;
            foreach (var (token, hint) in new[] { (tokens.RefreshToken, "refresh_token"), (tokens.AccessToken, "access_token") })
            {
                if (string.IsNullOrEmpty(token))
                    continue;
                var form = new Dictionary<string, string> { ["token"] = token, ["token_type_hint"] = hint };
                if (!string.IsNullOrEmpty(tokens.ClientId))
                    form["client_id"] = tokens.ClientId;
                if (!string.IsNullOrEmpty(tokens.ClientSecret))
                    form["client_secret"] = tokens.ClientSecret;
                using var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(form), cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return SignedOutLocally;
            }

            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            return SignedOutLocally;
        }
    }

    /// <summary>Delete-server path: signs out first (revoke + forget), then removes the config file.</summary>
    public Task<Result<string?, string>> DeleteServerAsync(Guid workDirectoryId, string workRoot, string serverId, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            var signedOut = await DisconnectCoreAsync(workDirectoryId, serverId, cancellationToken).ConfigureAwait(false);
            // A failed sign-out keeps the config: deleting it would orphan the stored credential. The user can retry.
            if (signedOut.IsError)
                return signedOut;
            var deleted = DysonCustomMcpConfigLoader.Delete(workRoot, serverId);
            return deleted.IsError ? Result<string?, string>.AsError(deleted.Error) : signedOut;
        }, CancellationToken.None);

    /// <summary>Saves <c>oauth.clientId</c> (the pre-registered client the UI collects when there is no CIMD and no DCR) and reconnects.</summary>
    public Task<VoidResult<string>> SetClientIdAsync(Guid workDirectoryId, string serverId, string? clientId, CancellationToken cancellationToken = default)
    {
        if (!DysonCustomMcpHostRegistry.TryGet(workDirectoryId, out var host) || host is null)
            return Task.FromResult(VoidResult<string>.AsError("Open the work directory first."));
        return SetClientIdAsync(host, serverId, clientId, cancellationToken);
    }

    internal async Task<VoidResult<string>> SetClientIdAsync(DysonCustomMcpHost host, string serverId, string? clientId, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(clientId) && clientId.Any(char.IsWhiteSpace))
            return VoidResult<string>.AsError("A client ID has no spaces.");
        var saved = await DysonCustomMcpConfigLoader.SetOAuthClientIdAsync(host.WorkRoot, serverId, clientId, cancellationToken).ConfigureAwait(false);
        if (saved.IsError)
            return saved;
        host.SetAuthUi(serverId, null, raise: false);
        return host.RequestRestart(serverId);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    internal const string CancelledText = "Sign-in cancelled.";

    /// <summary>Deletes the DCR client of an issuer under both keys (with and without the trailing slash). Empty issuer = nothing to do.</summary>
    private async Task<VoidResult<string>> DeleteClientAsync(string issuer, CancellationToken cancellationToken)
    {
        var plain = Normalize(issuer);
        if (plain.Length == 0)
            return VoidResult<string>.Success;
        foreach (var key in new[] { plain, plain + "/" })
        {
            var deleted = await _clients.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
            if (deleted.IsError)
                return deleted;
        }

        return VoidResult<string>.Success;
    }

    internal static string NoClientMessage(string serverId) =>
        $"{NoClientPrefix(serverId)} its authorization server supports neither client metadata documents nor dynamic registration. " +
        "Paste a pre-registered client ID, or use an API-key header if the server accepts one.";

    private static string NoClientPrefix(string serverId) => $"{serverId} can't sign in automatically:";

    private DysonMcpOAuthTokenCache NewCache(Guid workDirectoryId, string serverId, string resourceUri, bool startEmpty = false) =>
        new(_repository, _protector, _subjectId, workDirectoryId, serverId, resourceUri, startEmpty);

    private static string ResourceOf(Uri endpoint) => endpoint.AbsoluteUri;

    private static bool IsExpired(DysonMcpOAuthClientRegistration client) =>
        client.ClientSecretExpiresUtc is { } at && at <= DateTime.UtcNow;

    private static bool IsInvalidClient(string error) =>
        error.Contains("invalid_client", StringComparison.OrdinalIgnoreCase)
        || error.Contains("unauthorized_client", StringComparison.OrdinalIgnoreCase);

    private static string Trim(string? value) =>
        string.IsNullOrEmpty(value) ? "unknown" : value.Length > 60 ? value[..60] : value;

    private static void ApplyScopes(ClientOAuthOptions options, DysonMcpOAuthConfig oauth)
    {
        if (oauth.Scopes is not { Count: > 0 } wanted)
            return;
        // Trim the requested set to the user's list (PRM scopes_supported is the spec default).
        options.ScopeSelector = scopes =>
        {
            var kept = (scopes ?? []).Where(s => wanted.Contains(s, StringComparer.Ordinal)).ToList();
            return kept.Count > 0 ? kept : wanted.ToList();
        };
    }

    private sealed class Pending(Guid workDirectoryId, string serverId)
    {
        public Guid WorkDirectoryId { get; } = workDirectoryId;
        public string ServerId { get; } = serverId;
        public CancellationTokenSource Cts { get; } = new();
        public DysonLoopbackOAuthCallback? Callback { get; set; }
        public string? RedirectUri { get; set; }
        public string? AuthorizationUri { get; set; }
        public string? Reason { get; set; }
        public bool EndpointLoopback { get; init; }
    }
}
