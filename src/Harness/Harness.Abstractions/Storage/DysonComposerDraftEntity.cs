namespace DysonHarness;

/// <summary>
/// EF row for table <c>composer_drafts</c>: the prompt text typed into one session's composer but not yet sent.
/// One row per session (<see cref="SessionId"/> is the primary key). Text only; attachments are not persisted.
/// </summary>
public sealed class DysonComposerDraftEntity
{
    /// <summary>The session whose composer holds the draft. PK and FK; cascade-deleted with the session.</summary>
    public Guid SessionId { get; set; }

    /// <summary>Owning subject (<see cref="DysonSubjects.Local"/> or cloud subject id).</summary>
    public string SubjectId { get; set; } = "";

    /// <summary>The draft exactly as typed (untrimmed), at most <see cref="DysonComposerDraftLimits.MaxChars"/>.</summary>
    public string Text { get; set; } = "";

    /// <summary>UTC.</summary>
    public DateTime UpdatedUtc { get; set; }

    public DysonSessionEntity? Session { get; set; }
}

/// <summary>Shared limits for <see cref="DysonComposerDraftEntity"/>.</summary>
public static class DysonComposerDraftLimits
{
    /// <summary>Maximum draft length in <see cref="string.Length"/> units.</summary>
    public const int MaxChars = 65_536;
}
