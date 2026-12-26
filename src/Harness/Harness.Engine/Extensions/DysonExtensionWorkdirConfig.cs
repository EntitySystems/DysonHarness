using System.Text.Json;
using System.Text.Json.Nodes;

namespace DysonHarness;

/// <summary>
/// Per-work-directory extension enablement in <c>work_directory_configurations.ConfigJson</c>:
/// <c>"extensions": { "gortex": { "enabled": true, "includeMode": "Discover" } }</c>. Fail-closed parsing;
/// every other key (<c>mcpActive</c>, <c>forkWorktree</c>, …) is preserved.
/// </summary>
public static class DysonExtensionWorkdirConfig
{
    public const string ExtensionsKey = "extensions";

    /// <summary>Only JSON <c>true</c> enables; only the exact string <c>"Include"</c> includes (plan 554 strictness).</summary>
    public static (bool Enabled, DysonCustomMcpIncludeMode IncludeMode) TryGet(JsonNode? config, string extensionId)
    {
        var entry = (config as JsonObject)?[ExtensionsKey] is JsonObject extensions ? extensions[extensionId] as JsonObject : null;
        if (entry is null)
            return (false, DysonCustomMcpIncludeMode.Discover);

        var enabled = entry["enabled"]?.GetValueKind() == JsonValueKind.True;
        var modeNode = entry["includeMode"];
        var include = modeNode?.GetValueKind() == JsonValueKind.String
            && string.Equals(modeNode.GetValue<string>(), nameof(DysonCustomMcpIncludeMode.Include), StringComparison.Ordinal);
        return (enabled, include ? DysonCustomMcpIncludeMode.Include : DysonCustomMcpIncludeMode.Discover);
    }

    /// <summary>Returns a copy of <paramref name="config"/> with this extension's entry set.</summary>
    public static JsonObject With(JsonNode? config, string extensionId, bool enabled, DysonCustomMcpIncludeMode includeMode)
    {
        var obj = config?.DeepClone() as JsonObject ?? DysonWorkDirectoryConfig.CreateDefault();
        if (obj[ExtensionsKey] is not JsonObject extensions)
        {
            extensions = new JsonObject();
            obj[ExtensionsKey] = extensions;
        }

        extensions[extensionId] = new JsonObject
        {
            ["enabled"] = enabled,
            ["includeMode"] = includeMode.ToString(),
        };
        return obj;
    }
}
