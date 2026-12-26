using System.Net;

namespace DysonHarness;

/// <summary>
/// HTTP gate under the MCP SDK's OAuth transport. The SDK makes its own requests (protected-resource metadata, authorization
/// server metadata, registration, token, the MCP endpoint itself); none of them may leave the https / SSRF rules, and a redirect
/// must never carry the configured headers (<c>X-Api-Key</c>) to another origin. So: every request URI passes
/// <see cref="DysonMcpOAuthService.UrlAllowed"/>, auto-redirect is off in the handler underneath, and 301/302/303/307/308
/// are followed here, same origin only (scheme + host + port), at most <see cref="MaxRedirects"/> hops. A cross-origin redirect
/// is returned as-is, so the SDK fails on it.
/// </summary>
internal sealed class DysonMcpOAuthGateHandler(HttpMessageHandler inner, bool endpointLoopback, bool ownsInner) : DelegatingHandler(inner)
{
    internal const int MaxRedirects = 3;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // A redirect re-sends the body, so it must be readable more than once.
        if (request.Content is not null)
            await request.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);

        var current = request;
        var method = request.Method;
        for (var hop = 0; ; hop++)
        {
            var uri = current.RequestUri;
            if (uri is null || !uri.IsAbsoluteUri || !DysonMcpOAuthService.UrlAllowed(uri, endpointLoopback))
                throw new HttpRequestException("Request refused: the address is not https or is not allowed.");

            var response = await base.SendAsync(current, cancellationToken).ConfigureAwait(false);
            if (hop >= MaxRedirects || !IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
                return response;

            var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
            if (!SameOrigin(uri, next))
                return response;

            var status = (int)response.StatusCode;
            response.Dispose();
            // Same method rules as HttpClient: 303 always, 301/302 for POST, become GET without a body.
            var toGet = (status == 303 && method != HttpMethod.Head) || (status is 301 or 302 && method == HttpMethod.Post);
            if (toGet)
                method = HttpMethod.Get;
            current = new HttpRequestMessage(method, next) { Version = request.Version, VersionPolicy = request.VersionPolicy };
            foreach (var header in request.Headers)
                current.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (!toGet && request.Content is { } content)
            {
                var copy = new ByteArrayContent(await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
                foreach (var header in content.Headers)
                    copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                current.Content = copy;
            }
        }
    }

    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    // A handler injected by a test is shared and never disposed here; the sockets handler this gate created is.
    protected override void Dispose(bool disposing) => base.Dispose(disposing && ownsInner);
}
