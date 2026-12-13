namespace DysonHarness;

/// <summary>
/// EF row for table <c>meta_subagent_reports</c>: one <c># Subagent report</c> block a root Meta Agent session
/// received. The newest <see cref="IDysonMetaSubagentReportRepository.MaxReportsPerSession"/> rows per session are kept.
/// </summary>
public sealed class DysonMetaSubagentReportEntity
{
    /// <summary>Auto-increment PK (never reused); the report <c>id</c> every tool uses. Also the ordering key.</summary>
    public long Id { get; set; }

    public string SubjectId { get; set; } = "";

    /// <summary>Root Meta Agent session that received the report.</summary>
    public Guid SessionId { get; set; }

    /// <summary>Required, at most 200 characters.</summary>
    public string Title { get; set; } = "";

    /// <summary>The full <c># Subagent report</c> block; no length limit.</summary>
    public string Report { get; set; } = "";

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; set; }

    public DysonSessionEntity? Session { get; set; }
}

/// <summary>Runtime / MCP mirror of a <c>meta_subagent_reports</c> row (non-EF).</summary>
public sealed class DysonMetaSubagentReport
{
    public long Id { get; init; }
    public required string Title { get; init; }

    /// <summary>Body. Loaded by <see cref="IDysonMetaSubagentReportRepository.GetAsync"/>; null from <see cref="IDysonMetaSubagentReportRepository.ListAsync"/>.</summary>
    public string? Report { get; init; }

    /// <summary>UTC.</summary>
    public DateTime CreatedUtc { get; init; }
}
