using Harness.UI.UiHost;
using Microsoft.AspNetCore.Mvc;

namespace Harness.UI.Remote.Controllers.UiHost;

/// <summary>
/// Loopback UI host only (mapped via <see cref="DysonControllerNamespaceFilter"/> for the exact
/// <c>Harness.UI.Remote.Controllers.UiHost</c> namespace; never mapped on the remote LAN app).
/// Serves <see cref="DysonFilePreviewStore"/> entries: in-memory bytes or on-disk files with Range support.
/// </summary>
[ApiController]
public sealed class FilePreviewController(DysonFilePreviewStore store) : ControllerBase
{
    [HttpGet(DysonFilePreviewStore.RoutePrefix + "/{id}")]
    public IActionResult Get(string id)
    {
        // ponytail: unguessable GUID tokens only; no subject binding — fine for local, tighten if cloud shares previews.
        if (!store.TryGet(id, out var entry))
            return NotFound();

        // On-disk entries were validated under the work root at open time; stream with ranges (seeking).
        if (entry.FilePath is { } filePath)
        {
            try
            {
                var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    64 * 1024,
                    useAsync: true);
                return File(stream, entry.ContentType, enableRangeProcessing: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return NotFound();
            }
        }

        return File(entry.Bytes, entry.ContentType, enableRangeProcessing: true);
    }
}
