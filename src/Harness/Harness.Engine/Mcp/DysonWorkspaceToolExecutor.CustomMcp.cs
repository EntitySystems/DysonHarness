using System.Text.Json;
using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// <c>ListCustomMcps</c> / <c>DiscoverCustomMcp</c>. Discovery only queues the server id on the session;
/// <see cref="DysonAgentSession.ApplyPendingCustomMcpDiscovery"/> applies it at the next provider-request boundary,
/// so the tools[] a request carries and the catalog gate in <see cref="ExecuteAsync"/> always agree.
/// Nothing here serializes config, commands, URLs, headers, env, paths or <c>LastError</c>; <c>source</c> and the
/// extension-authored <c>note</c> are the only additions for extension servers.
/// </summary>
public sealed partial class DysonWorkspaceToolExecutor
{
    private DysonToolCallResult ListCustomMcps(DysonToolCall call)
    {
        var host = _session.Config.CustomMcpHost;
        if (host is null)
            return Error(call, "Custom MCP is not available in this session.");

        var rows = new JsonArray();
        foreach (var s in host.GetStatuses()
                     .Where(s => DysonCustomMcpConfigLoader.ValidateServerId(s.ServerId).IsSuccess))
        {
            var row = new JsonObject
            {
                ["name"] = s.ServerId,
                ["includeMode"] = s.IncludeMode.ToString(),
                ["state"] = s.State.ToString(),
                ["toolCount"] = s.ToolCount,
                ["discovered"] = _session.IsCustomMcpDiscovered(s.ServerId),
                ["source"] = s.ExtensionId is null ? "file" : $"extension:{s.ExtensionId}",
            };
            if (s.Note is not null)
                row["note"] = s.Note;
            rows.Add(row);
        }

        return Ok(call, new JsonObject { ["mcpActive"] = host.McpActive, ["servers"] = rows }.ToJsonString());
    }

    private DysonToolCallResult DiscoverCustomMcp(DysonToolCall call)
    {
        string? raw = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("mcpName", out var prop)
                && prop.ValueKind == JsonValueKind.String)
                raw = prop.GetString();
        }
        catch (JsonException)
        {
            return Error(call, "DiscoverCustomMcp: invalid JSON arguments.");
        }

        if (raw is null)
            return Error(call, "DiscoverCustomMcp: mcpName must be a string. Call ListCustomMcps.");

        var idCheck = DysonCustomMcpConfigLoader.ValidateServerId(raw);
        if (idCheck.IsError)
            return Error(call, $"DiscoverCustomMcp: {idCheck.Error}");

        var host = _session.Config.CustomMcpHost;
        if (host is null)
            return Error(call, "Custom MCP is not available in this session.");

        var id = raw.Trim();
        var listed = host.GetServerTools(id);
        if (listed.IsError)
            return Error(call, listed.Error);

        var include = host.GetStatuses().Any(s =>
            string.Equals(s.ServerId, id, StringComparison.Ordinal)
            && s.IncludeMode == DysonCustomMcpIncludeMode.Include);

        // Repeat / Include: nothing to queue, so no dirty flag and no prompt-cache bump.
        var added = !include && _session.RequestCustomMcpDiscovery(id);

        var denied = DysonSessionToolsetBuilder.ResolveDisabledTools(
            _session.Config, _session.Mode, _session.ResolveModelSlugId());
        var tools = new JsonArray();
        foreach (var tool in listed.Value.Where(t => !denied.Contains(t.Name)))
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = ParseSchema(tool.InputSchemaJson),
            });
        }

        var result = new JsonObject
        {
            ["name"] = id,
            ["includeMode"] = (include ? DysonCustomMcpIncludeMode.Include : DysonCustomMcpIncludeMode.Discover).ToString(),
            ["added"] = added,
            ["availableFrom"] = include || _session.DiscoveredCustomMcpServerIds.Contains(id) ? "now" : "next model round",
            ["tools"] = tools,
        };
        if (include)
            result["note"] = "Already in your catalog.";

        return Ok(call, result.ToJsonString());
    }

    private static JsonNode? ParseSchema(string schemaJson)
    {
        try
        {
            return JsonNode.Parse(schemaJson);
        }
        catch (JsonException)
        {
            return new JsonObject { ["type"] = "object" };
        }
    }

    /// <summary>
    /// Hint for a catalog miss on a Discover-mode custom tool this session has not discovered
    /// (null when the name is not a custom tool, or its server is Include / already discovered).
    /// </summary>
    private string? CustomMcpDiscoveryHint(string toolName)
    {
        var host = _session.Config.CustomMcpHost;
        if (host is null || !host.ToolMap.TryResolve(toolName, out var serverId, out _))
            return null;

        var discover = host.GetStatuses().Any(s =>
            string.Equals(s.ServerId, serverId, StringComparison.Ordinal)
            && s.IncludeMode == DysonCustomMcpIncludeMode.Discover);
        if (!discover || _session.DiscoveredCustomMcpServerIds.Contains(serverId))
            return null;

        return $" Call DiscoverCustomMcp(mcpName: \"{serverId}\") first; its tools appear on the next model round.";
    }
}
