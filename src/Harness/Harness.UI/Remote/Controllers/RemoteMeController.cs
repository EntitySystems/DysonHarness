using System.Globalization;
using DysonHarness;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Harness.UI.Remote.Controllers;

/// <summary>The calling device: <c>GET</c> its identity, <c>DELETE</c> to unpair (revoke its own token).</summary>
[ApiController]
[Authorize(AuthenticationSchemes = DysonDeviceAuthHandler.SchemeName)]
[Route("api/remote/me")]
public sealed class RemoteMeController(DysonRemoteAccessService access) : ControllerBase
{
    public sealed record RemoteMe(Guid DeviceId, string Name, string Platform, DateTime CreatedUtc);

    [HttpGet]
    public ActionResult<RemoteMe> Get()
    {
        if (!Guid.TryParse(User.FindFirst("deviceId")?.Value, out var deviceId))
            return Unauthorized();
        var created = DateTime.TryParse(
            User.FindFirst("createdUtc")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var c)
            ? c
            : default;
        return new RemoteMe(
            deviceId,
            User.FindFirst("name")?.Value ?? "",
            User.FindFirst("platform")?.Value ?? "",
            DateTime.SpecifyKind(created, DateTimeKind.Utc));
    }

    [HttpDelete]
    public async Task<IActionResult> Delete(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirst("deviceId")?.Value, out var deviceId))
            return Unauthorized();
        var revoked = await access.RevokeAsync(deviceId, cancellationToken);
        if (revoked.IsSuccess)
            return NoContent();
        return revoked.Error == DysonRemoteErrors.NotFound
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: DysonRemoteErrors.NotFound, detail: "Device not found.")
            : Problem(statusCode: StatusCodes.Status500InternalServerError, title: "server_error", detail: revoked.Error);
    }
}
