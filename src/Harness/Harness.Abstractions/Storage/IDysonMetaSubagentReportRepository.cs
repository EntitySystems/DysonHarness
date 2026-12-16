namespace DysonHarness;

/// <summary>
/// Saved subagent reports of a root Meta Agent session (current subject only). Every lookup is scoped by
/// <c>sessionId</c>; never trust the id alone.
/// </summary>
public interface IDysonMetaSubagentReportRepository
{
    /// <summary>Newest reports kept per session; <see cref="AddAsync"/> trims older rows in the same transaction.</summary>
    const int MaxReportsPerSession = 50;

    /// <summary>Inserts a report, trims the session to the newest <see cref="MaxReportsPerSession"/>, returns the new id.</summary>
    Task<Result<long, string>> AddAsync(
        Guid sessionId,
        string title,
        string report,
        CancellationToken cancellationToken = default);

    /// <summary>Newest first (by id), bodies omitted (<see cref="DysonMetaSubagentReport.Report"/> null).</summary>
    Task<Result<IReadOnlyList<DysonMetaSubagentReport>, string>> ListAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Full row including body.</summary>
    Task<Result<DysonMetaSubagentReport, string>> GetAsync(
        long id,
        Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>Hard delete.</summary>
    Task<VoidResult<string>> DeleteAsync(
        long id,
        Guid sessionId,
        CancellationToken cancellationToken = default);
}
