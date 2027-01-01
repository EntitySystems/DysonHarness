using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DysonHarness;

/// <summary>Enumerate / parse / write <c>.dyson/mcp/{serverId}.json</c> server configs.</summary>
public static partial class DysonCustomMcpConfigLoader
{
    public const string RelativeDirectory = ".dyson/mcp";
    public const string IncludeModeKey = "includeMode";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ServerIdRegex();

    /// <summary>True for localhost, 127.0.0.0/8 and ::1 (the only hosts OAuth may use over plain http).</summary>
    public static bool IsLoopbackEndpoint(Uri uri) =>
        uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase);

    public static string GetDirectory(string workRoot) =>
        Path.Combine(workRoot, ".dyson", "mcp");

    public static string GetServerPath(string workRoot, string serverId) =>
        Path.Combine(GetDirectory(workRoot), $"{serverId}.json");

    public static VoidResult<string> EnsureDirectory(string workRoot)
    {
        try
        {
            Directory.CreateDirectory(GetDirectory(workRoot));
            return VoidResult<string>.Success;
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Failed to create .dyson/mcp: {ex.Message}");
        }
    }

    public static VoidResult<string> ValidateServerId(string? serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            return new VoidResult<string>("Server id is required.");

        var id = serverId.Trim();
        if (!ServerIdRegex().IsMatch(id))
        {
            return new VoidResult<string>(
                "Server id must start with a letter or digit and contain only [A-Za-z0-9_-].");
        }

        return VoidResult<string>.Success;
    }

    /// <summary>Lists parsed configs (skips unreadable files with an error entry via out log callback).</summary>
    public static Result<IReadOnlyList<DysonCustomMcpServerConfig>, string> LoadAll(
        string workRoot,
        Action<string, string>? onSkip = null)
    {
        if (string.IsNullOrWhiteSpace(workRoot) || !Directory.Exists(workRoot))
            return Result<IReadOnlyList<DysonCustomMcpServerConfig>, string>.AsError(
                "Work root does not exist.");

        var dir = GetDirectory(workRoot);
        if (!Directory.Exists(dir))
            return Result<IReadOnlyList<DysonCustomMcpServerConfig>, string>.AsValue([]);

        var list = new List<DysonCustomMcpServerConfig>();
        foreach (var path in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var serverId = Path.GetFileNameWithoutExtension(path);
            var parsed = LoadOne(workRoot, serverId);
            if (parsed.IsError)
            {
                onSkip?.Invoke(serverId, parsed.Error);
                continue;
            }

            list.Add(parsed.Value);
        }

        return Result<IReadOnlyList<DysonCustomMcpServerConfig>, string>.AsValue(list);
    }

    public static Result<DysonCustomMcpServerConfig, string> LoadOne(string workRoot, string serverId)
    {
        var idCheck = ValidateServerId(serverId);
        if (idCheck.IsError)
            return Result<DysonCustomMcpServerConfig, string>.AsError(idCheck.Error);

        var id = serverId.Trim();
        var path = GetServerPath(workRoot, id);
        if (!File.Exists(path))
            return Result<DysonCustomMcpServerConfig, string>.AsError($"MCP server file not found: {id}.json");

        string raw;
        try
        {
            raw = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return Result<DysonCustomMcpServerConfig, string>.AsError($"Failed to read {id}.json: {ex.Message}");
        }

        return Parse(workRoot, id, raw);
    }

    public static Result<DysonCustomMcpServerConfig, string> Parse(
        string workRoot,
        string serverId,
        string rawJson)
    {
        var idCheck = ValidateServerId(serverId);
        if (idCheck.IsError)
            return Result<DysonCustomMcpServerConfig, string>.AsError(idCheck.Error);

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(string.IsNullOrWhiteSpace(rawJson) ? "{}" : rawJson);
        }
        catch (Exception ex)
        {
            return Result<DysonCustomMcpServerConfig, string>.AsError($"Invalid JSON: {ex.Message}");
        }

        if (root is not JsonObject obj)
            return Result<DysonCustomMcpServerConfig, string>.AsError("Server config must be a JSON object.");

        var disabled = obj["disabled"] is JsonValue dv && dv.TryGetValue<bool>(out var d) && d;

        var includeMode = ParseIncludeMode(obj[IncludeModeKey]);
        if (includeMode.IsError)
            return Result<DysonCustomMcpServerConfig, string>.AsError(includeMode.Error);

        string? envFile = obj["envFile"]?.GetValue<string>();
        var fileEnvResult = DysonCustomMcpEnv.LoadEnvFile(workRoot, envFile);
        if (fileEnvResult.IsError)
            return Result<DysonCustomMcpServerConfig, string>.AsError(fileEnvResult.Error);
        var fileEnv = fileEnvResult.Value;

        var type = obj["type"]?.GetValue<string>()?.Trim();
        var command = obj["command"]?.GetValue<string>();
        var urlRaw = obj["url"]?.GetValue<string>();

        var transport = InferTransport(type, command, urlRaw);
        if (transport.IsError)
            return Result<DysonCustomMcpServerConfig, string>.AsError(transport.Error);

        var args = ReadStringArray(obj["args"]);
        var env = ReadStringMap(obj["env"]);
        var headers = ReadStringMap(obj["headers"]);
        var cwd = obj["cwd"]?.GetValue<string>();

        var expandedEnv = DysonCustomMcpEnv.ExpandMap(env, fileEnv);
        var expandedHeaders = DysonCustomMcpEnv.ExpandMap(headers, fileEnv);
        var expandedUrl = urlRaw is null ? null : DysonCustomMcpEnv.Expand(urlRaw, fileEnv);
        var expandedCommand = command is null ? null : DysonCustomMcpEnv.Expand(command, fileEnv);
        var expandedCwd = cwd is null ? null : DysonCustomMcpEnv.Expand(cwd, fileEnv);

        if (transport.Value is DysonCustomMcpTransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(expandedCommand))
            {
                return Result<DysonCustomMcpServerConfig, string>.AsError(
                    "Stdio MCP server requires a non-empty 'command'.");
            }
        }
        else if (string.IsNullOrWhiteSpace(expandedUrl))
        {
            return Result<DysonCustomMcpServerConfig, string>.AsError(
                "HTTP MCP server requires a non-empty 'url'.");
        }

        DysonMcpOAuthConfig? oauth = null;
        if (transport.Value is not DysonCustomMcpTransportKind.Stdio)
        {
            var hasAuthHeader = expandedHeaders.Keys.Any(k => string.Equals(k, "Authorization", StringComparison.OrdinalIgnoreCase));
            var parsedOAuth = ParseOAuth(obj["oauth"], fileEnv);
            if (parsedOAuth.IsError)
                return Result<DysonCustomMcpServerConfig, string>.AsError(parsedOAuth.Error);
            // An explicit Authorization header turns OAuth off: a 401 is then a plain error.
            // So does a plain-http, non-loopback endpoint (tokens and the authorization server choice would travel in clear
            // text): OAuth needs an https endpoint, or http on localhost; a 401 there is an ordinary error (plan 546 SR M2).
            var plainHttpRemote = Uri.TryCreate(expandedUrl!.Trim(), UriKind.Absolute, out var parsedUrl)
                && parsedUrl.Scheme == Uri.UriSchemeHttp && !IsLoopbackEndpoint(parsedUrl);
            oauth = hasAuthHeader || plainHttpRemote ? null : parsedOAuth.Value;
        }

        return Result<DysonCustomMcpServerConfig, string>.AsValue(new DysonCustomMcpServerConfig
        {
            OAuth = oauth,
            ServerId = serverId.Trim(),
            Transport = transport.Value,
            Disabled = disabled,
            IncludeMode = includeMode.Value,
            RawJson = rawJson,
            Command = expandedCommand?.Trim(),
            Args = args,
            Env = expandedEnv,
            Cwd = string.IsNullOrWhiteSpace(expandedCwd) ? null : expandedCwd.Trim(),
            Url = expandedUrl?.Trim(),
            Headers = expandedHeaders,
        });
    }

    public static VoidResult<string> Write(
        string workRoot,
        string serverId,
        string rawJson)
    {
        var prepared = PrepareWrite(workRoot, serverId, rawJson);
        if (prepared.IsError)
            return new VoidResult<string>(prepared.Error);

        try
        {
            File.WriteAllText(prepared.Value.Path, prepared.Value.Text);
            return VoidResult<string>.Success;
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Failed to write MCP server file: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads a file off the caller. A missing file is a Result error (UI maps that to the editor stub).
    /// </summary>
    public static async Task<Result<string, string>> ReadTextAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Result<string, string>.AsError("Path is empty.");

        try
        {
            if (!File.Exists(path))
                return Result<string, string>.AsError($"File not found: {path}");

            var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return Result<string, string>.AsValue(text);
        }
        catch (OperationCanceledException)
        {
            return Result<string, string>.AsError("Cancelled.");
        }
        catch (Exception ex)
        {
            return Result<string, string>.AsError(ex.Message);
        }
    }

    public static async Task<VoidResult<string>> WriteAsync(
        string workRoot,
        string serverId,
        string rawJson,
        CancellationToken cancellationToken = default)
    {
        var prepared = PrepareWrite(workRoot, serverId, rawJson);
        if (prepared.IsError)
            return new VoidResult<string>(prepared.Error);

        try
        {
            await File.WriteAllTextAsync(prepared.Value.Path, prepared.Value.Text, cancellationToken)
                .ConfigureAwait(false);
            return VoidResult<string>.Success;
        }
        catch (OperationCanceledException)
        {
            return new VoidResult<string>("Cancelled.");
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Failed to write MCP server file: {ex.Message}");
        }
    }

    public static VoidResult<string> Delete(string workRoot, string serverId)
    {
        var idCheck = ValidateServerId(serverId);
        if (idCheck.IsError)
            return idCheck;

        var path = GetServerPath(workRoot, serverId.Trim());
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return VoidResult<string>.Success;
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Failed to delete MCP server file: {ex.Message}");
        }
    }

    /// <summary>Sets or clears the <c>disabled</c> flag in the JSON file.</summary>
    public static VoidResult<string> SetDisabled(string workRoot, string serverId, bool disabled)
    {
        var loaded = LoadOne(workRoot, serverId);
        // LoadOne expands env; re-read raw for edit.
        var path = GetServerPath(workRoot, serverId.Trim());
        if (!File.Exists(path))
            return new VoidResult<string>($"MCP server file not found: {serverId}.json");

        string raw;
        try
        {
            raw = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Failed to read server file: {ex.Message}");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Invalid JSON: {ex.Message}");
        }

        if (node is not JsonObject obj)
            return new VoidResult<string>("Server config must be a JSON object.");

        if (disabled)
            obj["disabled"] = true;
        else
            obj.Remove("disabled");

        return Write(workRoot, serverId.Trim(), obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Sets or clears the <c>disabled</c> flag without blocking the caller on disk.</summary>
    public static Task<VoidResult<string>> SetDisabledAsync(
        string workRoot,
        string serverId,
        bool disabled,
        CancellationToken cancellationToken = default) =>
        PatchAsync(
            workRoot,
            serverId,
            obj =>
            {
                if (disabled)
                    obj["disabled"] = true;
                else
                    obj.Remove("disabled");
            },
            cancellationToken);

    /// <summary>
    /// Writes <c>"includeMode": "Include"</c> or (Discover, the default) removes the key, keeping every other key.
    /// </summary>
    public static Task<VoidResult<string>> SetIncludeModeAsync(
        string workRoot,
        string serverId,
        DysonCustomMcpIncludeMode mode,
        CancellationToken cancellationToken = default) =>
        PatchAsync(
            workRoot,
            serverId,
            obj =>
            {
                if (mode == DysonCustomMcpIncludeMode.Include)
                    obj[IncludeModeKey] = nameof(DysonCustomMcpIncludeMode.Include);
                else
                    obj.Remove(IncludeModeKey);
            },
            cancellationToken);

    /// <summary>Sets <c>oauth.clientId</c> (the pre-registered public client id); an empty id removes it. Keeps every other key.</summary>
    public static Task<VoidResult<string>> SetOAuthClientIdAsync(
        string workRoot,
        string serverId,
        string? clientId,
        CancellationToken cancellationToken = default) =>
        PatchAsync(
            workRoot,
            serverId,
            obj =>
            {
                var id = clientId?.Trim();
                var block = obj["oauth"] as JsonObject ?? new JsonObject();
                if (string.IsNullOrEmpty(id))
                    block.Remove("clientId");
                else
                    block["clientId"] = id;
                if (block.Count == 0)
                    obj.Remove("oauth");
                else
                    obj["oauth"] = block;
            },
            cancellationToken);

    internal static Result<DysonMcpOAuthConfig?, string> ParseOAuth(JsonNode? node, IReadOnlyDictionary<string, string> fileEnv)
    {
        switch (node)
        {
            case null:
                return Result<DysonMcpOAuthConfig?, string>.AsValue(new DysonMcpOAuthConfig());
            case JsonValue v when v.TryGetValue<bool>(out var flag):
                return Result<DysonMcpOAuthConfig?, string>.AsValue(flag ? new DysonMcpOAuthConfig() : null);
            case JsonObject block:
                string? clientId = null;
                if (block["clientId"] is JsonValue cv && cv.TryGetValue<string>(out var rawClient) && !string.IsNullOrWhiteSpace(rawClient))
                    clientId = DysonCustomMcpEnv.Expand(rawClient, fileEnv).Trim();

                var scopes = ReadStringArray(block["scopes"]).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();

                var port = 0;
                if (block["callbackPort"] is { } pn)
                {
                    if (pn is not JsonValue pv || !pv.TryGetValue<int>(out port) || port is < 0 or > 65535)
                        return Result<DysonMcpOAuthConfig?, string>.AsError("oauth.callbackPort must be an integer from 0 to 65535.");
                }

                string? metadataUrl = null;
                if (block["clientMetadataUrl"] is JsonValue mv && mv.TryGetValue<string>(out var rawMeta) && !string.IsNullOrWhiteSpace(rawMeta))
                {
                    if (!Uri.TryCreate(rawMeta.Trim(), UriKind.Absolute, out var meta) || meta.Scheme != Uri.UriSchemeHttps)
                        return Result<DysonMcpOAuthConfig?, string>.AsError("oauth.clientMetadataUrl must be an https URL.");
                    metadataUrl = meta.AbsoluteUri;
                }

                return Result<DysonMcpOAuthConfig?, string>.AsValue(new DysonMcpOAuthConfig(clientId, scopes, port, metadataUrl));
            default:
                return Result<DysonMcpOAuthConfig?, string>.AsError("oauth must be true, false or an object.");
        }
    }

    /// <summary>Exact, ordinal, case-sensitive: missing/null = Discover, "Include"/"Discover" = themselves, anything else is an error.</summary>
    internal static Result<DysonCustomMcpIncludeMode, string> ParseIncludeMode(JsonNode? node)
    {
        if (node is null)
            return Result<DysonCustomMcpIncludeMode, string>.AsValue(DysonCustomMcpIncludeMode.Discover);

        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            if (s == nameof(DysonCustomMcpIncludeMode.Include))
                return Result<DysonCustomMcpIncludeMode, string>.AsValue(DysonCustomMcpIncludeMode.Include);
            if (s == nameof(DysonCustomMcpIncludeMode.Discover))
                return Result<DysonCustomMcpIncludeMode, string>.AsValue(DysonCustomMcpIncludeMode.Discover);
        }

        return Result<DysonCustomMcpIncludeMode, string>.AsError("includeMode must be \"Include\" or \"Discover\".");
    }

    private static async Task<VoidResult<string>> PatchAsync(
        string workRoot,
        string serverId,
        Action<JsonObject> patch,
        CancellationToken cancellationToken)
    {
        var idCheck = ValidateServerId(serverId);
        if (idCheck.IsError)
            return idCheck;

        var path = GetServerPath(workRoot, serverId.Trim());
        var read = await ReadTextAsync(path, cancellationToken).ConfigureAwait(false);
        if (read.IsError)
        {
            return new VoidResult<string>(
                read.Error.StartsWith("File not found:", StringComparison.Ordinal)
                    ? $"MCP server file not found: {serverId.Trim()}.json"
                    : $"Failed to read server file: {read.Error}");
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(string.IsNullOrWhiteSpace(read.Value) ? "{}" : read.Value);
        }
        catch (Exception ex)
        {
            return new VoidResult<string>($"Invalid JSON: {ex.Message}");
        }

        if (node is not JsonObject obj)
            return new VoidResult<string>("Server config must be a JSON object.");

        patch(obj);

        return await WriteAsync(
                workRoot,
                serverId.Trim(),
                obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static Result<(string Path, string Text), string> PrepareWrite(
        string workRoot,
        string serverId,
        string rawJson)
    {
        var idCheck = ValidateServerId(serverId);
        if (idCheck.IsError)
            return Result<(string, string), string>.AsError(idCheck.Error);

        var parsed = Parse(workRoot, serverId.Trim(), rawJson);
        if (parsed.IsError)
            return Result<(string, string), string>.AsError(parsed.Error);

        var ensure = EnsureDirectory(workRoot);
        if (ensure.IsError)
            return Result<(string, string), string>.AsError(ensure.Error);

        string toWrite;
        try
        {
            var node = JsonNode.Parse(rawJson) ?? new JsonObject();
            toWrite = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }
        catch
        {
            toWrite = rawJson;
        }

        return Result<(string, string), string>.AsValue((GetServerPath(workRoot, serverId.Trim()), toWrite));
    }

    internal static Result<DysonCustomMcpTransportKind, string> InferTransport(
        string? type,
        string? command,
        string? url)
    {
        if (!string.IsNullOrWhiteSpace(type))
        {
            return type.Trim().ToLowerInvariant() switch
            {
                "stdio" => Result<DysonCustomMcpTransportKind, string>.AsValue(DysonCustomMcpTransportKind.Stdio),
                "sse" => Result<DysonCustomMcpTransportKind, string>.AsValue(DysonCustomMcpTransportKind.HttpSse),
                "http" or "streamablehttp" or "streamable-http" =>
                    Result<DysonCustomMcpTransportKind, string>.AsValue(DysonCustomMcpTransportKind.HttpStreamable),
                "auto" or "autodetect" or "auto-detect" =>
                    Result<DysonCustomMcpTransportKind, string>.AsValue(DysonCustomMcpTransportKind.HttpAutoDetect),
                _ => Result<DysonCustomMcpTransportKind, string>.AsError($"Unknown MCP transport type '{type}'."),
            };
        }

        if (!string.IsNullOrWhiteSpace(command))
            return Result<DysonCustomMcpTransportKind, string>.AsValue(DysonCustomMcpTransportKind.Stdio);

        if (!string.IsNullOrWhiteSpace(url))
            return Result<DysonCustomMcpTransportKind, string>.AsValue(DysonCustomMcpTransportKind.HttpAutoDetect);

        return Result<DysonCustomMcpTransportKind, string>.AsError(
            "Server config must include 'command' (stdio) or 'url' (http), or an explicit 'type'.");
    }

    private static IReadOnlyList<string> ReadStringArray(JsonNode? node)
    {
        if (node is not JsonArray arr)
            return [];

        var list = new List<string>();
        foreach (var item in arr)
        {
            if (item is null)
                continue;
            list.Add(item.GetValue<string>() ?? item.ToJsonString());
        }

        return list;
    }

    private static Dictionary<string, string> ReadStringMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not JsonObject obj)
            return map;

        foreach (var (key, value) in obj)
        {
            if (value is null)
                continue;
            map[key] = value.GetValueKind() == JsonValueKind.String
                ? value.GetValue<string>() ?? ""
                : value.ToJsonString();
        }

        return map;
    }
}
