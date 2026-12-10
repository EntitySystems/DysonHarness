using DysonHarness;
using Harness.UI.Remote.Controllers.UiHost;

namespace Harness.UI.Components.Meta.A2ui;

/// <summary>
/// Cascaded by the remote Meta page (name <see cref="CascadeName"/>): media components read the pushed <c>@media</c> tokens
/// through the loopback proxy instead of the local work directory, and PipelineRun asks the PC for its card (C36).
/// Null everywhere else, so local surfaces are unchanged.
/// </summary>
public sealed class A2uiRemoteContext(
    Guid peerId,
    IReadOnlyDictionary<Guid, DysonRemoteSurfaceMedia> media,
    Func<Guid, string, Task<Result<PipelineCardDto, string>>> pipelineCard)
{
    public const string CascadeName = "DysonRemoteA2ui";

    /// <summary>Proxy URL of one media entry, else the PC's error text (or a generic note when the PC sent nothing).</summary>
    public (string? Url, string? Error) Media(Guid turnId, string? componentId, string? path = null)
    {
        if (componentId is null || !media.TryGetValue(turnId, out var surface))
            return (null, "Not available from the remote PC");
        var key = DysonRemoteSurfaceMedia.Key(componentId, path);
        if (surface.Media.TryGetValue(key, out var item))
            return (RemoteMediaProxyController.UrlFor(peerId, item.Token), null);
        return (null, surface.Errors.GetValueOrDefault(key) ?? "Not available from the remote PC");
    }

    public Task<Result<PipelineCardDto, string>> GetPipelineCardAsync(Guid turnId, string componentId) => pipelineCard(turnId, componentId);
}
