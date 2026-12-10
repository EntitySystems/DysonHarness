// Live list shape = codex-rs ModelsResponse (openai/codex, codex-api/src/endpoint/models.rs).
// Not the OpenAI {"data":[{"id"}]} shape. See THIRD-PARTY-NOTICES.md.

using System.Text.Json;

namespace DysonHarness;

/// <summary>
/// One ChatGPT Codex chat model from the live catalog. <paramref name="ThinkingLevels"/> empty = no reasoning effort.
/// <paramref name="DefaultLevel"/> = the backend's <c>default_reasoning_level</c>.
/// </summary>
public sealed record OpenAiCodexModelInfo(
    string Id,
    string DisplayName,
    IReadOnlyList<string> ThinkingLevels,
    string? DefaultLevel = null);

/// <summary>Live <c>/models</c> parsing for the native ChatGPT Codex provider (no bundled table: the backend is the source).</summary>
public static class OpenAiCodexModelCatalog
{
    /// <summary>
    /// Parse <c>{"models":[{"slug","display_name","visibility","supported_reasoning_levels":[{"effort"}],
    /// "default_reasoning_level"}]}</c>. <c>visibility: none</c> entries are dropped; <c>hide</c> (legacy/internal, still
    /// callable by slug) is kept so slugs the user already enabled do not vanish.
    /// </summary>
    public static Result<IReadOnlyList<OpenAiCodexModelInfo>, string> ParseLiveModels(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Result<IReadOnlyList<OpenAiCodexModelInfo>, string>.AsError("Empty models response.");

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("models", out var data)
                || data.ValueKind != JsonValueKind.Array)
            {
                return Result<IReadOnlyList<OpenAiCodexModelInfo>, string>.AsError("Models response has no models array.");
            }

            var list = new List<OpenAiCodexModelInfo>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in data.EnumerateArray())
            {
                var id = Str(item, "slug")?.Trim();
                if (string.IsNullOrEmpty(id))
                    continue;

                var visibility = Str(item, "visibility") ?? "list";
                if (string.Equals(visibility, "none", StringComparison.OrdinalIgnoreCase) || !seen.Add(id))
                    continue;

                var name = Str(item, "display_name");
                list.Add(new OpenAiCodexModelInfo(
                    id,
                    string.IsNullOrWhiteSpace(name) ? id : name.Trim(),
                    Levels(item),
                    Str(item, "default_reasoning_level")));
            }

            return list.Count == 0
                ? Result<IReadOnlyList<OpenAiCodexModelInfo>, string>.AsError("Models response listed no models.")
                : Result<IReadOnlyList<OpenAiCodexModelInfo>, string>.AsValue(list);
        }
        catch (JsonException)
        {
            return Result<IReadOnlyList<OpenAiCodexModelInfo>, string>.AsError("Models response is not valid JSON.");
        }
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var el)
        && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    // "ultra" is a Codex client-side mode (rewritten to "max" on the wire and fans out to subagents), not a
    // Responses effort Dyson can send, so it is not offered.
    private static List<string> Levels(JsonElement model)
    {
        var levels = new List<string>();
        if (model.ValueKind == JsonValueKind.Object
            && model.TryGetProperty("supported_reasoning_levels", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var level in arr.EnumerateArray())
            {
                var effort = Str(level, "effort")?.Trim();
                if (!string.IsNullOrEmpty(effort)
                    && !string.Equals(effort, "ultra", StringComparison.OrdinalIgnoreCase)
                    && !levels.Contains(effort))
                {
                    levels.Add(effort);
                }
            }
        }

        return levels;
    }

    /// <summary>
    /// Default effort: the backend's <c>default_reasoning_level</c> when offered, else <c>medium</c>, else
    /// <c>high</c>, else the middle level, else none (omit).
    /// </summary>
    public static string? DefaultEffort(OpenAiCodexModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var levels = model.ThinkingLevels.Where(l => l != "none").ToList();
        if (levels.Count == 0)
            return null;
        if (model.DefaultLevel is { } preferred && levels.Contains(preferred))
            return preferred;
        if (levels.Contains("medium"))
            return "medium";
        if (levels.Contains("high"))
            return "high";
        return levels[levels.Count / 2];
    }

    public static ManagedSlugSpec ToSlugSpec(OpenAiCodexModelInfo model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return new ManagedSlugSpec(model.Id, model.DisplayName, DefaultEffort(model), model.ThinkingLevels);
    }
}
