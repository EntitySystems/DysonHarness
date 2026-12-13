using Microsoft.EntityFrameworkCore;

namespace DysonHarness;

public sealed class DysonMetaSubagentReportRepository(
    DysonDbAccessor accessor,
    IDysonSubjectContext subjectContext) : IDysonMetaSubagentReportRepository
{
    private const int MaxTitleChars = 200;

    private readonly DysonDbAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
    private readonly IDysonSubjectContext _subjectContext =
        subjectContext ?? throw new ArgumentNullException(nameof(subjectContext));

    public Task<Result<long, string>> AddAsync(
        Guid sessionId,
        string title,
        string report,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            return Task.FromResult(Result<long, string>.AsError("Session id is required."));
        if (report is null)
            return Task.FromResult(Result<long, string>.AsError("Report is required."));

        var trimmed = title?.Trim() ?? "";
        if (trimmed.Length == 0)
            trimmed = "(untitled)";
        else if (trimmed.Length > MaxTitleChars)
            trimmed = trimmed[..MaxTitleChars];

        var subjectId = _subjectContext.SubjectId;
        return _accessor.RunAsync(
            (db, ct) => AddCoreAsync(db, subjectId, sessionId, trimmed, report, ct),
            cancellationToken);
    }

    public Task<Result<IReadOnlyList<DysonMetaSubagentReport>, string>> ListAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            return Task.FromResult(Result<IReadOnlyList<DysonMetaSubagentReport>, string>.AsError(
                "Session id is required."));

        var subjectId = _subjectContext.SubjectId;
        return _accessor.RunAsync(
            (db, ct) => ListCoreAsync(db, subjectId, sessionId, ct),
            cancellationToken);
    }

    public Task<Result<DysonMetaSubagentReport, string>> GetAsync(
        long id,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var precondition = ValidateLookup(id, sessionId);
        if (precondition.IsError)
            return Task.FromResult(Result<DysonMetaSubagentReport, string>.AsError(precondition.Error));

        var subjectId = _subjectContext.SubjectId;
        return _accessor.RunAsync(
            (db, ct) => GetCoreAsync(db, subjectId, id, sessionId, ct),
            cancellationToken);
    }

    public Task<VoidResult<string>> DeleteAsync(
        long id,
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var precondition = ValidateLookup(id, sessionId);
        if (precondition.IsError)
            return Task.FromResult(precondition);

        var subjectId = _subjectContext.SubjectId;
        return _accessor.RunAsync(
            (db, ct) => DeleteCoreAsync(db, subjectId, id, sessionId, ct),
            cancellationToken);
    }

    private static async Task<Result<long, string>> AddCoreAsync(
        DysonDbContext db,
        string subjectId,
        Guid sessionId,
        string title,
        string report,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return Result<long, string>.AsError($"Session '{sessionId}' not found.");

            // Insert + trim in one transaction so a session never exceeds the cap, even on a crash in between.
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

            var entity = new DysonMetaSubagentReportEntity
            {
                SubjectId = subjectId,
                SessionId = sessionId,
                Title = title,
                Report = report,
                CreatedUtc = DateTime.UtcNow,
            };
            db.MetaSubagentReports.Add(entity);
            await DysonDbAccessor.SaveChangesAsync(db, cancellationToken).ConfigureAwait(false);

            // Ids are monotonic (Sqlite:Autoincrement): everything below the Nth newest id is surplus.
            var cutoff = await db.MetaSubagentReports
                .AsNoTracking()
                .Where(x => x.SessionId == sessionId)
                .OrderByDescending(x => x.Id)
                .Skip(IDysonMetaSubagentReportRepository.MaxReportsPerSession - 1)
                .Select(x => (long?)x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (cutoff is { } keepFrom)
            {
                await db.MetaSubagentReports
                    .Where(x => x.SessionId == sessionId && x.Id < keepFrom)
                    .ExecuteDeleteAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            return Result<long, string>.AsValue(entity.Id);
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return Result<long, string>.AsError($"Failed to add subagent report: {ex.Message}");
        }
    }

    private static async Task<Result<IReadOnlyList<DysonMetaSubagentReport>, string>> ListCoreAsync(
        DysonDbContext db,
        string subjectId,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return Result<IReadOnlyList<DysonMetaSubagentReport>, string>.AsError(
                    $"Session '{sessionId}' not found.");

            var rows = await db.MetaSubagentReports
                .AsNoTracking()
                .Where(x => x.SubjectId == subjectId && x.SessionId == sessionId)
                .OrderByDescending(x => x.Id)
                .Select(x => new DysonMetaSubagentReport
                {
                    Id = x.Id,
                    Title = x.Title,
                    Report = null,
                    CreatedUtc = x.CreatedUtc,
                })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Result<IReadOnlyList<DysonMetaSubagentReport>, string>.AsValue(rows);
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return Result<IReadOnlyList<DysonMetaSubagentReport>, string>.AsError(
                $"Failed to list subagent reports: {ex.Message}");
        }
    }

    private static async Task<Result<DysonMetaSubagentReport, string>> GetCoreAsync(
        DysonDbContext db,
        string subjectId,
        long id,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return Result<DysonMetaSubagentReport, string>.AsError($"Session '{sessionId}' not found.");

            var entity = await db.MetaSubagentReports
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.Id == id && x.SubjectId == subjectId && x.SessionId == sessionId,
                    cancellationToken)
                .ConfigureAwait(false);

            return entity is null
                ? Result<DysonMetaSubagentReport, string>.AsError($"Subagent report '{id}' not found.")
                : Result<DysonMetaSubagentReport, string>.AsValue(new DysonMetaSubagentReport
                {
                    Id = entity.Id,
                    Title = entity.Title,
                    Report = entity.Report,
                    CreatedUtc = entity.CreatedUtc,
                });
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return Result<DysonMetaSubagentReport, string>.AsError($"Failed to load subagent report: {ex.Message}");
        }
    }

    private static async Task<VoidResult<string>> DeleteCoreAsync(
        DysonDbContext db,
        string subjectId,
        long id,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return VoidResult<string>.AsError($"Session '{sessionId}' not found.");

            var deleted = await db.MetaSubagentReports
                .Where(x => x.Id == id && x.SubjectId == subjectId && x.SessionId == sessionId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);

            return deleted == 0
                ? VoidResult<string>.AsError($"Subagent report '{id}' not found.")
                : VoidResult<string>.Success;
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return VoidResult<string>.AsError($"Failed to delete subagent report: {ex.Message}");
        }
    }

    private static VoidResult<string> ValidateLookup(long id, Guid sessionId)
    {
        if (id <= 0)
            return VoidResult<string>.AsError("Subagent report id must be a positive integer.");
        if (sessionId == Guid.Empty)
            return VoidResult<string>.AsError("Session id is required.");
        return VoidResult<string>.Success;
    }

    private static async Task<bool> SessionOwnedAsync(
        DysonDbContext db,
        string subjectId,
        Guid sessionId,
        CancellationToken cancellationToken) =>
        await db.Sessions
            .AsNoTracking()
            .AnyAsync(s => s.Id == sessionId && s.SubjectId == subjectId, cancellationToken)
            .ConfigureAwait(false);
}
