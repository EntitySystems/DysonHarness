using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>
/// Argument guard for every tool call to an extension MCP server (plan 558 F1). One private daemon serves every
/// enabled work directory, so before a call is forwarded:
/// <list type="bullet">
/// <item>every path-shaped string (a known path key, or any single-line string that looks like a path) must resolve
/// inside this work directory, with symlinks / junctions resolved on the deepest existing ancestor, and must not start
/// with another enabled work directory's repository prefix (the daemon resolves <c>repoB/b.go</c> against repo B);</item>
/// <item>repo-scope selectors (<see cref="RepoScopeKeys"/>) must name this work directory and are rewritten to its
/// repository identifier;</item>
/// <item>switches that widen access (<see cref="StrippedKeys"/>, e.g. <c>allow_secrets</c>) are removed at any depth.</item>
/// </list>
/// Results are scrubbed of absolute paths under other enabled work directories (<see cref="RedactOtherRoots"/>).
/// Decisions come from the arguments only, never from tool names, so a new tool needs no change here.
/// </summary>
/// <remarks>
/// ponytail: heuristic argument inspection. A tool that takes a path under a key not in <see cref="PathKeys"/>, as a bare
/// name with no separator (e.g. "b.go"), could still resolve against the daemon's other repositories; multi-line strings
/// are never treated as paths; only absolute paths are redacted from results. Upgrade path: one daemon per work
/// directory, so the server cannot see any other repository at all.
/// </remarks>
internal static class DysonExtensionToolCallGuard
{
    internal const int MaxDepth = 32;
    internal const int MaxNodes = 10_000;
    internal const string RedactedPath = "[outside this work directory]";

    /// <summary>Keys whose string values (and array items) are always checked as paths.</summary>
    internal static readonly HashSet<string> PathKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "paths", "file", "files", "file_path", "filepath", "filename", "dir", "directory", "root", "target",
        "source", "from", "to", "glob", "include", "exclude", "cwd", "location",
    };

    /// <summary>Keys that select a repository; values must name this work directory (comma-separated lists allowed).</summary>
    internal static readonly HashSet<string> RepoScopeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "repo", "project", "workspace", "scope", "ref", "repos", "workspace_id",
    };

    /// <summary>Keys removed at any depth (secret masking off, every-repo switches).</summary>
    internal static readonly HashSet<string> StrippedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "allow_secrets", "all_repos",
    };

    /// <summary><c>scope</c> values that pick a changeset / memory / diagram mode, never another repository.</summary>
    private static readonly HashSet<string> ModeScopeValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "unstaged", "staged", "all", "compare", "workspace", "architecture", "communities", "processes",
    };

    private static readonly char[] Wildcards = ['*', '?', '[', '{'];
    private static readonly bool IgnoreCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private static readonly StringComparison Comparison =
        IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // A root must end at a separator or a delimiter ("repoB" never matches "repoB2"); the tail runs to the next delimiter.
    private const string PathTail = """(?=$|[\\/"'\s<>|,;)\]}])[^"'\s<>|,;)\]}]*""";

    /// <summary>The repository identifier the daemon tracks a work root under (Gortex: the folder name).</summary>
    internal static string RepoIdentifier(string workRoot) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workRoot)));

    /// <summary>
    /// Checks and rewrites <paramref name="argumentsJson"/> for a call made from <paramref name="workRoot"/>;
    /// <paramref name="otherRoots"/> are the other work roots the same server can see. Returns the arguments to
    /// forward, or an ordinary tool error that names the argument key (never its value).
    /// </summary>
    internal static Result<string, string> CheckArguments(
        string toolName,
        string? argumentsJson,
        string workRoot,
        IReadOnlyCollection<string> otherRoots)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
        catch (JsonException)
        {
            return Reject(toolName, null, "Tool arguments are not valid JSON (or are nested too deeply), so the call was not sent.");
        }

        if (parsed is not JsonObject args)
            return Reject(toolName, null, "Tool arguments must be a JSON object.");

        Context context;
        try
        {
            context = new Context(workRoot, otherRoots);
        }
        catch (Exception ex) when (IsPathException(ex))
        {
            return Reject(toolName, null, "This work directory's root could not be resolved, so the call was not sent.");
        }

        var failure = Visit(args, "", isPath: false, depth: 0, context);
        return failure is { } f
            ? Reject(toolName, f.Key, f.Message)
            : Result<string, string>.AsValue(args.ToJsonString());
    }

    /// <summary>
    /// Replaces absolute paths under any of <paramref name="otherRoots"/> (raw, JSON-escaped or forward-slash form)
    /// with <see cref="RedactedPath"/>. A match that is under <paramref name="workRoot"/> itself (nested roots) is kept.
    /// </summary>
    internal static string RedactOtherRoots(string text, string workRoot, IReadOnlyCollection<string> otherRoots)
    {
        if (string.IsNullOrEmpty(text) || otherRoots.Count == 0)
            return text;

        var own = Path.GetFullPath(workRoot);
        var options = RegexOptions.CultureInvariant | (IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        foreach (var other in otherRoots)
        {
            string root;
            try
            {
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(other));
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                continue;
            }

            foreach (var form in new[] { root, root.Replace("\\", "\\\\"), root.Replace('\\', '/') }.Distinct(StringComparer.Ordinal))
            {
                text = Regex.Replace(
                    text,
                    Regex.Escape(form) + PathTail,
                    m => IsUnderOwnRoot(m.Value, own) ? m.Value : RedactedPath,
                    options);
            }
        }

        return text;
    }

    /// <summary>True for a single-line string that is rooted, a drive / UNC / device path, starts with <c>~</c>, or holds <c>..</c>, <c>/</c> or <c>\</c>.</summary>
    internal static bool LooksLikePath(string text) =>
        text.Length > 0
        && text.IndexOfAny(['\n', '\r']) < 0
        && (text[0] == '~'
            || text.Contains("..", StringComparison.Ordinal)
            || text.IndexOfAny(['/', '\\']) >= 0
            || Path.IsPathRooted(text)
            || (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':'));

    private static Failure? Visit(JsonNode? node, string keyPath, bool isPath, int depth, Context context)
    {
        if (++context.Nodes > MaxNodes || depth > MaxDepth)
            return new Failure(keyPath, "Tool arguments are too large or nested too deeply to check, so the call was not sent.");

        switch (node)
        {
            case JsonObject obj:
                foreach (var (name, child) in obj.ToArray())
                {
                    if (StrippedKeys.Contains(name))
                    {
                        obj.Remove(name);
                        continue;
                    }

                    var childPath = keyPath.Length == 0 ? name : $"{keyPath}.{name}";
                    var failure = RepoScopeKeys.Contains(name)
                        ? CheckRepoScope(obj, name, child, childPath, context)
                        : Visit(child, childPath, PathKeys.Contains(name), depth + 1, context);
                    if (failure is not null)
                        return failure;
                }

                return null;

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var failure = Visit(array[i], $"{keyPath}[{i}]", isPath, depth + 1, context);
                    if (failure is not null)
                        return failure;
                }

                return null;

            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                return (isPath || LooksLikePath(text)) && !IsInside(text, context)
                    ? new Failure(keyPath, $"Path is outside this work directory: argument '{keyPath}'.")
                    : null;

            default:
                return null;
        }
    }

    private static Failure? CheckRepoScope(JsonObject owner, string name, JsonNode? value, string keyPath, Context context)
    {
        var failure = new Failure(
            keyPath,
            $"Argument '{keyPath}' must name this work directory's repository ('{context.Identifier}') or be omitted.");

        switch (value)
        {
            case null:
                return null;

            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                var text = v.GetValue<string>().Trim();
                if (text.Length == 0)
                    return null;
                if (name.Equals("scope", StringComparison.OrdinalIgnoreCase) && ModeScopeValues.Contains(text))
                    return null;

                var parts = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !parts.All(context.NamesThisWorkdir))
                    return failure;

                owner[name] = context.Identifier;
                return null;

            case JsonArray array:
                context.Nodes += array.Count;
                if (context.Nodes > MaxNodes)
                    return new Failure(keyPath, "Tool arguments are too large or nested too deeply to check, so the call was not sent.");
                if (array.Count == 0)
                    return null;
                foreach (var item in array)
                {
                    if (item is not JsonValue iv
                        || iv.GetValueKind() != JsonValueKind.String
                        || !context.NamesThisWorkdir(iv.GetValue<string>().Trim()))
                        return failure;
                }

                owner[name] = new JsonArray(JsonValue.Create(context.Identifier));
                return null;

            default:
                return failure;
        }
    }

    private static bool IsInside(string text, Context context)
    {
        var value = text.Trim();
        if (value.Length == 0)
            return true;
        if (!IsInsideOne(value, context))
            return false;

        // Several Gortex path filters are comma-separated lists; every entry must be inside too.
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IsInsideOne(part, context))
                return false;
        }

        return true;
    }

    private static bool IsInsideOne(string path, Context context)
    {
        try
        {
            if (path[0] == '~' || path.Contains('\0'))
                return false;
            // UNC shares and \\?\ / \\.\ device paths, in either slash form.
            if (path.Length >= 2 && path[0] is '/' or '\\' && path[1] is '/' or '\\')
                return false;
            // Drive- or root-relative (C:x, \x on Windows) resolve against a cwd the server picks.
            var absolute = Path.IsPathFullyQualified(path);
            if (Path.IsPathRooted(path) && !absolute)
                return false;

            var full = Path.GetFullPath(absolute ? path : Path.Combine(context.LexicalRoot, path));
            if (!context.IsUnderRoot(full))
                return false;

            // The daemon resolves a leading repo prefix ("repoB/b.go") against that repository, before or after
            // normalisation ("repoA/../repoB/b.go"), so a relative path may not start with another work directory's id.
            if (!absolute
                && (context.IsOtherIdentifier(FirstSegment(path))
                    || context.IsOtherIdentifier(FirstSegment(Path.GetRelativePath(context.LexicalRoot, full)))))
                return false;

            // Globs: the literal prefix before the first wildcard is what touches the disk.
            var wildcard = path.IndexOfAny(Wildcards);
            var literal = wildcard < 0
                ? full
                : Path.GetFullPath(absolute ? path[..wildcard] : Path.Combine(context.LexicalRoot, path[..wildcard]));

            // Links: resolve the deepest existing ancestor (a missing tail cannot be a link).
            var existing = literal;
            while (!Path.Exists(existing) && Path.GetDirectoryName(existing) is { } parent)
                existing = parent;

            return DysonOpenFolder.IsUnder(context.RealRoot, DysonOpenFolder.RealPath(existing), IgnoreCase);
        }
        catch (Exception ex) when (IsPathException(ex))
        {
            return false; // cannot be resolved: fail closed
        }
    }

    private static string FirstSegment(string path)
    {
        var normalized = path.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..].TrimStart('/');
        var slash = normalized.IndexOf('/');
        return slash < 0 ? normalized : normalized[..slash];
    }

    private static bool IsUnderOwnRoot(string match, string ownRoot)
    {
        try
        {
            return DysonOpenFolder.IsUnder(ownRoot, Path.GetFullPath(match.Replace("\\\\", "\\")), IgnoreCase);
        }
        catch (Exception ex) when (IsPathException(ex))
        {
            return false;
        }
    }

    private static bool IsPathException(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static Result<string, string> Reject(string toolName, string? key, string message)
    {
        // Key only: argument values could be secrets.
        Debug.WriteLine(key is null
            ? $"Extension MCP call '{toolName}' rejected."
            : $"Extension MCP call '{toolName}' rejected: argument '{key}'.");
        return Result<string, string>.AsError(message);
    }

    private readonly record struct Failure(string Key, string Message);

    private sealed class Context
    {
        private readonly HashSet<string> _otherIdentifiers;

        public Context(string workRoot, IReadOnlyCollection<string> otherRoots)
        {
            LexicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workRoot));
            RealRoot = DysonOpenFolder.RealPath(LexicalRoot);
            Identifier = Path.GetFileName(LexicalRoot);
            _otherIdentifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var other in otherRoots)
            {
                try
                {
                    var id = RepoIdentifier(other);
                    if (id.Length > 0 && !id.Equals(Identifier, StringComparison.OrdinalIgnoreCase))
                        _otherIdentifiers.Add(id);
                }
                catch (Exception ex) when (IsPathException(ex))
                {
                    // An unreadable sibling root contributes no identifier.
                }
            }
        }

        public string LexicalRoot { get; }
        public string RealRoot { get; }
        public string Identifier { get; }
        public int Nodes { get; set; }

        public bool IsOtherIdentifier(string segment) => segment.Length > 0 && _otherIdentifiers.Contains(segment);

        public bool IsUnderRoot(string full) =>
            DysonOpenFolder.IsUnder(LexicalRoot, full, IgnoreCase) || DysonOpenFolder.IsUnder(RealRoot, full, IgnoreCase);

        /// <summary>The repository identifier itself, or an absolute path whose real path is this work root.</summary>
        public bool NamesThisWorkdir(string value)
        {
            if (value.Equals(Identifier, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!Path.IsPathFullyQualified(value))
                return false;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
                return string.Equals(full, LexicalRoot, Comparison)
                    || string.Equals(Path.TrimEndingDirectorySeparator(DysonOpenFolder.RealPath(full)), Path.TrimEndingDirectorySeparator(RealRoot), Comparison);
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                return false;
            }
        }
    }
}
