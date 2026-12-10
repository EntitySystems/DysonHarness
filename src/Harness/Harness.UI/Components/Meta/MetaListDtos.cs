using DysonHarness;

namespace Harness.UI.Components.Meta;

/// <summary>
/// Repository rows → the hub DTO shapes <see cref="MetaPlanList"/> / <see cref="MetaScratchList"/> bind to,
/// so the local page (repositories) and a remote page (hub DTOs) feed the same components.
/// Same field mapping as <c>DysonRemoteSessionFacade.ToPlanDto</c>.
/// </summary>
internal static class MetaListDtos
{
    public static PlanDto ToDto(DysonPlan p) => new(
        p.Id,
        p.Title,
        p.Status.ToString(),
        AsUtc(p.UpdatedUtc),
        p.ArchivedUtc is { } archived ? AsUtc(archived) : null,
        p.BuildAgentId);

    public static ScratchFileSummaryDto ToDto(DysonMetaScratchFile f) =>
        new(f.Id, f.Title, AsUtc(f.UpdatedUtc), f.ContentLength);

    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
