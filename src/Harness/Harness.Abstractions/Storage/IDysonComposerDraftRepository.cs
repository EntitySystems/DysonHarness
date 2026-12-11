namespace DysonHarness;

/// <summary>
/// Composer drafts (text typed but not sent), one per session, current subject only. A session that does not
/// belong to the current subject is an error.
/// </summary>
public interface IDysonComposerDraftRepository
{
    /// <summary>The stored draft, or <c>""</c> when the session has none.</summary>
    Task<Result<string, string>> GetAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Insert or overwrite the draft. The text is stored exactly as given (untrimmed). Null or whitespace-only
    /// text deletes the row. Text longer than <see cref="DysonComposerDraftLimits.MaxChars"/> is an error and
    /// nothing is written.
    /// </summary>
    Task<VoidResult<string>> SaveAsync(
        Guid sessionId,
        string? text,
        CancellationToken cancellationToken = default);

    /// <summary>Hard delete. A missing row is success.</summary>
    Task<VoidResult<string>> ClearAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default);
}
