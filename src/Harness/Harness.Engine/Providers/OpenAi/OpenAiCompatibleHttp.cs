using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>Shared HTTP helpers for OpenAI-compatible Completions and Responses clients.</summary>
public static class OpenAiCompatibleHttp
{
    public const string DefaultBaseUrl = "https://api.openai.com/v1";

    /// <summary>Start of the transient error for a stream that ended without a terminal signal.</summary>
    internal const string StreamEndedErrorPrefix = "OpenAI stream ended without a completed reply.";

    /// <summary>SSE terminator payload (<c>data: [DONE]</c>).</summary>
    public const string SseDonePayload = "[DONE]";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Normalize provider BaseUrl to an absolute API root (no trailing slash).
    /// If the URL already ends with <c>/vN</c> (e.g. <c>/v1</c>, <c>/v4</c>), keep that version;
    /// otherwise append <c>/v1</c> for OpenAI default compatibility.
    /// </summary>
    public static string NormalizeBaseUrl(string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl.Trim();
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "https://" + raw;
        }

        raw = raw.TrimEnd('/');
        // ChatGPT Codex backend is not an OpenAI /vN root. Appending /v1 would POST …/codex/v1/responses.
        if (raw.Equals(OpenAiCodexClientProfile.InferenceBaseUrl, StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith(OpenAiCodexClientProfile.InferenceBaseUrl + "/", StringComparison.OrdinalIgnoreCase))
        {
            return raw;
        }

        // Keep existing /vN roots (OpenAI /v1, Z.AI /v4, …); only invent /v1 when absent.
        if (!System.Text.RegularExpressions.Regex.IsMatch(
                raw,
                @"/v\d+$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.CultureInvariant))
        {
            raw += "/v1";
        }

        return raw;
    }

    public static void ApplyBearerAuth(HttpRequestMessage request, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
    }

    public static StringContent JsonContent(object body) =>
        new(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");

    public static string PromptCacheKey(Guid persistenceId, int systemPromptGeneration = 0) =>
        persistenceId == Guid.Empty
            ? "dyson:ephemeral"
            : $"dyson:{persistenceId:N}:sp{systemPromptGeneration}";

    /// <summary>
    /// True when the model slug looks like a GPT-5.6+ family that may accept
    /// <c>prompt_cache_options</c> / breakpoints. Prefer omit for everyone else.
    /// </summary>
    public static bool LooksLikeGpt56OrNewer(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return false;

        var s = slug.Trim().ToLowerInvariant();
        // gpt-5.6, gpt-5.7, openai/gpt-5.6-..., etc.
        return System.Text.RegularExpressions.Regex.IsMatch(
            s,
            @"gpt-5\.(?:[6-9]|\d{2,})\b",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Direct OpenAI GPT-5.6+ only. Managed/CLIProxy rejects <c>prompt_cache_options</c>.
    /// </summary>
    public static bool SupportsExplicitPromptCache(OpenAiCompatibleAgentProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return LooksLikeGpt56OrNewer(provider.Slug)
            && string.IsNullOrWhiteSpace(provider.ManagedSource);
    }

    /// <summary>
    /// True when Responses <c>store</c> + <c>previous_response_id</c> tool-loop chaining is reliable.
    /// Managed/CLIProxy returns response ids without retaining function_call items — use local replay.
    /// </summary>
    public static bool SupportsResponsesServerChaining(OpenAiCompatibleAgentProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return string.IsNullOrWhiteSpace(provider.ManagedSource);
    }

    /// <summary>
    /// Exact Responses 400 when <c>function_call_output</c> has no matching stored <c>function_call</c>.
    /// </summary>
    public static bool IsMissingToolCallForOutputError(string? error)
    {
        if (string.IsNullOrEmpty(error))
            return false;

        return error.Contains("No tool call found for function call output", StringComparison.Ordinal);
    }

    /// <summary>
    /// Provider rejected the request as over the model window (OpenAI <c>context_length_exceeded</c>,
    /// Anthropic "prompt is too long", xAI "maximum prompt length", and similar wording).
    /// </summary>
    public static bool IsContextLengthError(string? error)
    {
        if (string.IsNullOrEmpty(error))
            return false;

        return error.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
               || error.Contains("context length", StringComparison.OrdinalIgnoreCase)
               || error.Contains("context window", StringComparison.OrdinalIgnoreCase)
               || error.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
               || error.Contains("maximum prompt length", StringComparison.OrdinalIgnoreCase)
               || error.Contains("too many tokens", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a 3-digit HTTP status from an <c>OpenAI API NNN</c> error prefix.
    /// The digit run must be exactly three characters (or followed by a non-digit).
    /// </summary>
    public static bool TryGetHttpStatus(string? error, out int code)
    {
        code = 0;
        if (string.IsNullOrEmpty(error))
            return false;

        const string apiPrefix = "OpenAI API ";
        if (!error.StartsWith(apiPrefix, StringComparison.Ordinal))
            return false;

        var rest = error.AsSpan(apiPrefix.Length);
        if (rest.Length >= 3
            && char.IsDigit(rest[0])
            && char.IsDigit(rest[1])
            && char.IsDigit(rest[2])
            && (rest.Length == 3 || !char.IsDigit(rest[3])))
        {
            code = (rest[0] - '0') * 100 + (rest[1] - '0') * 10 + (rest[2] - '0');
            return true;
        }

        return false;
    }

    /// <summary>True when the error is an <c>OpenAI API 429</c> status.</summary>
    public static bool IsRateLimitError(string? error) =>
        TryGetHttpStatus(error, out var code) && code == 429;

    internal const int HttpErrorBodyMaxChars = 32_768;

    /// <summary>
    /// Completions/Responses HTTP error string: <c>OpenAI API {status} {reason}: {body}</c>,
    /// body clipped at <see cref="HttpErrorBodyMaxChars"/>.
    /// </summary>
    public static string FormatApiHttpError(int statusCode, string? reasonPhrase, string? body)
    {
        var text = body ?? "";
        var snippet = text.Length > HttpErrorBodyMaxChars ? text[..HttpErrorBodyMaxChars] + "…" : text;
        return $"OpenAI API {statusCode} {reasonPhrase}: {snippet}";
    }

    /// <summary>
    /// True when an OpenAI stream/endpoint error should auto-retry on a fresh request.
    /// Retries 5xx, 429, transport, stream read, incomplete SSE, and Responses stream errors.
    /// Other 4xx (including 401/403) and cancellations are not retried.
    /// </summary>
    public static bool IsTransientServerError(string? error)
    {
        if (string.IsNullOrEmpty(error))
            return false;

        if (error.Contains("cancelled", StringComparison.Ordinal))
            return false;

        // xAI plan quota: a 429 that retrying cannot fix (see XaiGrokRequestHandler).
        if (error.Contains("free-usage-exhausted", StringComparison.Ordinal))
            return false;

        const string apiPrefix = "OpenAI API ";
        if (error.StartsWith(apiPrefix, StringComparison.Ordinal))
        {
            if (TryGetHttpStatus(error, out var code))
                return code is >= 500 or 429;

            var rest = error.AsSpan(apiPrefix.Length);
            return rest.StartsWith("HTTP error", StringComparison.Ordinal)
                || rest.StartsWith("stream read failed", StringComparison.Ordinal)
                || rest.StartsWith("request failed", StringComparison.Ordinal)
                || rest.StartsWith("returned a non-object", StringComparison.Ordinal);
        }

        // SendJsonAsync uses this wording (not the "OpenAI API …" prefix).
        if (error.StartsWith("Invalid JSON from OpenAI API", StringComparison.Ordinal))
            return true;

        if (error.StartsWith("OpenAI Responses stream error", StringComparison.Ordinal))
            return true;

        if (error.StartsWith(StreamEndedErrorPrefix, StringComparison.Ordinal))
            return true;

        return false;
    }

    /// <summary>
    /// Usable Responses <c>call_id</c> for <c>function_call_output</c>: must be <c>call_…</c>-style,
    /// never item <c>id</c> (<c>fc_…</c>) or a Guid fallback.
    /// </summary>
    public static bool IsUsableResponsesCallId(string? callId)
    {
        if (string.IsNullOrWhiteSpace(callId))
            return false;

        var id = callId.Trim();
        if (id.StartsWith("fc_", StringComparison.OrdinalIgnoreCase))
            return false;

        return !Guid.TryParse(id, out _);
    }

    /// <summary>
    /// Builds OpenAI <c>tools[]</c> from the MCP catalog with required harness <c>stage</c> on every schema.
    /// Stable sort by tool name.
    /// </summary>
    public static JsonArray BuildToolsArray(DysonMcpPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);

        var tools = new JsonArray();
        foreach (var tool in pipeline.Tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var parameters = InjectStageIntoSchema(tool.InputSchemaJson);
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = parameters,
                },
            });
        }

        return tools;
    }

    /// <summary>Responses API tools use a flat function shape (name/description/parameters at top level).</summary>
    public static JsonArray BuildResponsesToolsArray(DysonMcpPipeline pipeline)
    {
        ArgumentNullException.ThrowIfNull(pipeline);

        var tools = new JsonArray();
        foreach (var tool in pipeline.Tools.Values.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            var parameters = InjectStageIntoSchema(tool.InputSchemaJson);
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["parameters"] = parameters,
            });
        }

        return tools;
    }

    public static JsonObject InjectStageIntoSchema(string inputSchemaJson)
    {
        JsonObject parameters;
        try
        {
            var node = JsonNode.Parse(
                string.IsNullOrWhiteSpace(inputSchemaJson) ? "{}" : inputSchemaJson);
            parameters = node as JsonObject ?? new JsonObject { ["type"] = "object" };
        }
        catch (JsonException)
        {
            parameters = new JsonObject { ["type"] = "object" };
        }

        if (parameters["type"] is null)
            parameters["type"] = "object";

        var properties = parameters["properties"] as JsonObject ?? new JsonObject();
        parameters["properties"] = properties;

        properties["stage"] = new JsonObject
        {
            ["type"] = "integer",
            ["description"] =
                "Harness execution stage (required). Same-stage calls run concurrently; " +
                "ascending stage order is a barrier between groups.",
        };

        var required = parameters["required"] as JsonArray ?? [];
        var hasStage = required.Any(n =>
            n is JsonValue v
            && v.TryGetValue<string>(out var s)
            && string.Equals(s, "stage", StringComparison.Ordinal));

        if (!hasStage)
            required.Add("stage");

        parameters["required"] = required;
        return parameters;
    }

    public static async Task<Result<JsonObject, string>> SendJsonAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        string? apiKey,
        JsonObject body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(body);

        try
        {
            using var request = new HttpRequestMessage(method, url)
            {
                Content = new StringContent(body.ToJsonString(JsonOptions), Encoding.UTF8, "application/json"),
            };
            ApplyBearerAuth(request, apiKey);

            using var response = await http
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return Result<JsonObject, string>.AsError(
                    FormatApiHttpError((int)response.StatusCode, response.ReasonPhrase, text));
            }

            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                return Result<JsonObject, string>.AsError($"Invalid JSON from OpenAI API: {ex.Message}");
            }

            if (parsed is not JsonObject obj)
                return Result<JsonObject, string>.AsError("OpenAI API returned a non-object JSON payload.");

            return Result<JsonObject, string>.AsValue(obj);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Result<JsonObject, string>.AsError("OpenAI API request was cancelled.");
        }
        catch (HttpRequestException ex)
        {
            return Result<JsonObject, string>.AsError($"OpenAI API HTTP error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return Result<JsonObject, string>.AsError($"OpenAI API request failed: {ex.Message}");
        }
    }

    public static (int Stage, string ArgsWithoutStage) SplitStageFromArguments(string? argumentsJson)
    {
        var stage = 0;
        try
        {
            var node = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (node is not JsonObject obj)
                return (0, argumentsJson ?? "{}");

            if (obj["stage"] is JsonValue stageVal)
            {
                if (stageVal.TryGetValue<int>(out var i))
                    stage = i;
                else if (stageVal.TryGetValue<long>(out var l))
                    stage = (int)l;
                else if (int.TryParse(stageVal.ToString(), out var parsed))
                    stage = parsed;
            }

            obj.Remove("stage");
            return (stage, obj.ToJsonString(JsonOptions));
        }
        catch (JsonException)
        {
            return (0, string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
    }

    /// <summary>
    /// Why a model round stopped before the model finished, or null when it finished. <paramref name="finishReason"/> is the
    /// terminal signal the client saw: Completions <c>finish_reason</c> (or <c>done</c> after <c>[DONE]</c>), Responses
    /// <c>completed</c> / the <c>response.incomplete</c> reason, or null/empty when the stream simply ended (a cut connection
    /// or proxy timeout). Any other finish reason (stop, tool_calls, content_filter, ...) counts as finished.
    /// </summary>
    internal static string? DescribeIncompleteStream(string? finishReason) => finishReason switch
    {
        null or "" => "the stream ended before the model finished",
        "length" or "max_tokens" or "max_output_tokens" => "the model reached its output-token limit",
        "incomplete" => "the server marked the response incomplete",
        _ => null,
    };

    /// <summary>Known finish signals pass through; anything else (or none) is <c>unknown</c>, so logs never carry raw provider strings.</summary>
    internal static string NormalizeFinishReason(string? finishReason) => finishReason switch
    {
        "stop" or "length" or "max_tokens" or "max_output_tokens" or "tool_calls" or "function_call"
            or "content_filter" or "completed" or "incomplete" or "done" => finishReason,
        _ => "unknown",
    };

    /// <summary>
    /// Error for a stream that ended with no terminal signal and nothing the harness can act on (no tool call).
    /// Starts with the transient prefix so <see cref="IsTransientServerError"/> retries it. Null otherwise: a round that
    /// hit the output limit keeps its (truncated) text, and a round with tool calls carries them on to the scheduler.
    /// </summary>
    internal static string? StreamEndedError(string? finishReason, int toolCallCount, int charsReceived) =>
        string.IsNullOrEmpty(finishReason) && toolCallCount == 0
            ? $"{StreamEndedErrorPrefix} ({DescribeIncompleteStream(finishReason)}; {charsReceived} chars received)"
            : null;

    /// <summary>
    /// One tool call from streamed or parsed arguments: stage split out of the JSON. When the round was cut off
    /// (<paramref name="incompleteReason"/> non-null) and the arguments are not a complete JSON object, the call carries
    /// <see cref="DysonToolCall.ArgumentsError"/> (never run) and empty <c>{}</c> arguments, so a half-written payload
    /// is not replayed to the model. Complete calls in a cut round run normally.
    /// </summary>
    internal static DysonToolCall BuildToolCall(string callId, string toolName, string? arguments, string? incompleteReason = null)
    {
        if (incompleteReason is not null && !IsJsonObject(arguments))
        {
            return new DysonToolCall
            {
                CallId = callId,
                ToolName = toolName,
                Stage = 0,
                ArgumentsError = FormatCutOffArgumentsError(toolName, arguments?.Length ?? 0, incompleteReason),
            };
        }

        var (stage, argsClean) = SplitStageFromArguments(arguments);
        return new DysonToolCall
        {
            CallId = callId,
            ToolName = toolName,
            Stage = stage,
            ArgumentsJson = argsClean,
        };
    }

    internal static string FormatCutOffArgumentsError(string toolName, int charsReceived, string incompleteReason)
    {
        var hint = toolName is "SubmitMetaPlan" or "EditMetaPlan"
            ? "Submit a short skeleton with SubmitMetaPlan, then grow it with EditMetaPlan edits[] (a few sections per call)."
            : "Retry with a much smaller payload; split large content across several calls.";
        return $"{toolName}: the call was not run. Its arguments were cut off at {charsReceived} chars because {incompleteReason}. {hint}";
    }

    private static bool IsJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return true; // empty arguments mean {}

        try
        {
            return JsonNode.Parse(json) is JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string? FormatUsageCacheHint(JsonObject response)
    {
        var usage = response["usage"] as JsonObject;
        if (usage is null)
            return null;

        var promptDetails = usage["prompt_tokens_details"] as JsonObject
            ?? usage["input_tokens_details"] as JsonObject;

        var cached = promptDetails?["cached_tokens"]?.GetValue<int?>()
            ?? usage["cached_tokens"]?.GetValue<int?>();

        var cacheWrite = promptDetails?["cache_write_tokens"]?.GetValue<int?>()
            ?? usage["cache_write_tokens"]?.GetValue<int?>();

        if (cached is null && cacheWrite is null)
            return null;

        return $"usage cache: cached_tokens={cached?.ToString() ?? "—"} cache_write_tokens={cacheWrite?.ToString() ?? "—"}";
    }

    /// <summary>
    /// Reads Completions <c>prompt_tokens</c> or Responses <c>input_tokens</c> from usage when present.
    /// </summary>
    public static int? TryParsePromptTokens(JsonObject response)
    {
        var usage = response["usage"] as JsonObject;
        if (usage is null)
            return null;

        return usage["prompt_tokens"]?.GetValue<int?>()
               ?? usage["input_tokens"]?.GetValue<int?>();
    }

    /// <summary>
    /// Parses Completions/Responses/Anthropic-style token usage. Missing numbers store as 0.
    /// Returns false when the payload has no <c>usage</c> object.
    /// </summary>
    public static bool TryParseUsage(JsonObject? response, out DysonParsedUsage usage)
    {
        usage = new DysonParsedUsage();
        var usageObj = response?["usage"] as JsonObject;
        if (usageObj is null)
            return false;

        var promptDetails = usageObj["prompt_tokens_details"] as JsonObject
            ?? usageObj["input_tokens_details"] as JsonObject;
        var outputDetails = usageObj["completion_tokens_details"] as JsonObject
            ?? usageObj["output_tokens_details"] as JsonObject;

        var input = FirstToken(usageObj, "prompt_tokens", "input_tokens");
        var write = FirstToken(usageObj, "completion_tokens", "output_tokens");
        var cache = FirstToken(
            (promptDetails, "cached_tokens"),
            (promptDetails, "cache_read_input_tokens"),
            (usageObj, "cached_tokens"),
            (usageObj, "cache_read_input_tokens"));
        var cacheWrite = FirstToken(
            (promptDetails, "cache_write_tokens"),
            (promptDetails, "cache_creation_input_tokens"),
            (usageObj, "cache_write_tokens"),
            (usageObj, "cache_creation_input_tokens"));
        var outputCache = FirstToken(
            (outputDetails, "cached_tokens"),
            (outputDetails, "cache_read_output_tokens"),
            (usageObj, "cache_read_output_tokens"),
            (usageObj, "output_cached_tokens"));

        usage = new DysonParsedUsage
        {
            InputTokens = input,
            CacheTokens = cache,
            WriteTokens = write,
            CacheWriteTokens = cacheWrite,
            InputTokensAfterCache = Math.Max(0, input - cache),
            WriteTokensAfterCache = outputCache > 0 ? Math.Max(0, write - outputCache) : write,
        };
        return true;
    }

    private static int FirstToken(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetPropertyValue(name, out var node) && node is not null)
                return ReadTokenCount(node);
        }

        return 0;
    }

    private static int FirstToken(params (JsonObject? Obj, string Name)[] candidates)
    {
        foreach (var (obj, name) in candidates)
        {
            if (obj is not null && obj.TryGetPropertyValue(name, out var node) && node is not null)
                return ReadTokenCount(node);
        }

        return 0;
    }

    internal static int ReadTokenCount(JsonNode? node)
    {
        if (node is not JsonValue value)
            return 0;

        try
        {
            if (value.TryGetValue(out int i))
                return i < 0 ? 0 : i;
            if (value.TryGetValue(out long l))
                return l <= 0 ? 0 : (l > int.MaxValue ? int.MaxValue : (int)l);
            if (value.TryGetValue(out double d))
            {
                if (double.IsNaN(d) || d <= 0)
                    return 0;
                return d >= int.MaxValue ? int.MaxValue : (int)d;
            }

            if (value.TryGetValue(out string? s)
                && int.TryParse(s, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed < 0 ? 0 : parsed;
            }
        }
        catch (InvalidOperationException)
        {
            return 0;
        }

        return 0;
    }

    /// <summary>
    /// POST JSON and read Server-Sent Events <c>data:</c> payloads until <c>[DONE]</c> or EOF.
    /// Yields each JSON payload string; first item may be an error Result. A <c>[DONE]</c> line is yielded
    /// last as <see cref="SseDonePayload"/> so callers can tell a finished stream from one that was cut.
    /// Clients must skip it when parsing payloads.
    /// </summary>
    public static async IAsyncEnumerable<Result<string, string>> ReadSseJsonPayloadsAsync(
        HttpClient http,
        HttpMethod method,
        string url,
        string? apiKey,
        JsonObject body,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(body);

        string? startError = null;
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(method, url)
            {
                Content = new StringContent(body.ToJsonString(JsonOptions), Encoding.UTF8, "application/json"),
            };
            ApplyBearerAuth(request, apiKey);

            response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            startError = "OpenAI API request was cancelled.";
        }
        catch (HttpRequestException ex)
        {
            startError = $"OpenAI API HTTP error: {ex.Message}";
        }
        catch (Exception ex)
        {
            startError = $"OpenAI API request failed: {ex.Message}";
        }

        if (startError is not null || response is null)
        {
            yield return Result<string, string>.AsError(startError ?? "OpenAI API request failed.");
            yield break;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errorText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                yield return Result<string, string>.AsError(
                    FormatApiHttpError((int)response.StatusCode, response.ReasonPhrase, errorText));
                yield break;
            }

            await using var stream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            using var reader = new StreamReader(stream);

            while (true)
            {
                string? line;
                string? readError = null;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    readError = "OpenAI API stream was cancelled.";
                    line = null;
                }
                catch (IOException ex)
                {
                    readError = $"OpenAI API stream read failed: {ex.Message}";
                    line = null;
                }

                if (readError is not null)
                {
                    yield return Result<string, string>.AsError(readError);
                    yield break;
                }

                if (line is null)
                    break;

                if (line.Length == 0)
                    continue;

                // SSE comments / event names / id fields — ignore non-data lines.
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                    continue;

                var payload = line.Length > 5 ? line[5..].TrimStart() : "";
                if (payload.Length == 0)
                    continue;

                if (string.Equals(payload, SseDonePayload, StringComparison.Ordinal))
                {
                    yield return Result<string, string>.AsValue(SseDonePayload);
                    break;
                }

                yield return Result<string, string>.AsValue(payload);
            }
        }
    }
}
