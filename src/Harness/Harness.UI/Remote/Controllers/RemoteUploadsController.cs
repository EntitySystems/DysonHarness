using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Harness.UI.Remote.Controllers;

/// <summary>
/// Share to Dyson: <c>POST /api/remote/uploads?fileName=</c> streams one raw file into the device-bound staging area.
/// A following hub <c>SendPromptWithUploads</c> claims it. The per-endpoint size limit overrides the global 64 KB.
/// </summary>
[ApiController]
[Authorize(AuthenticationSchemes = DysonDeviceAuthHandler.SchemeName)]
[Route("api/remote/uploads")]
[EnableRateLimiting(DysonRemoteAccessHost.UploadPolicy)]
[RequestSizeLimit(DysonComposerUploads.MaxRawBytes)]
public sealed class RemoteUploadsController(DysonRemoteUploadStaging staging) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<RemoteUploadDto>> Post([FromQuery] string? fileName)
    {
        var caller = DysonDeviceAuthHandler.ReadCaller(User);
        if (caller.IsError)
            return Unauthorized();
        var deviceId = caller.Value.DeviceId;

        // Kestrel enforces [RequestSizeLimit] by throwing BadHttpRequestException (an IOException) from the body read;
        // staging reports any IOException as upload_failed, so the wrapper remembers it and we answer 413 instead of 500.
        var body = new LimitAwareStream(Request.Body);
        var staged = await staging.StageAsync(
            deviceId, fileName, body, Request.ContentLength, HttpContext.RequestAborted);
        if (staged.IsError && staged.Error == DysonRemoteUploadStaging.Failed && body.HitRequestLimit)
            return Problem(StatusCodes.Status413PayloadTooLarge, DysonRemoteUploadStaging.TooLarge, "The file is too large.");
        if (staged.IsSuccess)
        {
            var u = staged.Value;
            return StatusCode(StatusCodes.Status201Created, new RemoteUploadDto(u.Id, u.FileName, u.Size));
        }

        return staged.Error switch
        {
            DysonRemoteUploadStaging.BadName => Problem(StatusCodes.Status400BadRequest, staged.Error, "A file name is required."),
            DysonRemoteUploadStaging.Empty => Problem(StatusCodes.Status400BadRequest, staged.Error, "The file is empty."),
            DysonRemoteUploadStaging.TooLarge => Problem(StatusCodes.Status413PayloadTooLarge, staged.Error, "The file is too large."),
            DysonRemoteUploadStaging.TooMany => Problem(StatusCodes.Status429TooManyRequests, staged.Error, "Too many pending uploads."),
            _ => Problem(StatusCodes.Status500InternalServerError, "server_error", "Upload failed."),
        };
    }

    private ObjectResult Problem(int status, string title, string detail) =>
        Problem(statusCode: status, title: title, detail: detail);

    private sealed class LimitAwareStream(Stream inner) : Stream
    {
        public bool HitRequestLimit { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await inner.ReadAsync(buffer, cancellationToken);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                HitRequestLimit = true;
                throw;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
