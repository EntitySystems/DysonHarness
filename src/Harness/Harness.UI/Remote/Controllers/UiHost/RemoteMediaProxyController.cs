using DysonHarness;
using Microsoft.AspNetCore.Mvc;

namespace Harness.UI.Remote.Controllers.UiHost;

/// <summary>
/// Loopback UI host only. <c>/__dyson/remote-media/{peerId}/{token}</c> streams a connected peer's media (C32) to the local browser
/// through <see cref="IDysonWorkDirectoryBrowser.OpenMediaAsync"/>, with Range and If-None-Match passed through. The browser never
/// sees the peer's address or bearer token: only the opaque media token, which is useless without this app's device token.
/// The peer is not trusted with the UI's origin: only image (not SVG), audio and video types are passed through, everything
/// else is an octet-stream download, and every response is <c>nosniff</c> plus a sandboxing CSP. The registry is absent in cloud mode (404).
/// </summary>
[ApiController]
public sealed class RemoteMediaProxyController(DysonMasterMachineRegistry? registry = null) : ControllerBase
{
    public const string RoutePrefix = "/__dyson/remote-media";

    /// <summary>The URL the UI puts in <c>src</c> for one media token of one peer.</summary>
    public static string UrlFor(Guid peerId, string mediaToken) =>
        $"{RoutePrefix}/{peerId:D}/{Uri.EscapeDataString(mediaToken)}";

    /// <summary>True for types a browser renders without running script: image/* (not SVG), audio/*, video/*.</summary>
    internal static bool IsInlineSafe(string? contentType)
    {
        var mime = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mime))
            return false;
        if (mime.StartsWith("image/", StringComparison.Ordinal))
            return !mime.Contains("svg", StringComparison.Ordinal);
        return mime.StartsWith("audio/", StringComparison.Ordinal) || mime.StartsWith("video/", StringComparison.Ordinal);
    }

    [HttpGet(RoutePrefix + "/{peerId:guid}/{token}")]
    public async Task<IActionResult> Get(Guid peerId, string token, CancellationToken cancellationToken)
    {
        if (registry is null)
            return NotFound();

        var machine = registry.Get(DysonMachineId.Remote(peerId));
        if (machine.IsError || !machine.Value.IsRemote || machine.Value.State != DysonMachineConnectionState.Connected)
            return NotFound();

        var opened = await machine.Value.Files.OpenMediaAsync(
            token, Request.Headers.Range.ToString(), Request.Headers.IfNoneMatch.ToString(), cancellationToken);
        if (opened.IsError)
        {
            if (opened.Error == "busy")
                Response.Headers.RetryAfter = "2";
            return StatusCode(opened.Error switch
            {
                "too_large" => StatusCodes.Status413PayloadTooLarge,
                "unprocessable" => StatusCodes.Status422UnprocessableEntity,
                "busy" => StatusCodes.Status503ServiceUnavailable,
                // not_found, unauthorized, unreachable: nothing about the peer is revealed.
                _ => StatusCodes.Status404NotFound,
            });
        }

        var media = opened.Value;
        Response.RegisterForDisposeAsync(media);
        Response.StatusCode = media.StatusCode;
        Response.Headers.CacheControl = "private, no-cache";
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        if (media.Etag is not null)
            Response.Headers.ETag = media.Etag;
        if (media.ContentRange is not null)
            Response.Headers.ContentRange = media.ContentRange;
        if (media.StatusCode is 304 or 416)
            return new EmptyResult();

        if (IsInlineSafe(media.ContentType))
        {
            Response.ContentType = media.ContentType;
        }
        else
        {
            Response.ContentType = "application/octet-stream";
            Response.Headers.ContentDisposition = "attachment";
        }

        if (media.ContentLength is { } length)
            Response.ContentLength = length;
        await media.Body.CopyToAsync(Response.Body, cancellationToken);
        return new EmptyResult();
    }
}
