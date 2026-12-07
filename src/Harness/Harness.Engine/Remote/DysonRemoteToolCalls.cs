using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>
/// Pure projection of a classic turn's tool calls for the remote hub (C27): the <see cref="ToolCallDto"/> list on
/// <see cref="TurnDto"/>, the interim texts, and the on-demand <see cref="ToolCallDetailDto"/>. Redaction happens
/// here, before any field is built.
/// </summary>
public static class DysonRemoteToolCalls
{
    public const int MaxRemoteToolCallsPerTurn = 300;
    public const int MaxSummaryLength = 120;
    public const int MaxPreviewLength = 160;
    public const int MaxInterimTextLength = 4000;
    public const int MaxDetailLength = 64 * 1024;

    // Fallback for arguments that do not parse (cut mid-string): the first "path" value, even when its closing quote is missing.
    private static readonly Regex PathProperty = new("\"path\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly HashSet<string> SecureDataTools = new(StringComparer.Ordinal)
    {
        "RequestSecureData",
        "ListSecureDataKeys",
        "WriteSecureDataToFile",
        "DeleteSecureData",
    };

    /// <summary>One call in engine order. <see cref="Tracked"/> is null while the engine has not tracked it yet (shown Queued).</summary>
    private sealed record Row(DysonToolCall Call, DysonTrackedToolCall? Tracked, int Round);

    /// <summary>
    /// The turn's calls (newest <see cref="MaxRemoteToolCallsPerTurn"/>) and interim texts; an empty list is null so it is omitted on the wire.
    /// </summary>
    public static (IReadOnlyList<ToolCallDto>? ToolCalls, IReadOnlyList<InterimTextDto>? InterimTexts) Project(DysonAgentTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);

        var rows = Rows(turn);
        var skip = Math.Max(0, rows.Count - MaxRemoteToolCallsPerTurn);
        var calls = rows.Skip(skip).Select(r => ToDto(r)).ToList();

        var interim = turn.ReasoningLog
            .Where(s => s.Kind == DysonReasoningSegmentKind.InterimText && !string.IsNullOrWhiteSpace(s.Text))
            .Select(s => new InterimTextDto(s.RoundIndex, Cut(s.Text, MaxInterimTextLength, ellipsis: true)))
            .ToList();

        return (calls.Count > 0 ? calls : null, interim.Count > 0 ? interim : null);
    }

    /// <summary>Full arguments and result of one call, each cut at <see cref="MaxDetailLength"/>. Null when the turn has no such call.</summary>
    public static ToolCallDetailDto? Detail(DysonAgentTurn turn, string callId)
    {
        ArgumentNullException.ThrowIfNull(turn);
        if (string.IsNullOrEmpty(callId))
            return null;

        var row = Rows(turn).FirstOrDefault(r => string.Equals(r.Call.CallId, callId, StringComparison.Ordinal));
        if (row is null)
            return null;

        var dto = ToDto(row);
        var redacted = dto.Redacted == true;
        var args = redacted ? "{}" : row.Call.ArgumentsJson ?? "{}";
        var argsCut = args.Length > MaxDetailLength;
        var content = redacted ? DysonWorkspaceToolExecutor.FileChangeRedactedText : row.Tracked?.Result?.Content;
        var resultCut = content is not null && content.Length > MaxDetailLength;

        return new ToolCallDetailDto(
            dto.CallId,
            dto.Name,
            dto.Stage,
            dto.Round,
            dto.Status,
            argsCut ? Cut(args, MaxDetailLength, ellipsis: false) : args,
            dto.Summary,
            dto.ResultPreview,
            dto.IsError,
            dto.StartedUtc,
            dto.CompletedUtc,
            dto.Redacted,
            ArgumentsTruncated: argsCut ? true : null,
            Result: resultCut ? Cut(content!, MaxDetailLength, ellipsis: false) : content,
            ResultTruncated: resultCut ? true : null,
            ArgumentsError: redacted ? null : row.Call.ArgumentsError);
    }

    /// <summary>
    /// True when args and result must not leave the desktop: a secure-data tool, or a <c>path</c> argument that
    /// <see cref="DysonFileChangeDiff.ShouldRedact"/> flags (<c>.env*</c>, <c>*.pem</c>, <c>*.key</c>, ...).
    /// </summary>
    public static bool IsRedacted(DysonToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (SecureDataTools.Contains(call.ToolName))
            return true;

        var path = DysonToolCallUi.GetString(call.ArgumentsJson, "path") ?? RawPath(call.ArgumentsJson);
        return !string.IsNullOrEmpty(path) && DysonFileChangeDiff.ShouldRedact(path);
    }

    private static string? RawPath(string? args)
    {
        if (string.IsNullOrEmpty(args))
            return null;

        try
        {
            var m = PathProperty.Match(args);
            return m.Success ? m.Groups[1].Value.Replace("\\\\", "\\", StringComparison.Ordinal) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            // ponytail: a pathological blob is treated as unsafe; upgrade path is a real tolerant JSON scanner.
            return ".env";
        }
    }

    private static ToolCallDto ToDto(Row row)
    {
        var call = row.Call;
        var tracked = row.Tracked;
        var status = tracked?.Status ?? DysonToolCallStatus.Queued;
        var result = tracked?.Result;
        var terminal = status is DysonToolCallStatus.Completed or DysonToolCallStatus.Failed;
        var redacted = IsRedacted(call);

        string? summary;
        string? preview = null;
        if (redacted)
        {
            summary = call.ToolName;
        }
        else
        {
            summary = DysonToolCallUi.GetCollapsedSummary(call.ToolName, call.ArgumentsJson, result?.Content, result is not null).Text;
            if (string.IsNullOrWhiteSpace(summary))
            {
                var args = call.ArgumentsJson ?? "";
                // Cap first: arguments can be megabytes.
                summary = args.Trim() is "" or "{}" ? null : DysonToolCallUi.Truncate(args.Length > 512 ? args[..512] : args, MaxSummaryLength);
            }
            else
            {
                summary = DysonToolCallUi.Truncate(summary, MaxSummaryLength);
            }

            if (terminal && result is not null)
            {
                var first = DysonToolCallUi.FirstLine(result.Content, MaxPreviewLength);
                preview = first.Length > 0 ? first : null;
            }
        }

        return new ToolCallDto(
            call.CallId,
            call.ToolName,
            call.Stage,
            row.Round,
            status.ToString(),
            summary,
            preview,
            result?.IsError == true && terminal ? true : null,
            tracked?.StartedUtc is { } started ? AsUtc(started) : null,
            terminal && result is not null ? result.CompletedAt.UtcDateTime : null,
            redacted ? true : null);
    }

    /// <summary>Rows in engine order. The round comes from <see cref="DysonAgentTurn.ToolRoundCallCounts"/>; calls past the recorded sum belong to the current round.</summary>
    private static List<Row> Rows(DysonAgentTurn turn)
    {
        var calls = Copy(turn.ToolCalls);
        var counts = Copy(turn.ToolRoundCallCounts);
        var tracked = new Dictionary<string, DysonTrackedToolCall>(StringComparer.Ordinal);
        foreach (var t in turn.SnapshotTrackedToolCalls())
            tracked.TryAdd(t.Call.CallId, t);

        var rows = new List<Row>(calls.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var round = 0;
        var end = counts.Length > 0 ? counts[0] : 0;
        for (var i = 0; i < calls.Length; i++)
        {
            while (round < counts.Length && i >= end)
            {
                round++;
                end += round < counts.Length ? counts[round] : 0;
            }

            var call = calls[i];
            // A concurrent List.Add can leave a null slot in the copy.
            if (call is null || string.IsNullOrEmpty(call.CallId) || !seen.Add(call.CallId))
                continue;

            rows.Add(new Row(call, tracked.GetValueOrDefault(call.CallId), round));
        }

        return rows;
    }

    // ponytail: the engine lists are plain Lists written by the scheduler thread; a torn copy is retried once, then dropped.
    // Upgrade path: lock them like DysonAgentTurn's tracked list.
    private static T[] Copy<T>(List<T> list)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                return list.ToArray();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
            {
            }
        }

        return [];
    }

    private static string Cut(string text, int max, bool ellipsis)
    {
        if (text.Length <= max)
            return text;

        var keep = ellipsis ? max - 1 : max;
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
            keep--;
        return ellipsis ? text[..keep] + "…" : text[..keep];
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
