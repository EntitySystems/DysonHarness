using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Harness.UI.Remote.Controllers;

/// <summary><c>GET /api/remote/info</c> (anonymous): lets a client verify identity and fingerprint before pairing.</summary>
[ApiController]
[AllowAnonymous]
[Route("api/remote/info")]
public sealed class RemoteInfoController(DysonRemoteServerInfo info) : ControllerBase
{
    [HttpGet]
    public DysonRemoteServerInfo Get() => info;
}
