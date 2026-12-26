using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Harness.UI.Remote.Controllers;

/// <summary>Pairing endpoints (anonymous; the ticket is the secret). Rate limits live in <see cref="DysonRemoteAccessHost"/>.</summary>
[ApiController]
[AllowAnonymous]
[Route("api/remote/auth/requests")]
public sealed class RemoteAuthController(DysonRemoteAccessService access) : ControllerBase
{
    public sealed record CreatePairingRequest(string? DeviceName, string? Platform, string? AppVersion);

    [HttpPost]
    [EnableRateLimiting(DysonRemoteAccessHost.CreatePolicy)]
    public async Task<IActionResult> Create([FromBody] CreatePairingRequest body, CancellationToken cancellationToken)
    {
        var valid = DysonRemoteAccessService.ValidateRequest(body.DeviceName, body.Platform, body.AppVersion);
        if (valid.IsError)
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "invalid_request", detail: valid.Error);

        var remote = DysonRemoteAccessHost.RemoteIp(HttpContext);
        var created = await access.CreateRequestAsync(
            body.DeviceName, body.Platform, body.AppVersion, remote, cancellationToken);
        if (created.IsSuccess)
            return StatusCode(StatusCodes.Status201Created, created.Value);

        if (created.Error == DysonRemoteErrors.TooManyPending)
        {
            Response.Headers.RetryAfter = "30";
            return Problem(statusCode: StatusCodes.Status429TooManyRequests, title: DysonRemoteErrors.TooManyPending,
                detail: "Too many pairing requests are waiting for approval.");
        }

        // Storage failures: never echo internal messages to unauthenticated clients.
        return ServerError();
    }

    [HttpGet("{ticketId}")]
    [EnableRateLimiting(DysonRemoteAccessHost.PollPolicy)]
    public async Task<IActionResult> Poll(string ticketId, CancellationToken cancellationToken)
    {
        var poll = await access.PollAsync(ticketId, cancellationToken);
        if (poll.IsSuccess)
            return Ok(poll.Value);
        return poll.Error == DysonRemoteErrors.NotFound
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: DysonRemoteErrors.NotFound, detail: "Unknown ticket.")
            : ServerError();
    }

    [HttpDelete("{ticketId}")]
    public async Task<IActionResult> Cancel(string ticketId, CancellationToken cancellationToken)
    {
        var cancelled = await access.CancelAsync(ticketId, cancellationToken);
        if (cancelled.IsSuccess)
            return NoContent();
        return cancelled.Error == DysonRemoteErrors.NotFound
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: DysonRemoteErrors.NotFound, detail: "Unknown or finished ticket.")
            : ServerError();
    }

    private ObjectResult ServerError() =>
        Problem(statusCode: StatusCodes.Status500InternalServerError, title: "server_error", detail: "Internal error.");
}
