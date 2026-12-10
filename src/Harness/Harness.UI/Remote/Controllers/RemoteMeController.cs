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
        var caller = DysonDeviceAuthHandler.ReadCaller(User);
        if (caller.IsError)
            return Unauthorized();
        var me = caller.Value;
        return new RemoteMe(me.DeviceId, me.Name, me.Platform, me.CreatedUtc);
    }

    [HttpDelete]
    public async Task<IActionResult> Delete(CancellationToken cancellationToken)
    {
        var caller = DysonDeviceAuthHandler.ReadCaller(User);
        if (caller.IsError)
            return Unauthorized();
        var revoked = await access.RevokeAsync(caller.Value.DeviceId, cancellationToken);
        if (revoked.IsSuccess)
            return NoContent();
        return revoked.Error == DysonRemoteErrors.NotFound
            ? Problem(statusCode: StatusCodes.Status404NotFound, title: DysonRemoteErrors.NotFound, detail: "Device not found.")
            : Problem(statusCode: StatusCodes.Status500InternalServerError, title: "server_error", detail: revoked.Error);
    }
}
