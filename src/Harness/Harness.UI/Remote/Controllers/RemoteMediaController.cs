using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Harness.UI.Remote.Controllers;

/// <summary>
/// <c>GET /api/remote/media/{token}</c> (C32): the bytes behind a <c>GetWorkFile</c> media token. Audio / video stream from disk with
/// HTTP Range; images are recompressed on every request. Wrong device, unknown or expired token, a missing file and a path escape
/// are all 404 (no oracle). The logic is <see cref="DysonRemoteWorkFiles"/>; this only maps results to HTTP.
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = DysonDeviceAuthHandler.SchemeName)]
[Route("api/remote/media/{token}")]
public sealed class RemoteMediaController(DysonRemoteWorkFiles workFiles) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string token, CancellationToken cancellationToken)
    {
        var caller = DysonDeviceAuthHandler.ReadCaller(User);
        if (caller.IsError)
            return Unauthorized();

        var opened = await workFiles
            .OpenMediaAsync(token, caller.Value.DeviceId, Request.Headers.IfNoneMatch.ToString(), cancellationToken);
        if (opened.IsError)
        {
            if (opened.Error == DysonRemoteMediaError.Busy)
                Response.Headers.RetryAfter = "2";
            return StatusCode(opened.Error switch
            {
                DysonRemoteMediaError.TooLarge => StatusCodes.Status413PayloadTooLarge,
                DysonRemoteMediaError.Unprocessable => StatusCodes.Status422UnprocessableEntity,
                DysonRemoteMediaError.Busy => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status404NotFound,
            });
        }

        var media = opened.Value;
        var etag = new EntityTagHeaderValue("\"" + media.Etag + "\"");
        switch (media.Kind)
        {
            case DysonRemoteMediaKind.NotModified:
                Response.Headers.ETag = etag.ToString();
                Response.Headers.CacheControl = "private, no-cache";
                return StatusCode(StatusCodes.Status304NotModified);
            case DysonRemoteMediaKind.Image:
                Response.Headers.CacheControl = "private, no-cache";
                // Range is ignored: the 1080 px rendition is small, so the full 200 is always sent.
                return new FileContentResult(media.Bytes!, media.ContentType)
                {
                    EntityTag = etag,
                    LastModified = media.LastModified,
                };
            default:
                return PhysicalFile(media.Path!, media.ContentType, media.LastModified, etag, enableRangeProcessing: true);
        }
    }
}
