using System.Text;
using System.Text.Json;

namespace DysonHarness;

/// <summary>
/// Code-generated tool-history compaction (no LLM). Triggers on turn count or unoptimized token size;
/// rewrites only older turns so prompt-cache prefixes stay stable.
/// </summary>
public sealed class DysonContextOptimizer
{
    public const int DefaultMaxTurnsBeforeOptimize = 10;
    public const int DefaultMaxUnoptimizedTokens = 10_000;
    public const int DefaultKeepRecentTurns = 2;

    private const int MaxParamValueChars = 64;
    private const int MaxResultSummaryChars = 120;

    // Posting tools return the DisplayInfo turnId that a user comment resolves against; keep it whole in compact lines.
    private const int MaxPostResultSummaryChars = 240;

    public int MaxTurnsBeforeOptimize { get; init; } = DefaultMaxTurnsBeforeOptimize;
    public int MaxUnoptimizedTokens { get; init; } = DefaultMaxUnoptimizedTokens;
    public int KeepRecentTurns { get; init; } = DefaultKeepRecentTurns;

    /// <summary>
    /// True when not-yet-optimized turns outside the keep window reach
    /// <see cref="MaxTurnsBeforeOptimize"/>, or that same eligible text exceeds
    /// <see cref="MaxUnoptimizedTokens"/>. A later prompt does not fire until another full batch
    /// is outside the window or the token cap is crossed.
    /// </summary>
    public bool ShouldOptimize(IReadOnlyList<DysonAgentTurn> turns, IDysonTokenCounter tokens)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(tokens);

        if (CountEligibleUnoptimized(turns) >= MaxTurnsBeforeOptimize)
            return true;

        var unoptimizedText = BuildUnoptimizedEligibleText(turns);
        if (unoptimizedText.Length == 0)
            return false;

        return tokens.CountTokens(unoptimizedText) > MaxUnoptimizedTokens;
    }

    /// <summary>
    /// Compacts eligible older turns' tool payloads into <see cref="DysonAgentTurn.CompactToolHistory"/>
    /// and marks them <see cref="DysonAgentTurn.ToolHistoryOptimized"/>. Already-optimized turns are left unchanged.
    /// </summary>
    public VoidResult<string> Optimize(IList<DysonAgentTurn> turns, IDysonTokenCounter tokens)
    {
        ArgumentNullException.ThrowIfNull(turns);
        ArgumentNullException.ThrowIfNull(tokens);

        var compactUntil = GetCompactUntilExclusive(turns.Count);
        for (var i = 0; i < compactUntil; i++)
        {
            var turn = turns[i];
            if (turn.IsExcludedFromContext || turn.ToolHistoryOptimized)
                continue;

            turn.CompactToolHistory = BuildCompactHistory(turn);
            turn.ToolHistoryOptimized = true;
        }

        return VoidResult<string>.Success;
    }

    /// <summary>
    /// Deterministic one-line compaction:
    /// <c>[compact] {ToolName} params: … || result: …</c> (no CallId by default).
    /// </summary>
    public static string FormatCompactToolLine(DysonToolCall call, DysonToolCallResult result)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(result);

        var paramSummary = FormatParams(call.ArgumentsJson);
        var resultSummary = FormatResultSummary(result, IsPostingTool(call.ToolName) ? MaxPostResultSummaryChars : MaxResultSummaryChars);
        return $"[compact] {call.ToolName} params: {paramSummary} || result: {resultSummary}";
    }

    /// <summary>
    /// True when <paramref name="text"/> is only compact-history-shaped lines
    /// (new <c>[compact]</c> or legacy <c>Called … with params:</c>), i.e. an echo of
    /// compacted tool history rather than a real assistant reply.
    /// </summary>
    public static bool IsOnlyCompactToolHistoryEcho(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return false;

        foreach (var line in lines)
        {
            if (!IsCompactToolHistoryLine(line))
                return false;
        }

        return true;
    }

    private static bool IsCompactToolHistoryLine(string line)
    {
        if (line.StartsWith("[compact] ", StringComparison.Ordinal))
            return true;

        // Legacy FormatCompactToolLine: "Called {name} with params: …"
        return line.StartsWith("Called ", StringComparison.Ordinal)
            && line.Contains(" with params:", StringComparison.Ordinal);
    }

    private int GetCompactUntilExclusive(int turnCount)
    {
        var keep = Math.Max(0, KeepRecentTurns);
        return Math.Max(0, turnCount - keep);
    }

    private int CountEligibleUnoptimized(IReadOnlyList<DysonAgentTurn> turns)
    {
        var compactUntil = GetCompactUntilExclusive(turns.Count);
        var count = 0;
        for (var i = 0; i < compactUntil; i++)
        {
            var turn = turns[i];
            if (turn.IsExcludedFromContext || turn.ToolHistoryOptimized)
                continue;

            count++;
        }

        return count;
    }

    private string BuildUnoptimizedEligibleText(IReadOnlyList<DysonAgentTurn> turns)
    {
        var compactUntil = GetCompactUntilExclusive(turns.Count);
        if (compactUntil == 0)
            return "";

        var sb = new StringBuilder();
        for (var i = 0; i < compactUntil; i++)
        {
            var turn = turns[i];
            if (turn.IsExcludedFromContext || turn.ToolHistoryOptimized)
                continue;

            foreach (var call in turn.ToolCalls)
            {
                sb.Append(call.ToolName);
                sb.Append(' ');
                sb.Append(call.ArgumentsJson);
                sb.AppendLine();
            }

            sb.Append(turn.FormatResponseLog());
        }

        return sb.ToString();
    }

    private static string BuildCompactHistory(DysonAgentTurn turn)
    {
        var callById = new Dictionary<string, DysonToolCall>(StringComparer.Ordinal);
        foreach (var call in turn.ToolCalls)
            callById[call.CallId] = call;

        var sb = new StringBuilder();
        foreach (var result in turn.ResponseLog)
        {
            if (!callById.TryGetValue(result.CallId, out var call))
            {
                call = new DysonToolCall
                {
                    CallId = result.CallId,
                    ToolName = result.ToolName,
                    Stage = result.Stage,
                    ArgumentsJson = "{}",
                };
            }

            if (sb.Length > 0)
                sb.AppendLine();
            sb.Append(FormatCompactToolLine(call, result));
        }

        return sb.ToString();
    }

    private static string FormatParams(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson) || argumentsJson == "{}")
            return "(none)";

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return Truncate(argumentsJson, MaxParamValueChars);

            var parts = new List<string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
                parts.Add($"{prop.Name}={SummarizeJsonValue(prop.Name, prop.Value)}");

            return parts.Count == 0 ? "(none)" : string.Join(", ", parts);
        }
        catch (JsonException)
        {
            return Truncate(argumentsJson, MaxParamValueChars);
        }
    }

    private static string SummarizeJsonValue(string key, JsonElement value)
    {
        var keyLower = key.ToLowerInvariant();
        var bulky =
            keyLower.Contains("content", StringComparison.Ordinal)
            || keyLower.Contains("body", StringComparison.Ordinal)
            || keyLower.Contains("text", StringComparison.Ordinal)
            || keyLower.Contains("data", StringComparison.Ordinal)
            || keyLower.Contains("source", StringComparison.Ordinal);

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
            {
                var s = value.GetString() ?? "";
                if (keyLower.Contains("path", StringComparison.Ordinal)
                    || keyLower.Contains("file", StringComparison.Ordinal))
                {
                    return Truncate(s, MaxParamValueChars);
                }

                if (bulky || s.Length > MaxParamValueChars)
                    return $"({s.Length} chars)";

                return s;
            }
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return value.ToString();
            case JsonValueKind.Array:
                return $"[len={value.GetArrayLength()}]";
            case JsonValueKind.Object:
            {
                var n = 0;
                foreach (var _ in value.EnumerateObject())
                    n++;
                return $"{{keys={n}}}";
            }
            default:
                return Truncate(value.ToString(), MaxParamValueChars);
        }
    }

    private static bool IsPostingTool(string? toolName) =>
        toolName is "PostConversationMessage" or "PostUserQuestion" or "RenderA2ui" or "ActualizeA2UISurface";

    private static string FormatResultSummary(DysonToolCallResult result, int maxChars = MaxResultSummaryChars)
    {
        var content = result.Content ?? "";
        if (result.IsError)
        {
            var err = FirstLine(content);
            return $"error: {Truncate(err, maxChars)} ({content.Length} chars)";
        }

        if (content.Length == 0)
        {
            return result.BinaryAttachment is { } att
                ? $"(attachment {att.FileName}, {att.MimeType})"
                : "(empty)";
        }

        var line = FirstLine(content);
        if (content.Length <= maxChars && line == content)
            return content;

        return $"{Truncate(line, maxChars)} ({content.Length} chars)";
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";

        var idx = text.IndexOfAny(['\r', '\n']);
        return idx < 0 ? text : text[..idx];
    }

    private static string Truncate(string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxChars)
            return value;

        if (maxChars <= 1)
            return "…";

        return string.Concat(value.AsSpan(0, maxChars - 1), "…");
    }
}
