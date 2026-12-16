using Microsoft.EntityFrameworkCore;

namespace DysonHarness;

public sealed class DysonComposerDraftRepository(
    DysonDbAccessor accessor,
    IDysonSubjectContext subjectContext) : IDysonComposerDraftRepository
{
    private readonly DysonDbAccessor _accessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
    private readonly IDysonSubjectContext _subjectContext =
        subjectContext ?? throw new ArgumentNullException(nameof(subjectContext));

    public Task<Result<string, string>> GetAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            return Task.FromResult(Result<string, string>.AsError("Session id is required."));

        var subjectId = _subjectContext.SubjectId;
        return _accessor.RunAsync(
            (db, ct) => GetCoreAsync(db, subjectId, sessionId, ct),
            cancellationToken);
    }

    public Task<VoidResult<string>> SaveAsync(
        Guid sessionId,
        string? text,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            return Task.FromResult(VoidResult<string>.AsError("Session id is required."));
        if (text is { Length: > DysonComposerDraftLimits.MaxChars })
            return Task.FromResult(VoidResult<string>.AsError(
                $"Draft cannot exceed {DysonComposerDraftLimits.MaxChars} characters."));

        var subjectId = _subjectContext.SubjectId;
        return string.IsNullOrWhiteSpace(text)
            ? _accessor.RunAsync(
                (db, ct) => DeleteCoreAsync(db, subjectId, sessionId, ct),
                cancellationToken)
            : _accessor.RunAsync(
                (db, ct) => UpsertCoreAsync(db, subjectId, sessionId, text, ct),
                cancellationToken);
    }

    public Task<VoidResult<string>> ClearAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        if (sessionId == Guid.Empty)
            return Task.FromResult(VoidResult<string>.AsError("Session id is required."));

        var subjectId = _subjectContext.SubjectId;
        return _accessor.RunAsync(
            (db, ct) => DeleteCoreAsync(db, subjectId, sessionId, ct),
            cancellationToken);
    }

    private static async Task<Result<string, string>> GetCoreAsync(
        DysonDbContext db,
        string subjectId,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return Result<string, string>.AsError($"Session '{sessionId}' not found.");

            var text = await db.ComposerDrafts
                .AsNoTracking()
                .Where(x => x.SubjectId == subjectId && x.SessionId == sessionId)
                .Select(x => x.Text)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            return Result<string, string>.AsValue(text ?? "");
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return Result<string, string>.AsError($"Failed to read composer draft: {ex.Message}");
        }
    }

    private static async Task<VoidResult<string>> UpsertCoreAsync(
        DysonDbContext db,
        string subjectId,
        Guid sessionId,
        string text,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return VoidResult<string>.AsError($"Session '{sessionId}' not found.");

            var entity = await db.ComposerDrafts
                .FirstOrDefaultAsync(
                    x => x.SubjectId == subjectId && x.SessionId == sessionId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (entity is null)
            {
                entity = new DysonComposerDraftEntity { SessionId = sessionId, SubjectId = subjectId };
                db.ComposerDrafts.Add(entity);
            }

            entity.Text = text;
            entity.UpdatedUtc = DateTime.UtcNow;
            await DysonDbAccessor.SaveChangesAsync(db, cancellationToken).ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return VoidResult<string>.AsError($"Failed to save composer draft: {ex.Message}");
        }
    }

    private static async Task<VoidResult<string>> DeleteCoreAsync(
        DysonDbContext db,
        string subjectId,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await SessionOwnedAsync(db, subjectId, sessionId, cancellationToken).ConfigureAwait(false))
                return VoidResult<string>.AsError($"Session '{sessionId}' not found.");

            await db.ComposerDrafts
                .Where(x => x.SubjectId == subjectId && x.SessionId == sessionId)
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
        catch (Exception ex) when (!DysonDbAccessor.IsSqliteBusyOrLocked(ex))
        {
            return VoidResult<string>.AsError($"Failed to clear composer draft: {ex.Message}");
        }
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
