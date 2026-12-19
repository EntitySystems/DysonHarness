using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>
/// Argument guard for every tool call to an extension MCP server (plan 558 F1, hardened in F3). One private daemon
/// serves every enabled work directory, so before a call is forwarded:
/// <list type="bullet">
/// <item>argument keys must be listed, ordinally, in the tool's <c>inputSchema.properties</c> (top level and every
/// nested object whose schema declares properties). Gortex fuzzy-matches unknown names (<c>pathh</c>, <c>ｐath</c>,
/// <c>allowSecrets</c> all reach their real key), so an unlisted key is rejected, and a missing schema fails closed.
/// Nested objects whose schema has no properties reject non-ASCII keys and look-alikes of the guarded keys
/// (<see cref="IsLookAlikeKey"/>);</item>
/// <item>every path-shaped string (a known path key, or any single-line string that looks like a path) must resolve
/// inside this work directory, with symlinks / junctions resolved on the deepest existing ancestor;</item>
/// <item>any string whose first segment is another enabled work directory's repository identifier (exact, ordinal:
/// Gortex tracks <c>app</c> and <c>App</c> as two repos) is rejected under any key;</item>
/// <item>repo-scope selectors (<see cref="RepoScopeKeys"/>) must name this work directory and are rewritten to its
/// repository identifier;</item>
/// <item>switches that widen access (<see cref="StrippedKeys"/>, e.g. <c>allow_secrets</c>) are removed at any depth;</item>
/// <item>duplicate keys are rejected (the last one would win on the server).</item>
/// </list>
/// Results are scrubbed of paths and node ids of other enabled work directories (<see cref="RedactOtherRoots"/>).
/// </summary>
/// <remarks>
/// ponytail: argument inspection on a shared daemon. A bare file name with no separator (e.g. "b.go") under a path key
/// resolves against this root only, but a tool that resolved such a name against another repository would not be caught;
/// multi-line strings are never treated as paths; output redaction is lexical. Upgrade path: one daemon per work
/// directory, so the server cannot see any other repository at all.
/// </remarks>
internal static class DysonExtensionToolCallGuard
{
    internal const int MaxDepth = 32;
    internal const int MaxNodes = 10_000;
    internal const string RedactedPath = "[outside this work directory]";

    /// <summary>Keys whose string values (and array items) are always checked as paths, fail-closed.</summary>
    internal static readonly HashSet<string> PathKeys = new(StringComparer.Ordinal)
    {
        "path", "paths", "file", "files", "file_path", "filepath", "filename", "dir", "directory", "root", "target",
        "source", "from", "to", "glob", "include", "exclude", "cwd", "location", "path_prefix", "file_prefix",
        "focus_file", "focus_files",
    };

    /// <summary>Keys that select a repository; values must name this work directory (comma-separated lists allowed).</summary>
    internal static readonly HashSet<string> RepoScopeKeys = new(StringComparer.Ordinal)
    {
        "repo", "project", "workspace", "scope", "ref", "repos", "workspace_id",
    };

    /// <summary>Keys removed at any depth (secret masking off, every-repo switches).</summary>
    internal static readonly HashSet<string> StrippedKeys = new(StringComparer.Ordinal)
    {
        "allow_secrets", "all_repos",
    };

    // Normalised forms (NormalizeKey): a schema-listed "filePath" is still a path key, a listed "allowSecrets" still stripped.
    private static readonly HashSet<string> PathKeysNormalized = [.. PathKeys.Select(NormalizeKey)];
    private static readonly HashSet<string> RepoScopeKeysNormalized = [.. RepoScopeKeys.Select(NormalizeKey)];
    private static readonly HashSet<string> StrippedKeysNormalized = [.. StrippedKeys.Select(NormalizeKey)];

    /// <summary>Normalised forms of every guarded key, for the look-alike check.</summary>
    private static readonly string[] GuardedNormalized =
        [.. PathKeysNormalized.Concat(RepoScopeKeysNormalized).Concat(StrippedKeysNormalized).Distinct(StringComparer.Ordinal)];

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

    // Relative "otherId/..." prefixes and node ids ("otherId/x.go::Sym"), only at a token boundary.
    private const string RelativeBoundary = """(?<=^|[\s"'(\[,:])""";
    private const string RelativeTail = """[^"'\s<>|,;)\]}\\]*""";

    /// <summary>The repository identifier the daemon tracks a work root under (Gortex: the folder name).</summary>
    internal static string RepoIdentifier(string workRoot) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workRoot)));

    /// <summary>
    /// A shared daemon tracks a repository by its folder name, and this guard tells repositories apart by that name, so
    /// two enabled work directories may not share it (compared ignoring case: Windows and macOS folders, and look-alike
    /// names a model could confuse). Returns the error naming both folders, or null.
    /// </summary>
    internal static string? FindNameConflict(Guid workDirectoryId, string workRoot, IEnumerable<(Guid Id, string Root)> enabled)
    {
        string name;
        try
        {
            name = RepoIdentifier(workRoot);
        }
        catch (Exception ex) when (IsPathException(ex))
        {
            return $"The folder {workRoot} could not be resolved.";
        }

        foreach (var (id, root) in enabled)
        {
            if (id == workDirectoryId)
                continue;
            string other;
            try
            {
                other = RepoIdentifier(root);
            }
            catch (Exception ex) when (IsPathException(ex))
            {
                continue;
            }

            if (string.Equals(other, name, StringComparison.OrdinalIgnoreCase))
            {
                return $"Cannot enable {workRoot}: the enabled work directory {root} has the same folder name ('{other}', "
                    + "compared ignoring case), and the shared index tells repositories apart by folder name. "
                    + "Disable that one first or rename one of the folders.";
            }
        }

        return null;
    }

    /// <summary>
    /// Checks and rewrites <paramref name="argumentsJson"/> for a call made from <paramref name="workRoot"/>;
    /// <paramref name="otherRoots"/> are the other work roots the same server can see and
    /// <paramref name="inputSchemaJson"/> is the tool's <c>inputSchema</c> from <c>tools/list</c> (null = unknown, rejected).
    /// Returns the arguments to forward, or an ordinary tool error that names the argument key (never its value).
    /// </summary>
    internal static Result<string, string> CheckArguments(
        string toolName,
        string? argumentsJson,
        string workRoot,
        IReadOnlyCollection<string> otherRoots,
        string? inputSchemaJson)
    {
        var properties = SchemaProperties(inputSchemaJson);
        if (properties is null)
            return Reject(toolName, null, "This tool's input schema is unknown, so the call was not sent.");

        var json = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        JsonNode? parsed;
        try
        {
            using (var doc = JsonDocument.Parse(json))
            {
                if (FindDuplicateKey(doc.RootElement, "") is { } duplicate)
                    return Reject(toolName, duplicate, $"Argument '{duplicate}' appears more than once, so the call was not sent.");
            }

            parsed = JsonNode.Parse(json);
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

        context.Nodes++;
        var failure = VisitObject(args, "", properties, depth: 0, context);
        return failure is { } f
            ? Reject(toolName, f.Key, f.Message)
            : Result<string, string>.AsValue(args.ToJsonString());
    }

    /// <summary>
    /// Replaces, in <paramref name="text"/>, absolute paths under any of <paramref name="otherRoots"/> (raw, JSON-escaped
    /// or forward-slash form) and relative <c>otherId/...</c> prefixes / node ids at a token boundary (start, whitespace,
    /// a quote, <c>(</c>, <c>[</c>, <c>,</c> or <c>:</c>) with <see cref="RedactedPath"/>. An absolute match under
    /// <paramref name="workRoot"/> itself (nested roots) is kept; identifiers compare exactly (ordinal).
    /// </summary>
    /// <remarks>
    /// ponytail: lexical redaction. False positives: this repository's own content that mentions <c>otherId/…</c> at a
    /// token boundary is redacted too. Ceiling: bare repository names and other-repo paths without the repo prefix are
    /// not recognised. The argument guard, not this pass, is what keeps other repositories out of results.
    /// </remarks>
    internal static string RedactOtherRoots(string text, string workRoot, IReadOnlyCollection<string> otherRoots)
    {
        if (string.IsNullOrEmpty(text) || otherRoots.Count == 0)
            return text;

        var own = Path.GetFullPath(workRoot);
        var ownId = RepoIdentifier(own);
        var options = RegexOptions.CultureInvariant | (IgnoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        var otherIds = new HashSet<string>(StringComparer.Ordinal);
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

            var id = Path.GetFileName(root);
            if (id.Length > 0 && !string.Equals(id, ownId, StringComparison.Ordinal))
                otherIds.Add(id);

            foreach (var form in new[] { root, root.Replace("\\", "\\\\"), root.Replace('\\', '/') }.Distinct(StringComparer.Ordinal))
            {
                text = Regex.Replace(
                    text,
                    Regex.Escape(form) + PathTail,
                    m => IsUnderOwnRoot(m.Value, own) ? m.Value : RedactedPath,
                    options);
            }
        }

        foreach (var id in otherIds)
        {
            text = Regex.Replace(
                text, RelativeBoundary + Regex.Escape(id) + "/" + RelativeTail, RedactedPath, RegexOptions.CultureInvariant);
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
            || IsRooted(text)
            || HasDrivePrefix(text));

    /// <summary>
    /// For a key in a nested object whose schema lists no properties: true when the key is non-ASCII, or is not exactly
    /// a guarded key but its <see cref="NormalizeKey"/> form equals, or is one edit (insert, delete, substitute, adjacent
    /// swap) away from, a guarded key's (<c>pathh</c>, <c>p_ath</c>, <c>Path</c>, <c>allowSecrets</c>, <c>projectt</c>).
    /// </summary>
    internal static bool IsLookAlikeKey(string key)
    {
        if (PathKeys.Contains(key) || RepoScopeKeys.Contains(key) || StrippedKeys.Contains(key))
            return false;
        if (!Ascii.IsValid(key))
            return true;

        var normalized = NormalizeKey(key);
        foreach (var guarded in GuardedNormalized)
        {
            if (WithinOneEdit(normalized, guarded))
                return true;
        }

        return false;
    }

    /// <summary>NFKC, Unicode format (zero-width) characters and whitespace removed, lower-cased, <c>_</c> and <c>-</c> dropped.</summary>
    internal static string NormalizeKey(string key)
    {
        string composed;
        try
        {
            composed = key.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            composed = key; // lone surrogate: non-ASCII, rejected before this matters
        }

        var sb = new StringBuilder(composed.Length);
        foreach (var c in composed)
        {
            if (c is '_' or '-' || char.IsWhiteSpace(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format)
                continue;
            sb.Append(char.ToLowerInvariant(c));
        }

        return sb.ToString();
    }

    private static bool WithinOneEdit(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return true;
        if (Math.Abs(a.Length - b.Length) > 1)
            return false;

        if (a.Length == b.Length)
        {
            var i = 0;
            while (a[i] == b[i])
                i++;
            if (a.AsSpan(i + 1).SequenceEqual(b.AsSpan(i + 1)))
                return true; // one substitution
            return i + 1 < a.Length && a[i] == b[i + 1] && a[i + 1] == b[i] && a.AsSpan(i + 2).SequenceEqual(b.AsSpan(i + 2));
        }

        var (shorter, longer) = a.Length < b.Length ? (a, b) : (b, a);
        var j = 0;
        while (j < shorter.Length && shorter[j] == longer[j])
            j++;
        return shorter.AsSpan(j).SequenceEqual(longer.AsSpan(j + 1));
    }

    /// <summary>The top-level <c>properties</c> object (missing = none allowed); null when the schema is absent or malformed.</summary>
    private static JsonObject? SchemaProperties(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
            return null;
        try
        {
            using (var doc = JsonDocument.Parse(schemaJson))
            {
                if (FindDuplicateKey(doc.RootElement, "") is not null)
                    return null;
            }

            if (JsonNode.Parse(schemaJson) is not JsonObject schema)
                return null;
            if (!schema.TryGetPropertyValue("properties", out var properties))
                return new JsonObject();
            return properties as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Key path of the first object that repeats a property name (ordinal), or null.</summary>
    private static string? FindDuplicateKey(JsonElement element, string keyPath)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    var childPath = keyPath.Length == 0 ? property.Name : $"{keyPath}.{property.Name}";
                    if (!seen.Add(property.Name))
                        return childPath;
                    if (FindDuplicateKey(property.Value, childPath) is { } nested)
                        return nested;
                }

                return null;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    if (FindDuplicateKey(item, $"{keyPath}[{index++}]") is { } nested)
                        return nested;
                }

                return null;

            default:
                return null;
        }
    }

    private static Failure? Visit(JsonNode? node, string keyPath, bool isPath, int depth, Context context, JsonObject? schema)
    {
        if (++context.Nodes > MaxNodes || depth > MaxDepth)
            return new Failure(keyPath, "Tool arguments are too large or nested too deeply to check, so the call was not sent.");

        switch (node)
        {
            case JsonObject obj:
                // Nested: an empty or missing properties list (Gortex "view", analyze "target") gets the look-alike rule.
                var properties = schema is not null && schema.TryGetPropertyValue("properties", out var p) ? p as JsonObject : null;
                return VisitObject(obj, keyPath, properties is { Count: > 0 } ? properties : null, depth, context);

            case JsonArray array:
                var items = schema is not null && schema.TryGetPropertyValue("items", out var i) ? i as JsonObject : null;
                for (var index = 0; index < array.Count; index++)
                {
                    var failure = Visit(array[index], $"{keyPath}[{index}]", isPath, depth + 1, context, items);
                    if (failure is not null)
                        return failure;
                }

                return null;

            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return CheckString(value.GetValue<string>(), keyPath, isPath, context);

            default:
                return null;
        }
    }

    /// <param name="properties">The schema's listed properties (allowlist), or null for the strict look-alike rule.</param>
    private static Failure? VisitObject(JsonObject obj, string keyPath, JsonObject? properties, int depth, Context context)
    {
        foreach (var (name, child) in obj.ToArray())
        {
            var childPath = keyPath.Length == 0 ? name : $"{keyPath}.{name}";
            if (properties is not null)
            {
                if (!properties.ContainsKey(name))
                    return new Failure(childPath, $"Argument '{childPath}' is not in this tool's input schema, so the call was not sent.");
            }
            else if (IsLookAlikeKey(name))
            {
                return new Failure(childPath, $"Argument '{childPath}' looks like a guarded argument name but is not one, so the call was not sent.");
            }

            var normalized = NormalizeKey(name);
            if (StrippedKeysNormalized.Contains(normalized))
            {
                obj.Remove(name);
                continue;
            }

            var childSchema = properties is not null && properties.TryGetPropertyValue(name, out var s) ? s as JsonObject : null;
            var failure = RepoScopeKeysNormalized.Contains(normalized)
                ? CheckRepoScope(obj, name, normalized, child, childPath, context)
                : Visit(child, childPath, PathKeysNormalized.Contains(normalized), depth + 1, context, childSchema);
            if (failure is not null)
                return failure;
        }

        return null;
    }

    private static Failure? CheckString(string text, string keyPath, bool isPath, Context context)
    {
        var failure = new Failure(keyPath, $"Path is outside this work directory: argument '{keyPath}'.");
        // The daemon resolves a leading repo prefix ("repoB/x.go", "repoB/x.go::Sym") against that repository under any key.
        // A bare identifier ("repoB") counts under path keys only: as free text it is just a word ("app", "server").
        if (context.NamesOtherRepo(text, bareCounts: isPath))
            return failure;
        if (isPath)
            return IsInside(text, context, lenient: false) ? null : failure;
        // Free text under other keys: a value that cannot be resolved as a path passes as text (bug F3-3).
        return LooksLikePath(text) && !IsInside(text, context, lenient: true) ? failure : null;
    }

    private static Failure? CheckRepoScope(
        JsonObject owner, string name, string normalized, JsonNode? value, string keyPath, Context context)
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
                if (normalized == "scope" && ModeScopeValues.Contains(text))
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

    /// <param name="lenient">Free text: a relative value that cannot be resolved as a path is accepted (path keys stay fail-closed).</param>
    private static bool IsInside(string text, Context context, bool lenient)
    {
        var value = text.Trim();
        if (value.Length == 0)
            return true;
        if (!IsInsideOne(value, context, lenient))
            return false;

        // Several Gortex path filters are comma-separated lists; every entry must be inside too.
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!IsInsideOne(part, context, lenient))
                return false;
        }

        return true;
    }

    private static bool IsInsideOne(string path, Context context, bool lenient) =>
        ResolveInside(path, context) ?? (lenient && !IsRooted(path));

    /// <summary>True / false when the path resolves inside / outside the root; null when it cannot be resolved.</summary>
    private static bool? ResolveInside(string path, Context context)
    {
        if (path[0] == '~' || path.Contains('\0'))
            return false;
        // UNC shares and \\?\ / \\.\ device paths, in either slash form; \x is root-relative on Windows.
        // ponytail: host-independent on purpose, so free text starting with '\' (regex "\d+") or "a:b" is rejected on Linux
        // too, as it already was on Windows. Ceiling: such queries need another leading character. Backslash redaction of
        // relative "otherId\x" output is likewise not covered (RelativeTail excludes '\' to keep JSON escapes intact).
        if (path[0] == '\\' || path.Length >= 2 && path[0] == '/' && path[1] == '/')
            return false;

        try
        {
            // The daemon may run on Windows: '\' separates (and '..' traverses) on every host, so fold it to '/' before resolving.
            path = path.Replace('\\', '/');
            // Drive- or root-relative (C:x) resolve against a cwd the server picks. Off Windows even "C:/x" is not
            // fully qualified, so a drive prefix that is not natively absolute fails closed on every OS.
            var absolute = Path.IsPathFullyQualified(path);
            if ((Path.IsPathRooted(path) || HasDrivePrefix(path)) && !absolute)
                return false;

            var full = Path.GetFullPath(absolute ? path : Path.Combine(context.LexicalRoot, path));
            if (!context.IsUnderRoot(full))
                return false;

            // "repoA/../repoB/b.go" normalises to a path that starts with another work directory's id.
            if (!absolute && context.IsOtherIdentifier(FirstSegment(Path.GetRelativePath(context.LexicalRoot, full))))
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
            return null;
        }
    }

    private static bool HasDrivePrefix(string path) =>
        path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';

    private static bool IsRooted(string path)
    {
        try
        {
            return Path.IsPathRooted(path) || path[0] == '\\' || HasDrivePrefix(path);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    /// <summary>The value's first segment: up to the first <c>/</c>, <c>\</c> or <c>:</c>, after any leading <c>./</c>.</summary>
    private static string FirstSegment(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..].TrimStart('/');
        var end = normalized.IndexOfAny(['/', ':']);
        return end < 0 ? normalized : normalized[..end];
    }

    private static bool FirstSegmentHasDelimiter(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..].TrimStart('/');
        return normalized.IndexOfAny(['/', ':']) >= 0;
    }

    private static bool IsUnderOwnRoot(string match, string ownRoot)
    {
        try
        {
            return DysonOpenFolder.IsUnder(ownRoot, Path.GetFullPath(match.Replace("\\\\", "\\").Replace('\\', '/')), IgnoreCase);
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
            // Exact: Gortex tracks "app" and "App" as separate repositories (security H1-b).
            _otherIdentifiers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var other in otherRoots)
            {
                try
                {
                    var id = RepoIdentifier(other);
                    if (id.Length > 0 && !string.Equals(id, Identifier, StringComparison.Ordinal))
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

        /// <summary>
        /// True when the value, or any comma-separated part of it, starts with another repository's identifier followed
        /// by <c>/</c>, <c>\</c> or <c>:</c> (or is exactly that identifier, when <paramref name="bareCounts"/>).
        /// </summary>
        public bool NamesOtherRepo(string value, bool bareCounts)
        {
            if (_otherIdentifiers.Count == 0)
                return false;
            foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                // Absolute paths are judged by containment ("C:\..." must not match a repo named "C").
                if (Path.IsPathFullyQualified(part))
                    continue;
                var segment = FirstSegment(part);
                if (IsOtherIdentifier(segment) && (bareCounts || FirstSegmentHasDelimiter(part)))
                    return true;
            }

            return false;
        }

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
