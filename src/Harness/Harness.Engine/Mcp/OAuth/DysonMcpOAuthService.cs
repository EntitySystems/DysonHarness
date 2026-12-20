using System.Collections.Concurrent;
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
    DateTime? AuthorizedUntilUtc);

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
    /// Connects without the user. The handler never opens anything and never registers a client: a cold connect with no
    /// stored client first runs the pre-flight and answers <c>NeedsAuthorization</c> itself when only DCR would do.
    /// <c>NeedsAuthorization</c> is otherwise reported only when the SDK actually invoked the silent handler.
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
        if (!Uri.TryCreate(config.Url, UriKind.Absolute, out var endpoint))
            return new DysonMcpSilentConnect(null, "MCP server url is invalid.", false, false, null);

        var cache = NewCache(workDirectoryId, config.ServerId, ResourceOf(endpoint));
        var stored = await cache.LoadAsync(cancellationToken).ConfigureAwait(false);
        var credential = stored.IsSuccess ? stored.Value : null;

        string? clientId = null;
        string? clientSecret = null;
        Uri? cimd = null;
        if (credential is not null)
        {
            clientId = credential.Tokens.ClientId ?? oauth.ClientId;
            clientSecret = credential.Tokens.ClientSecret;
        }
        else if (!string.IsNullOrWhiteSpace(oauth.ClientId))
        {
            clientId = oauth.ClientId;
        }
        else
        {
            // ponytail: cold silent connects pre-flight (up to 3 small GETs per refresh while the server waits for sign-in).
            // Ceiling: one extra round trip per refresh. Upgrade path: an SDK hook that supplies a client per AS.
            var pre = await PreflightAsync(endpoint, cancellationToken).ConfigureAwait(false);
            if (pre.IsError)
                return new DysonMcpSilentConnect(null, pre.Error, false, false, null);
            if (pre.Value.AuthRequired)
            {
                if (!pre.Value.S256)
                    return new DysonMcpSilentConnect(null, "The authorization server does not advertise PKCE S256, so sign-in is refused.", false, false, null);

                if (pre.Value.Cimd)
                {
                    cimd = new Uri(oauth.ClientMetadataUrl ?? DysonMcpOAuthDefaults.ClientMetadataUrl);
                }
                else if (pre.Value.RegistrationEndpoint is not null)
                {
                    var client = await _clients.GetAsync(pre.Value.Issuer ?? "", cancellationToken).ConfigureAwait(false);
                    if (client.IsSuccess && client.Value is { } known && !IsExpired(known))
                    {
                        clientId = known.ClientId;
                        clientSecret = known.ClientSecret;
                    }
                    else
                    {
                        // First sign-in on a DCR server: registering is a click, not a refresh side effect.
                        return new DysonMcpSilentConnect(null, null, true, false, null);
                    }
                }
                else
                {
                    return new DysonMcpSilentConnect(null, NoClientMessage(config.ServerId), true, true, null);
                }
            }
        }

        var needsAuthorization = false;
        var live = false;
        var options = new ClientOAuthOptions
        {
            RedirectUri = new Uri("http://127.0.0.1" + DysonMcpOAuthDefaults.CallbackPath),
            ClientId = clientId,
            ClientSecret = clientSecret,
            ClientMetadataDocumentUri = cimd,
            TokenCache = cache,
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
            .ConnectAsync(config, workRoot, options, HttpHandler?.Invoke(), null, cancellationToken)
            .ConfigureAwait(false);
        live = true;
        if (connected.IsError)
            return new DysonMcpSilentConnect(null, needsAuthorization ? null : connected.Error, needsAuthorization, false, null);

        var after = await cache.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new DysonMcpSilentConnect(connected.Value, null, false, false, after.IsSuccess ? after.Value?.ExpiresUtc : null);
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
        if (!Uri.TryCreate(config.Url, UriKind.Absolute, out var endpoint))
            return VoidResult<string>.AsError("MCP server url is invalid.");

        var pending = new Pending(host.WorkDirectoryId, config.ServerId);
        if (!_pending.TryAdd((host.WorkDirectoryId, config.ServerId), pending))
            return VoidResult<string>.AsError($"A sign-in for '{config.ServerId}' is already in progress.");

        host.SetAuthUi(config.ServerId, new DysonMcpAuthUi(true, null, null, false));
        string? failure = null;
        var needsClientId = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pending.Cts.Token);
            var pre = await PreflightAsync(endpoint, linked.Token).ConfigureAwait(false);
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
                failure = "The authorization server does not advertise PKCE S256, so sign-in is refused.";
                return VoidResult<string>.AsError(failure);
            }

            var cache = NewCache(host.WorkDirectoryId, config.ServerId, ResourceOf(endpoint));
            // A fresh sign-in replaces any stale credential (its refresh token is what failed or is being replaced).
            var cleared = await cache.DeleteAsync(linked.Token).ConfigureAwait(false);
            if (cleared.IsError)
            {
                failure = cleared.Error;
                return VoidResult<string>.AsError(failure);
            }

            for (var attempt = 0; attempt < 2; attempt++)
            {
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
                        .ConnectAsync(config, host.WorkRoot, options, HttpHandler?.Invoke(), SignInTimeout + TimeSpan.FromMinutes(1), linked.Token)
                        .ConfigureAwait(false);
                    if (connected.IsSuccess)
                        client = connected.Value;
                    else
                        error = connected.Error;
                }
                catch (OperationCanceledException)
                {
                    error = pending.Reason ?? "Sign-in cancelled.";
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
                    await cache.SetEndpointsAsync(pre.Value.RevocationEndpoint, run.Registration is null ? null : run.Port, CancellationToken.None)
                        .ConfigureAwait(false);
                    host.SetAuthUi(config.ServerId, null, raise: false);
                    host.RequestRestart(config.ServerId);
                    return VoidResult<string>.Success;
                }

                error = pending.Reason ?? error ?? "Sign-in failed.";
                if (attempt == 0 && run.UsedStoredDcrClient && pending.Reason is null && IsInvalidClient(error))
                {
                    // The AS forgot our registered client: forget it too and register once more.
                    await _clients.DeleteAsync(pre.Value.Issuer ?? "", CancellationToken.None).ConfigureAwait(false);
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
            failure = pending.Reason ?? "Sign-in cancelled.";
            return VoidResult<string>.AsError(failure);
        }
        catch (Exception ex)
        {
            failure = $"Sign-in failed: {ex.Message}";
            return VoidResult<string>.AsError(failure);
        }
        finally
        {
            _pending.TryRemove((host.WorkDirectoryId, config.ServerId), out _);
            if (pending.Callback is { } leftover)
                await leftover.DisposeAsync().ConfigureAwait(false);
            pending.Cts.Dispose();
            if (failure is not null)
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
        // Only https goes to the browser (http loopback is allowed for local dev servers).
        if (!IsAllowedUrl(uri))
        {
            pending.Reason = "The authorization URL is not https; refusing to open it.";
            return null;
        }

        pending.RedirectUri = context.RedirectUri.ToString();
        pending.AuthorizationUri = uri.AbsoluteUri;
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
                "cancelled" => "Sign-in cancelled.",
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
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var pasted)
            || !Uri.TryCreate(pending.RedirectUri, UriKind.Absolute, out var expected))
            return VoidResult<string>.AsError("That is not a redirect URL.");
        if (!string.Equals(pasted.Scheme, expected.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(pasted.Host, expected.Host, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(pasted.AbsolutePath, expected.AbsolutePath, StringComparison.Ordinal))
            return VoidResult<string>.AsError("That URL is not this sign-in's redirect (check the address starts with " + expected.GetLeftPart(UriPartial.Path) + ").");

        var parsed = DysonLoopbackOAuthCallback.ParseQuery(pasted.Query);
        return pending.Callback.Complete(parsed)
            ? VoidResult<string>.Success
            : VoidResult<string>.AsError("The sign-in already finished.");
    }

    /// <summary>Cancels the pending sign-in of one server (no-op when none).</summary>
    public VoidResult<string> CancelAuthorize(Guid workDirectoryId, string serverId)
    {
        if (_pending.TryGetValue((workDirectoryId, serverId), out var pending))
        {
            pending.Reason ??= "Sign-in cancelled.";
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
            var known = await _clients.GetAsync(issuer, cancellationToken).ConfigureAwait(false);
            var stored = known.IsSuccess ? known.Value : null;
            if (stored is not null && IsExpired(stored))
            {
                await _clients.DeleteAsync(issuer, cancellationToken).ConfigureAwait(false);
                stored = null;
            }

            if (stored is not null)
            {
                var storedPort = Uri.TryCreate(stored.RedirectUri, UriKind.Absolute, out var u) ? u.Port : 0;
                var (cb, port) = BindCallback(storedPort);
                if (port == storedPort && storedPort != 0)
                    return Result<Attempt, string>.AsValue(new Attempt(stored.RedirectUri, port, cb, stored.ClientId, stored.ClientSecret, null, null, true));

                // The registered port is busy: the registration is bound to it, so register again on a new port.
                await cb.DisposeAsync().ConfigureAwait(false);
                await _clients.DeleteAsync(issuer, cancellationToken).ConfigureAwait(false);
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
        var cb = new DysonLoopbackOAuthCallback(port, DysonMcpOAuthDefaults.CallbackPath, "MCP");
        if (cb.Start().IsSuccess)
            return (cb, cb.BoundPort);

        // Paste-back only: same wait/complete channel, no listener.
        return (new DysonLoopbackOAuthCallback(
            () => Result<System.Net.Sockets.TcpListener, string>.AsError("no listener"),
            DysonMcpOAuthDefaults.CallbackPath, "MCP"), 0);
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
    private async Task<Result<DysonMcpOAuthPreflight, string>> PreflightAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        try
        {
            using var http = NewHttpClient();
            using var probe = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json"),
            };
            probe.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            probe.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            using var response = await http.SendAsync(probe, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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
                prm = await GetJsonAsync<PrmMetadata>(http, candidate, cancellationToken).ConfigureAwait(false);
                if (prm is not null)
                    break;
            }

            var issuerText = prm?.AuthorizationServers is { Count: > 0 } servers ? servers[0] : origin;
            if (!Uri.TryCreate(issuerText, UriKind.Absolute, out var issuerUri) || !IsAllowedUrl(issuerUri))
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
                meta = await GetJsonAsync<AsMetadata>(http, candidate, cancellationToken).ConfigureAwait(false);
                if (meta is not null)
                    break;
            }

            if (meta is null)
                return Result<DysonMcpOAuthPreflight, string>.AsError("The authorization server metadata could not be fetched.");

            var registration = ValidOrNull(meta.RegistrationEndpoint);
            var revocation = ValidOrNull(meta.RevocationEndpoint);
            return Result<DysonMcpOAuthPreflight, string>.AsValue(new DysonMcpOAuthPreflight(
                true,
                string.IsNullOrWhiteSpace(meta.Issuer) ? issuerText : meta.Issuer,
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

    private static string? ValidOrNull(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && IsAllowedUrl(u) ? u.AbsoluteUri : null;

    private static async Task<T?> GetJsonAsync<T>(HttpClient http, Uri url, CancellationToken cancellationToken)
        where T : class
    {
        if (!IsAllowedUrl(url))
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

    /// <summary>https, or http to a loopback host (local dev servers). Metadata and authorization URLs never go elsewhere.</summary>
    private static bool IsAllowedUrl(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        || (uri.Scheme == Uri.UriSchemeHttp && (uri.IsLoopback || uri.Host == "localhost"));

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

        string? warning = null;
        if (row.Value is { } entity)
        {
            var cache = NewCache(workDirectoryId, serverId, entity.ResourceUri);
            var loaded = await cache.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (loaded.IsSuccess && loaded.Value is { } credential)
                warning = await RevokeAsync(credential, cancellationToken).ConfigureAwait(false);
            else
                warning = SignedOutLocally;

            var deleted = await cache.DeleteAsync(cancellationToken).ConfigureAwait(false);
            if (deleted.IsError)
                return Result<string?, string>.AsError(deleted.Error);
        }

        if (DysonCustomMcpHostRegistry.TryGet(workDirectoryId, out var host) && host is not null)
            host.RequestRestart(serverId);
        return Result<string?, string>.AsValue(warning);
    }

    internal const string SignedOutLocally = "Signed out locally; revoke the connection in the provider's account settings.";

    private async Task<string?> RevokeAsync(DysonMcpOAuthStoredCredential credential, CancellationToken cancellationToken)
    {
        // Only the endpoint discovered for this server's authorization server, and only over https.
        if (!Uri.TryCreate(credential.RevocationEndpoint, UriKind.Absolute, out var endpoint) || !IsAllowedUrl(endpoint))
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
            var deleted = DysonCustomMcpConfigLoader.Delete(workRoot, serverId);
            if (deleted.IsError)
                return Result<string?, string>.AsError(deleted.Error);
            return signedOut.IsError ? Result<string?, string>.AsValue(null) : signedOut;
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

    internal static string NoClientMessage(string serverId) =>
        $"{NoClientPrefix(serverId)} its authorization server supports neither client metadata documents nor dynamic registration. " +
        "Paste a pre-registered client ID, or use an API-key header if the server accepts one.";

    private static string NoClientPrefix(string serverId) => $"{serverId} can't sign in automatically:";

    private DysonMcpOAuthTokenCache NewCache(Guid workDirectoryId, string serverId, string resourceUri) =>
        new(_repository, _protector, _subjectId, workDirectoryId, serverId, resourceUri);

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
    }
}
