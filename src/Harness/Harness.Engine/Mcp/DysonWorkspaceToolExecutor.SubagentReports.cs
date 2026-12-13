using System.Text.Json;

namespace DysonHarness;

public sealed partial class DysonWorkspaceToolExecutor
{
    private const string SubagentReportsUnavailable = "Subagent reports are not available in this session (no database).";

    /// <summary>Shared guard + repo + session checks; null ⇒ proceed with <paramref name="repo"/>.</summary>
    private DysonToolCallResult? SubagentReportPrecondition(
        DysonToolCall call,
        out IDysonMetaSubagentReportRepository repo)
    {
        repo = null!;
        if (!string.Equals(_session.Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase)
            || _session.Parent is not null)
        {
            return Error(call, $"{call.ToolName} is only available to the root Meta Agent.");
        }

        if (_session.Config.MetaSubagentReports is not { } found)
            return Error(call, SubagentReportsUnavailable);

        if (_session.PersistenceId == Guid.Empty)
            return Error(call, "Session is not persisted; no subagent reports.");

        repo = found;
        return null;
    }

    private async Task<DysonToolCallResult> ListSubagentReportsAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (SubagentReportPrecondition(call, out var repo) is { } rejected)
            return rejected;

        var listed = await repo.ListAsync(_session.PersistenceId, cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Error(call, listed.Error);

        var reports = listed.Value.Select(r => new { id = r.Id, title = r.Title }).ToArray();
        return Ok(call, JsonSerializer.Serialize(new { reports }));
    }

    private async Task<DysonToolCallResult> ReadSubagentReportAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (SubagentReportPrecondition(call, out var repo) is { } rejected)
            return rejected;

        var id = ParseSubagentReportId(call, out var invalid);
        if (invalid is not null)
            return invalid;

        var loaded = await repo.GetAsync(id, _session.PersistenceId, cancellationToken).ConfigureAwait(false);
        if (loaded.IsError)
            return Error(call, loaded.Error);

        // Full body, no 64KiB clip: the whole report is the point of reading it.
        return Ok(
            call,
            JsonSerializer.Serialize(new { report = loaded.Value.Report ?? "" }),
            applyContentLimit: false);
    }

    private async Task<DysonToolCallResult> DeleteSubagentReportAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (SubagentReportPrecondition(call, out var repo) is { } rejected)
            return rejected;

        var id = ParseSubagentReportId(call, out var invalid);
        if (invalid is not null)
            return invalid;

        var deleted = await repo.DeleteAsync(id, _session.PersistenceId, cancellationToken).ConfigureAwait(false);
        if (deleted.IsError)
            return Error(call, deleted.Error);

        _session.AppendLog($"DeleteSubagentReport #{id}");
        return Ok(call, JsonSerializer.Serialize(new { id, deleted = true }));
    }

    private long ParseSubagentReportId(DysonToolCall call, out DysonToolCallResult? invalid)
    {
        invalid = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var parsed = GetInt64(doc.RootElement, "id");
            if (parsed is { } id and > 0)
                return id;

            invalid = Error(call, DysonMetaAgentTools.ScratchFileIdMustBePositiveMessage);
        }
        catch (JsonException)
        {
            invalid = Error(call, $"{call.ToolName}: invalid JSON arguments.");
        }

        return 0;
    }
}
