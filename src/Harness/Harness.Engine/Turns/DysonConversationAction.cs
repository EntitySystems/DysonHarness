using System.Text.Json;
using System.Text.Json.Serialization;

namespace DysonHarness;

/// <summary>
/// One meta-chat button. <see cref="FuncKey"/> is a lookup key, not source.
/// JSON name is <c>func</c>.
/// </summary>
public sealed record DysonConversationAction(
    string Name,
    [property: JsonPropertyName("func")] string FuncKey);

/// <summary>What a reserved <c>func</c> key asks the host to open.</summary>
public enum DysonBuiltInConversationKind
{
    OpenPlan,
    OpenScratch,
    OpenFile,
    OpenUrl,
    OpenFolder,
}

/// <summary>
/// One built-in intent. <see cref="PlanId"/> is set for <see cref="DysonBuiltInConversationKind.OpenPlan"/>;
/// PlanId carries the scratch file id for <see cref="DysonBuiltInConversationKind.OpenScratch"/>.
/// <see cref="PathOrUrl"/> is the work-relative path or the http(s) URL for OpenFile / OpenUrl; for
/// OpenFolder it is the work-relative folder ("" = the work root).
/// </summary>
public sealed record DysonBuiltInConversationIntent(
    DysonBuiltInConversationKind Kind,
    long PlanId,
    string? PathOrUrl);

/// <summary>
/// Parses <c>open_plan:</c>, <c>open_scratch:</c>, <c>open_file:</c>, <c>open_folder:</c>, and <c>open_url:</c> before the session delegate map.
/// Prefixes are ordinal and case-sensitive.
/// </summary>
public static class DysonBuiltInConversationActions
{
    private const string OpenPlanPrefix = "open_plan:";
    public const string OpenScratchPrefix = "open_scratch:";
    public const string OpenFilePrefix = "open_file:";
    public const string OpenFolderPrefix = "open_folder:";
    private const string OpenUrlPrefix = "open_url:";

    /// <summary>True when the trimmed key starts with a built-in prefix.</summary>
    public static bool IsReservedPrefix(string? key)
    {
        var trimmed = key?.Trim() ?? "";
        return trimmed.StartsWith(OpenPlanPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(OpenScratchPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(OpenFilePrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(OpenFolderPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(OpenUrlPrefix, StringComparison.Ordinal);
    }

    /// <summary>
    /// Pure lexical classification (no file system), the one rule set <see cref="TryResolveAsync"/> also uses.
    /// Null when <paramref name="key"/> is not reserved; otherwise the kind and whether the payload is legal.
    /// </summary>
    public static (DysonBuiltInConversationKind Kind, bool Legal)? Classify(string? key)
    {
        if (!TrySplit(key?.Trim() ?? "", out var kind, out var payload))
            return null;

        return (kind, LexicalError(kind, payload) is null);
    }

    /// <summary>
    /// Where a message action runs for remote clients: <c>phone</c> for a legal built-in the phone opens natively, else <c>pc</c>
    /// (illegal payload, registered custom func, any future kind until it is added here).
    /// </summary>
    public static string RunsOn(string? key) =>
        Classify(key) is { Legal: true } c
            ? c.Kind switch
            {
                DysonBuiltInConversationKind.OpenPlan
                    or DysonBuiltInConversationKind.OpenScratch
                    or DysonBuiltInConversationKind.OpenFile
                    or DysonBuiltInConversationKind.OpenFolder
                    or DysonBuiltInConversationKind.OpenUrl => "phone",
                _ => "pc",
            }
            : "pc";

    private static bool TrySplit(string trimmed, out DysonBuiltInConversationKind kind, out string payload)
    {
        (string Prefix, DysonBuiltInConversationKind Kind)[] prefixes =
        [
            (OpenPlanPrefix, DysonBuiltInConversationKind.OpenPlan),
            (OpenScratchPrefix, DysonBuiltInConversationKind.OpenScratch),
            (OpenFilePrefix, DysonBuiltInConversationKind.OpenFile),
            (OpenFolderPrefix, DysonBuiltInConversationKind.OpenFolder),
            (OpenUrlPrefix, DysonBuiltInConversationKind.OpenUrl),
        ];
        foreach (var (prefix, k) in prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                kind = k;
                payload = trimmed[prefix.Length..].Trim();
                return true;
            }
        }

        kind = default;
        payload = "";
        return false;
    }

    private static string? LexicalError(DysonBuiltInConversationKind kind, string payload)
    {
        switch (kind)
        {
            case DysonBuiltInConversationKind.OpenPlan:
                return IsPositiveId(payload) ? null : DysonMetaAgentTools.PlanIdMustBePositiveMessage;
            case DysonBuiltInConversationKind.OpenScratch:
                return IsPositiveId(payload) ? null : "open_scratch: scratch file id must be a positive integer";
            case DysonBuiltInConversationKind.OpenFile:
            case DysonBuiltInConversationKind.OpenFolder:
                var folder = kind == DysonBuiltInConversationKind.OpenFolder;
                if (payload.Length == 0)
                    return folder ? "Folder path is required." : "File path is required.";
                if (EscapesWorkDirectory(payload))
                    return $"Path escapes work directory: {payload}";
                // A file key naming the work root itself (".") has no file.
                return !folder && payload.Split(['/', '\\']).All(s => s.Length == 0 || s == ".") ? "File path is required." : null;
            default:
                if (string.IsNullOrWhiteSpace(payload))
                    return "URL is empty.";
                return Uri.TryCreate(payload, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                    ? null
                    : "Only http/https URLs are allowed.";
        }
    }

    private static bool IsPositiveId(string payload) =>
        payload.Length > 0 && IsDigits(payload) && long.TryParse(payload, out var id) && id > 0;

    /// <summary>
    /// Null when <paramref name="key"/> is not reserved. A failed result when the prefix matched
    /// and the payload is illegal. A value is the intent.
    /// </summary>
    public static async Task<Result<DysonBuiltInConversationIntent, string>?> TryResolveAsync(
        string? key,
        string? workRoot,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TrySplit(key?.Trim() ?? "", out var kind, out var payload))
            return null;

        if (LexicalError(kind, payload) is { } lexical)
            return Result<DysonBuiltInConversationIntent, string>.AsError(lexical);

        return kind switch
        {
            DysonBuiltInConversationKind.OpenPlan or DysonBuiltInConversationKind.OpenScratch =>
                Result<DysonBuiltInConversationIntent, string>.AsValue(
                    new DysonBuiltInConversationIntent(kind, long.Parse(payload), null)),
            DysonBuiltInConversationKind.OpenFile or DysonBuiltInConversationKind.OpenFolder =>
                await ResolveFileAsync(payload, workRoot, kind == DysonBuiltInConversationKind.OpenFolder, cancellationToken)
                    .ConfigureAwait(false),
            _ => Result<DysonBuiltInConversationIntent, string>.AsValue(
                new DysonBuiltInConversationIntent(DysonBuiltInConversationKind.OpenUrl, 0, payload)),
        };
    }

    private static async Task<Result<DysonBuiltInConversationIntent, string>> ResolveFileAsync(
        string payload,
        string? workRoot,
        bool folder,
        CancellationToken cancellationToken)
    {
        // Lexical rules already passed (LexicalError); existence and the real-path check happen at click time (DysonOpenFolder).
        if (string.IsNullOrWhiteSpace(workRoot))
            return Result<DysonBuiltInConversationIntent, string>.AsError("Work directory is required.");

        var created = await DysonWorkspaceFileSystems
            .CreateLocalAsync(workRoot, cancellationToken)
            .ConfigureAwait(false);
        if (created.IsError)
            return Result<DysonBuiltInConversationIntent, string>.AsError(created.Error);

        var fs = created.Value;
        var resolved = fs.ResolvePath(payload);
        if (resolved.IsError)
            return Result<DysonBuiltInConversationIntent, string>.AsError(resolved.Error);

        var relative = fs.GetRelativePath(resolved.Value);
        if (relative.IsError)
            return Result<DysonBuiltInConversationIntent, string>.AsError(relative.Error);

        if (relative.Value.Length == 0 && !folder)
            return Result<DysonBuiltInConversationIntent, string>.AsError("File path is required.");

        return Result<DysonBuiltInConversationIntent, string>.AsValue(
            new DysonBuiltInConversationIntent(
                folder ? DysonBuiltInConversationKind.OpenFolder : DysonBuiltInConversationKind.OpenFile,
                0,
                relative.Value));
    }

    private static bool IsDigits(string payload)
    {
        foreach (var c in payload)
        {
            if (c is < '0' or > '9')
                return false;
        }

        return true;
    }

    /// <summary>
    /// The one OS-independent "leaves the work directory" check for work-relative paths (lexical, no file system):
    /// a <c>..</c> segment, a Unix-rooted path, a backslash-rooted or UNC path (<c>\foo</c>, <c>\\server\share</c>, <c>//server</c>),
    /// or a drive prefix (<c>C:\x</c>, drive-relative <c>C:x</c>). <see cref="Path.IsPathRooted(string)"/> alone is not enough:
    /// on Linux and macOS it is false for the Windows forms, which would then be treated as an ordinary relative name.
    /// </summary>
    public static bool EscapesWorkDirectory(string path)
    {
        // ponytail: a Unix work-root file literally named "a:b" (single ASCII letter + colon) is refused too; the ceiling is that one odd name.
        if (path.Length > 0 && (path[0] is '/' or '\\' || (path.Length > 1 && path[1] == ':' && char.IsAsciiLetter(path[0]))))
            return true;

        return Path.IsPathRooted(path) || path.Split(['/', '\\']).Contains("..");
    }
}

/// <summary>JSON for <c>turns.ConversationActionsJson</c> (name + func key only).</summary>
public static class DysonConversationActionsSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string? Serialize(IReadOnlyList<DysonConversationAction> actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        if (actions.Count == 0)
            return null;

        return JsonSerializer.Serialize(actions, Options);
    }

    /// <summary>
    /// Null, empty, whitespace, or malformed JSON is an empty list so a bad row cannot fail load.
    /// Entries with a blank name or func are skipped. Extra fields are ignored.
    /// </summary>
    public static List<DysonConversationAction> Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        List<JsonItem>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<JsonItem>>(json, Options);
        }
        catch (JsonException)
        {
            return [];
        }

        if (parsed is null || parsed.Count == 0)
            return [];

        var list = new List<DysonConversationAction>(parsed.Count);
        foreach (var item in parsed)
        {
            if (item is null)
                continue;

            var name = item.Name?.Trim() ?? "";
            var key = item.Func?.Trim() ?? "";
            if (name.Length == 0 || key.Length == 0)
                continue;

            list.Add(new DysonConversationAction(name, key));
        }

        return list;
    }

    private sealed class JsonItem
    {
        public string? Name { get; set; }

        [JsonPropertyName("func")]
        public string? Func { get; set; }
    }
}
