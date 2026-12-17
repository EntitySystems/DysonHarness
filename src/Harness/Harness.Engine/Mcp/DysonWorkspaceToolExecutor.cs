using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using ImageMagick;

namespace DysonHarness;

/// <summary>
/// Executes workspace-scoped MCP tools against a work directory root, plus RenameSession,
/// GetDateTime, GetOpenRulesConfig, InitializeOpenRules, WaitForSeconds, ShellExecute, long-running shell tools, subagent spawn/list/report tools,
/// inter-agent events / AskQuestion / PromptUserDialog, session todo CRUD, task completion tools, ResumeCurrentTask,
/// ExpandThoughtProcess / StartNewTurn / DropTurnContext / RestoreTurnContext, in-process web search/fetch tools,
/// <c>JsonDynamicStructuredLanguageToolchain</c>, browser control tools
/// (when <see cref="DysonAgentSessionConfig.BrowserControl"/> is set), and custom MCP tools
/// (when <see cref="DysonAgentSessionConfig.CustomMcpHost"/> is set and active), and explicitly
/// granted managed plugin MCP tools (when <see cref="DysonAgentSessionConfig.PluginMcpHost"/> is set).
/// Other catalog tools return a not-implemented stub result.
/// </summary>
public sealed partial class DysonWorkspaceToolExecutor
{
    private readonly DysonAgentSession _session;
    private readonly IDysonWorkspaceFileSystem _fs;
    private readonly Guid _workDirectoryId;
    private readonly HttpClient _http;
    private readonly IDysonSessionRepository? _store;

    public DysonWorkspaceToolExecutor(
        DysonAgentSession session,
        IDysonWorkspaceFileSystem workspaceFileSystem,
        HttpClient http,
        IDysonSessionRepository? store = null,
        Guid workDirectoryId = default,
        IDysonPlanRepository? plans = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _fs = workspaceFileSystem ?? throw new ArgumentNullException(nameof(workspaceFileSystem));
        if (!_fs.IsInitialized)
            throw new ArgumentException("Workspace filesystem must be initialized.", nameof(workspaceFileSystem));
        _workDirectoryId = workDirectoryId;
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _store = store;
        _plans = plans;
    }

    private string WorkRoot => _fs.NativeRootPath;

    // Models sometimes prefix a catalog name (submit_SubmitMetaPlan, option_ReadFile,
    // mcp__black_scissors__submit_SubmitMetaPlan). Exact keys (custom server__tool) win first.
    [GeneratedRegex(@"^(?:mcp__.+?__)?[a-z]+_(?<n>[A-Z]\w*)$", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedCatalogToolName();

    /// <summary>
    /// Exact catalog key, else the captured suffix when that suffix is a catalog key.
    /// Null when the name should stay as given (no prefix shape, or suffix not in the catalog).
    /// The provider loop also records the resolved call so history replays the bare name.
    /// </summary>
    internal static DysonToolCall? TryResolvePrefixedToolName(
        DysonToolCall call,
        IReadOnlyDictionary<string, DysonMcpTool> tools)
    {
        if (tools.ContainsKey(call.ToolName))
            return null;

        var match = PrefixedCatalogToolName().Match(call.ToolName);
        if (!match.Success)
            return null;

        var bare = match.Groups["n"].Value;
        if (!tools.ContainsKey(bare))
            return null;

        return new DysonToolCall
        {
            CallId = call.CallId,
            ToolName = bare,
            Stage = call.Stage,
            ArgumentsJson = call.ArgumentsJson,
            ArgumentsError = call.ArgumentsError,
        };
    }

    /// <summary>
    /// Catalog-miss hint: a key equal ignoring case, or equal ignoring case to the suffix after the last '_' or '__'.
    /// </summary>
    private string? CatalogMissHint(string toolName)
    {
        // Tools is a plain Dictionary that custom/plugin MCP refresh mutates: snapshot, and skip the hint on a race.
        string[] keys;
        try
        {
            keys = [.. _session.McpPipeline.Tools.Keys];
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        foreach (var key in keys)
        {
            if (string.Equals(key, toolName, StringComparison.OrdinalIgnoreCase))
                return $" Did you mean '{key}'?";
        }

        var separator = toolName.LastIndexOf("__", StringComparison.Ordinal);
        var suffixStart = separator >= 0
            ? separator + 2
            : toolName.LastIndexOf('_') + 1;
        if (suffixStart <= 0 || suffixStart >= toolName.Length)
            return null;

        var suffix = toolName[suffixStart..];
        foreach (var key in keys)
        {
            if (string.Equals(key, suffix, StringComparison.OrdinalIgnoreCase))
                return $" Did you mean '{key}'?";
        }

        return null;
    }

    public async Task<DysonToolCallResult> ExecuteAsync(
        DysonToolCall call,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);

        var resolved = TryResolvePrefixedToolName(call, _session.McpPipeline.Tools);
        if (resolved is not null)
            call = resolved;

        // These names are absent from every catalog except Meta Agent, so the catalog
        // gate below would hide the mode error the caller is required to see.
        if (call.ToolName is "WriteTempFile" or "ReadTempFile"
            && !string.Equals(_session.Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase))
        {
            return Error(call, $"{call.ToolName} is only available in Meta Agent mode.");
        }

        if (!_session.McpPipeline.Tools.ContainsKey(call.ToolName))
        {
            return Error(
                call,
                $"Tool '{call.ToolName}' is not available in this session's catalog " +
                "(disabled by agent-mode policy or structural gate)." +
                CatalogMissHint(call.ToolName) +
                CustomMcpDiscoveryHint(call.ToolName));
        }

        try
        {
            var pluginHost = _session.Config.PluginMcpHost;
            if (pluginHost is not null && pluginHost.IsPluginTool(call.ToolName))
                return await ExecutePluginMcpToolAsync(call, pluginHost, cancellationToken).ConfigureAwait(false);

            var customHost = _session.Config.CustomMcpHost;
            if (customHost is not null && customHost.IsCustomTool(call.ToolName))
                return await ExecuteCustomMcpToolAsync(call, customHost, cancellationToken).ConfigureAwait(false);

            return call.ToolName switch
            {
                "ListCustomMcps" => ListCustomMcps(call),
                "DiscoverCustomMcp" => DiscoverCustomMcp(call),
                "RenameSession" => await RenameSessionAsync(call, cancellationToken).ConfigureAwait(false),
                "GetDateTime" => await GetDateTimeAsync(call, cancellationToken).ConfigureAwait(false),
                "GetOpenRulesConfig" => await GetOpenRulesConfigAsync(call, cancellationToken).ConfigureAwait(false),
                "InitializeOpenRules" => await InitializeOpenRulesAsync(call, cancellationToken).ConfigureAwait(false),
                "SubmitPlan" => await SubmitPlanAsync(call, cancellationToken).ConfigureAwait(false),
                "StartSubagent" => await StartSubagentAsync(call, cancellationToken).ConfigureAwait(false),
                "ListSubagents" => await ListSubagentsAsync(call, cancellationToken).ConfigureAwait(false),
                "StartAsyncMetaAgentDrone" => await StartAsyncMetaAgentDroneAsync(call, cancellationToken).ConfigureAwait(false),
                "StartAsyncExploreAgent" => await StartAsyncExploreAgentAsync(call, cancellationToken).ConfigureAwait(false),
                "StartAsyncBugReviewAgent" => await StartAsyncReadOnlyAgentAsync(call, DysonAgentModes.BugReview, cancellationToken).ConfigureAwait(false),
                "StartAsyncSecurityReviewAgent" => await StartAsyncReadOnlyAgentAsync(call, DysonAgentModes.SecurityReview, cancellationToken).ConfigureAwait(false),
                "ListMetaAgentDrones" => await ListMetaAgentDronesAsync(call, cancellationToken).ConfigureAwait(false),
                "ReadMetaAgentDroneLog" => await ReadMetaAgentDroneLogAsync(call, cancellationToken).ConfigureAwait(false),
                "StopMetaAgentDrone" => await StopMetaAgentDroneAsync(call, cancellationToken).ConfigureAwait(false),
                "MessageMetaAgentDrone" => await MessageMetaAgentDroneAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteMetaAgent" => await DeleteMetaAgentAsync(call, cancellationToken).ConfigureAwait(false),
                "PostConversationMessage" => PostConversationMessage(call),
                "SpeakToUser" => await SpeakToUser(call, cancellationToken).ConfigureAwait(false),
                "MessageMetaSession" => await MessageMetaSession(call).ConfigureAwait(false),
                "MessageVoiceModeSidecar" => await MessageVoiceModeSidecar(call).ConfigureAwait(false),
                "ReadMetaAgentLog" => await ReadMetaAgentLog(call).ConfigureAwait(false),
                "ReadMemory" => await ReadMemory(call, cancellationToken).ConfigureAwait(false),
                "EditMemory" => await EditMemory(call, cancellationToken).ConfigureAwait(false),
                "ListWorkdirs" => await ListWorkdirsAsync(call, cancellationToken).ConfigureAwait(false),
                "OpenWorkdirsPanel" => await OpenWorkdirsPanelAsync(call).ConfigureAwait(false),
                "SwitchWorkdir" => await SwitchWorkdirAsync(call, cancellationToken).ConfigureAwait(false),
                "ListMetaPlans" => await ListMetaPlans(call, cancellationToken).ConfigureAwait(false),
                "OpenMetaPlan" => await OpenMetaPlan(call, cancellationToken).ConfigureAwait(false),
                "PostUserQuestion" => PostUserQuestion(call),
                "ListUserQuestions" => ListUserQuestions(call),
                "UpdateUserQuestion" => await UpdateUserQuestionAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteUserQuestion" => await DeleteUserQuestionAsync(call, cancellationToken).ConfigureAwait(false),
                "RequestSecureData" => RequestSecureData(call),
                "ListSecureDataKeys" => await ListSecureDataKeysAsync(call, cancellationToken).ConfigureAwait(false),
                "WriteSecureDataToFile" => await WriteSecureDataToFileAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteSecureData" => await DeleteSecureDataAsync(call, cancellationToken).ConfigureAwait(false),
                "RemoveTodos" => await RemoveTodosAsync(call, cancellationToken).ConfigureAwait(false),
                "ListPlans" => await ListPlansAsync(call, cancellationToken).ConfigureAwait(false),
                "SetPlanStatus" => await SetPlanStatusAsync(call, cancellationToken).ConfigureAwait(false),
                "BeginBuildPlan" => await BeginBuildPlanAsync(call, cancellationToken).ConfigureAwait(false),
                "DeletePlan" => await DeletePlanAsync(call, cancellationToken).ConfigureAwait(false),
                "ListNotes" => await ListNotesAsync(call, cancellationToken).ConfigureAwait(false),
                "CanCreateNote" => await CanCreateNoteAsync(call, cancellationToken).ConfigureAwait(false),
                "CreateNote" => await CreateNoteAsync(call, cancellationToken).ConfigureAwait(false),
                "UpdateNote" => await UpdateNoteAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteNote" => await DeleteNoteAsync(call, cancellationToken).ConfigureAwait(false),
                "ReadMetaPlan" => await ReadMetaPlanAsync(call, cancellationToken).ConfigureAwait(false),
                "EditMetaPlan" => await EditMetaPlanAsync(call, cancellationToken).ConfigureAwait(false),
                "CreateMetaScratchFile" => await CreateMetaScratchFileAsync(call, cancellationToken).ConfigureAwait(false),
                "ReadMetaScratchFile" => await ReadMetaScratchFileAsync(call, cancellationToken).ConfigureAwait(false),
                "EditMetaScratchFile" => await EditMetaScratchFileAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteMetaScratchFile" => await DeleteMetaScratchFileAsync(call, cancellationToken).ConfigureAwait(false),
                "ListSubagentReports" => await ListSubagentReportsAsync(call, cancellationToken).ConfigureAwait(false),
                "ReadSubagentReport" => await ReadSubagentReportAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteSubagentReport" => await DeleteSubagentReportAsync(call, cancellationToken).ConfigureAwait(false),
                "SubmitMetaPlan" => await SubmitMetaPlanAsync(call, cancellationToken).ConfigureAwait(false),
                "WaitForSubagent" => await WaitForSubagentAsync(call, cancellationToken).ConfigureAwait(false),
                "InspectSubagentLog" => await InspectSubagentLogAsync(call, cancellationToken).ConfigureAwait(false),
                "StopSubagent" => await StopSubagentAsync(call, cancellationToken).ConfigureAwait(false),
                "ChangeSubagentAIModel" => await ChangeSubagentAIModelAsync(call, cancellationToken).ConfigureAwait(false),
                "SubmitSubagentReport" => await SubmitSubagentReportAsync(call, cancellationToken).ConfigureAwait(false),
                "AskQuestion" => await AskQuestionAsync(call, cancellationToken).ConfigureAwait(false),
                "AskQuestionFromParent" => await AskQuestionFromParentAsync(call, cancellationToken).ConfigureAwait(false),
                "PromptUserDialog" => await PromptUserDialogAsync(call, cancellationToken).ConfigureAwait(false),
                "PromptUserDialogFromParent" => await PromptUserDialogFromParentAsync(call, cancellationToken).ConfigureAwait(false),
                "TriggerParentEvent" => await TriggerParentEventAsync(call, cancellationToken).ConfigureAwait(false),
                "RespondToSubagentEvent" => RespondToSubagentEvent(call),
                "TriggerSubagentEvent" => await TriggerSubagentEventAsync(call, cancellationToken).ConfigureAwait(false),
                "CompleteTask" => CompleteTask(call),
                "ConfirmTaskComplete" => ConfirmTaskComplete(call),
                "ContinueWork" => ContinueWork(call),
                "ResumeCurrentTask" => ResumeCurrentTask(call),
                "ExpandThoughtProcess" => ExpandThoughtProcess(call),
                "StartNewTurn" => StartNewTurn(call),
                "DropTurnContext" => await DropTurnContextAsync(call, cancellationToken).ConfigureAwait(false),
                "RestoreTurnContext" => await RestoreTurnContextAsync(call, cancellationToken).ConfigureAwait(false),
                "WaitForSeconds" => await WaitForSecondsAsync(call, cancellationToken).ConfigureAwait(false),
                "JsonDynamicStructuredLanguageToolchain" => await JsonDynamicStructuredLanguageToolchainAsync(call, cancellationToken).ConfigureAwait(false),
                "ListTodos" => await ListTodosAsync(call, cancellationToken).ConfigureAwait(false),
                "CreateTodo" => await CreateTodoAsync(call, cancellationToken).ConfigureAwait(false),
                "UpdateTodo" => await UpdateTodoAsync(call, cancellationToken).ConfigureAwait(false),
                "DeleteTodo" => await DeleteTodoAsync(call, cancellationToken).ConfigureAwait(false),
                "ReadFile" => await ReadFileAsync(call, cancellationToken).ConfigureAwait(false),
                "LoadSkill" => await LoadSkillAsync(call, cancellationToken).ConfigureAwait(false),
                "CreateFile" => await CreateFileAsync(call, cancellationToken).ConfigureAwait(false),
                "WriteTempFile" => await WriteTempFileAsync(call, cancellationToken).ConfigureAwait(false),
                "ReadTempFile" => await ReadTempFileAsync(call, cancellationToken).ConfigureAwait(false),
                "RenderHtmlVisualization" => await RenderHtmlVisualizationAsync(call, cancellationToken).ConfigureAwait(false),
                "RenderA2ui" => await RenderA2uiAsync(call, cancellationToken).ConfigureAwait(false),
                "ActualizeA2UISurface" => ActualizeA2uiSurface(call),
                "ListPipelineRuns" => await ListPipelineRunsAsync(call, cancellationToken).ConfigureAwait(false),
                "GenerateImage" => await GenerateImageAsync(call, cancellationToken).ConfigureAwait(false),
                "WriteFile" => await WriteFileAsync(call, cancellationToken).ConfigureAwait(false),
                "Grep" => await GrepAsync(call, cancellationToken).ConfigureAwait(false),
                "LoadBinary" => await LoadBinaryAsync(call, cancellationToken).ConfigureAwait(false),
                "ConvertImage" => await ConvertImageAsync(call, cancellationToken).ConfigureAwait(false),
                "ListDirectory" => await ListDirectoryAsync(call, cancellationToken).ConfigureAwait(false),
                "CreateDirectory" => await CreateDirectoryAsync(call, cancellationToken).ConfigureAwait(false),
                "ShellExecute" => await ShellExecuteAsync(call, cancellationToken).ConfigureAwait(false),
                "StartLongRunningShell" => await StartLongRunningShellAsync(call, cancellationToken).ConfigureAwait(false),
                "ListLongRunningShells" => ListLongRunningShells(call),
                "ReadLongRunningShellTail" => await ReadLongRunningShellTailAsync(call, cancellationToken).ConfigureAwait(false),
                "AbortLongRunningShell" => await AbortLongRunningShellAsync(call, cancellationToken).ConfigureAwait(false),
                "RequestLongRunningShellCancellation" => await RequestLongRunningShellCancellationAsync(call, cancellationToken).ConfigureAwait(false),
                "LongRunningShellInteract" => await LongRunningShellInteractAsync(call, cancellationToken).ConfigureAwait(false),
                "SubscribeToLongRunningShellCompletion" => SubscribeToLongRunningShellCompletion(call),
                "WaitForLongRunningShellCompletion" => await WaitForLongRunningShellCompletionAsync(call, cancellationToken).ConfigureAwait(false),
                "FreeSearch" => await FreeSearchAsync(call, cancellationToken).ConfigureAwait(false),
                "FreeSearchAdvanced" => await FreeSearchAdvancedAsync(call, cancellationToken).ConfigureAwait(false),
                "SearchWithSynthesis" => await SearchWithSynthesisAsync(call, cancellationToken).ConfigureAwait(false),
                "WebFetch" => await WebFetchAsync(call, cancellationToken).ConfigureAwait(false),
                "FetchGithubReadme" => await FetchGithubReadmeAsync(call, cancellationToken).ConfigureAwait(false),
                "OpenBrowser" or "ListBrowserWindows" or "CloseBrowser" or "ResizeBrowser"
                    or "ListBrowserTabs" or "NewBrowserTab" or "CloseBrowserTab" or "ActivateBrowserTab"
                    or "BrowserNavigate" or "BrowserGoBack" or "BrowserGoForward" or "BrowserReload"
                    or "ClearBrowserCache"
                    or "BrowserClick" or "BrowserType" or "BrowserFill" or "BrowserHover" or "BrowserPressKey"
                    or "BrowserWaitForSelector" or "BrowserWaitForNavigation"
                    or "BrowserExecuteJavaScript" or "BrowserGetHtml" or "BrowserTakeScreenshot"
                    or "BrowserReadConsoleLog" or "BrowserReadNetworkLog"
                    => await ExecuteBrowserToolAsync(call, cancellationToken).ConfigureAwait(false),
                _ => Stub(call),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Error(call, "Tool execution was cancelled.");
        }
        catch (Exception ex)
        {
            return Error(call, $"{call.ToolName} failed: {ex.Message}");
        }
    }

    private async Task<DysonToolCallResult> ExecuteCustomMcpToolAsync(
        DysonToolCall call,
        DysonCustomMcpHost host,
        CancellationToken cancellationToken)
    {
        if (!host.McpActive)
            return Error(call, "Custom MCP is disabled for this work directory.");

        var result = await host
            .CallToolAsync(call.ToolName, call.ArgumentsJson, cancellationToken)
            .ConfigureAwait(false);

        return result.IsError
            ? Error(call, result.Error)
            : Ok(call, result.Value);
    }

    private static async Task<DysonToolCallResult> ExecutePluginMcpToolAsync(
        DysonToolCall call,
        DysonPluginMcpHost host,
        CancellationToken cancellationToken)
    {
        var result = await host
            .InvokeToolAsync(call.ToolName, call.ArgumentsJson, cancellationToken)
            .ConfigureAwait(false);
        return result.IsError
            ? Error(call, result.Error)
            : Ok(call, result.Value);
    }

    private static DysonToolCallResult Stub(DysonToolCall call) =>
        new()
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = false,
            Content = $"{call.ToolName} is not implemented yet.",
        };

    private static DysonToolCallResult Ok(
        DysonToolCall call,
        string content,
        DysonBinaryAttachment? binaryAttachment = null,
        bool endsCurrentTurn = false,
        DysonHtmlVisualization? htmlVisualization = null,
        bool applyContentLimit = true) =>
        new()
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = false,
            Content = applyContentLimit ? DysonToolResultLimits.TruncateContent(content) : content,
            BinaryAttachment = binaryAttachment,
            HtmlVisualization = htmlVisualization,
            EndsCurrentTurn = endsCurrentTurn,
        };

    private static DysonToolCallResult Error(DysonToolCall call, string content) =>
        new()
        {
            CallId = call.CallId,
            ToolName = call.ToolName,
            Stage = call.Stage,
            IsError = true,
            Content = DysonToolResultLimits.TruncateContent(content),
        };

    private async Task<DysonToolCallResult> RenameSessionAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string? title = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (doc.RootElement.TryGetProperty("title", out var titleProp))
                title = titleProp.GetString();
        }
        catch (JsonException)
        {
            return Error(call, "RenameSession: invalid JSON arguments.");
        }

        var rename = await _session.RenameAsync(title ?? "", cancellationToken).ConfigureAwait(false);
        if (rename.IsError)
            return Error(call, rename.Error);

        if (_store is not null && _session.PersistenceId != Guid.Empty)
        {
            var persist = await _store.UpdateSessionMetaAsync(
                new DysonSessionMetaUpdate
                {
                    SessionId = _session.PersistenceId,
                    Title = _session.DisplayTitle,
                },
                cancellationToken).ConfigureAwait(false);

            if (persist.IsError)
                return Error(call, persist.Error);

            var renamedLog = DysonSessionLogPayload.CreateEntry(
                _session.PersistenceId,
                DysonSessionLogKind.SessionRenamed,
                new DysonSessionLogSessionRenamed(_session.DisplayTitle!));

            await _store.AppendLogAsync(renamedLog, cancellationToken).ConfigureAwait(false);
        }

        return Ok(call, $"Renamed session to \"{_session.DisplayTitle}\".");
    }

    private Task<DysonToolCallResult> GetDateTimeAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var timezone = "utc";
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (doc.RootElement.TryGetProperty("timezone", out var tzProp)
                && tzProp.ValueKind == JsonValueKind.String)
            {
                var tz = tzProp.GetString();
                if (string.Equals(tz, "local", StringComparison.OrdinalIgnoreCase))
                    timezone = "local";
                else if (!string.IsNullOrWhiteSpace(tz)
                         && !string.Equals(tz, "utc", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(Error(call, "GetDateTime: timezone must be 'utc' or 'local'."));
            }
        }
        catch (JsonException)
        {
            return Task.FromResult(Error(call, "GetDateTime: invalid JSON arguments."));
        }

        var now = timezone == "local" ? DateTimeOffset.Now : DateTimeOffset.UtcNow;
        var iso = timezone == "utc"
            ? now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
            : now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
        var display = now.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

        var content = $"timezone: {timezone}\ndatetime: {iso}\ndisplay: {display}";
        return Task.FromResult(Ok(call, content));
    }

    private async Task<DysonToolCallResult> GetOpenRulesConfigAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var json = await DysonOpenRules.FormatConfigSummaryJsonAsync(_fs, cancellationToken)
            .ConfigureAwait(false);
        return Ok(call, json);
    }

    private async Task<DysonToolCallResult> InitializeOpenRulesAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = await DysonOpenRules.InitializeOrReadAsync(_fs, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsError)
            return Error(call, result.Error);

        var (json, created) = result.Value;
        if (created)
            await RecordFileChangeAsync("InitializeOpenRules", DysonOpenRules.ManifestFileName, null, json, DysonFileChangeKind.Created, null, cancellationToken).ConfigureAwait(false);

        // Embed file JSON as an object (not a string) for easier agent consumption.
        var payload = "{\"created\":" + (created ? "true" : "false") + ",\"openrules\":" + json + "}";
        return Ok(call, payload);
    }

    private async Task<DysonToolCallResult> SubmitPlanAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(_session.Mode, DysonAgentModes.Plan, StringComparison.OrdinalIgnoreCase))
        {
            return Error(
                call,
                "SubmitPlan is only available in Plan mode. Start a Plan session to publish plan artifacts.");
        }

        string? title;
        string? markdown;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var titleResult = RequireString(doc.RootElement, "title");
            if (titleResult.IsError)
                return Error(call, titleResult.Error);
            title = titleResult.Value;

            var markdownResult = RequireString(doc.RootElement, "markdown");
            if (markdownResult.IsError)
                return Error(call, markdownResult.Error);
            markdown = markdownResult.Value;
        }
        catch (JsonException)
        {
            return Error(call, "SubmitPlan: invalid JSON arguments.");
        }

        if (string.IsNullOrWhiteSpace(markdown))
            return Error(call, "SubmitPlan: markdown must be non-empty.");

        var fm = new DysonFileManager(_fs);
        var written = await fm.WriteNewPlanAsync(title, markdown, cancellationToken).ConfigureAwait(false);
        if (written.IsError)
            return Error(call, written.Error);

        var planPath = written.Value;
        await RecordFileChangeAsync("SubmitPlan", planPath, null, markdown, DysonFileChangeKind.Created, null, cancellationToken).ConfigureAwait(false);
        _session.AppendPlanResultTurn(planPath, title);

        var absResolved = _fs.ResolvePath(planPath);
        var abs = absResolved.IsError ? planPath : absResolved.Value;
        var payload = $$"""
            {
              "planPath": {{JsonSerializer.Serialize(planPath)}},
              "absolutePath": {{JsonSerializer.Serialize(abs)}},
              "title": {{JsonSerializer.Serialize(title.Trim())}}
            }
            """;

        return Ok(call, payload.Trim());
    }

    private async Task<DysonToolCallResult> StartSubagentAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string? agentMode;
        string? task;
        string? context;
        string? modelSlug;
        string? reasoningEffort;
        IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos;
        IReadOnlyList<string>? contextFiles;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var root = doc.RootElement;
            var mode = RequireString(root, "agentMode");
            if (mode.IsError)
                return Error(call, mode.Error);
            var taskResult = RequireString(root, "task");
            if (taskResult.IsError)
                return Error(call, taskResult.Error);

            agentMode = mode.Value;
            task = taskResult.Value;
            context = GetOptionalString(root, "context");
            modelSlug = GetOptionalString(root, "modelSlug");
            reasoningEffort = GetOptionalString(root, "reasoningEffort");

            var todos = TryParseTodoSeedItems(root, "todos");
            if (todos.IsError)
                return Error(call, todos.Error);
            initialTodos = todos.Value;

            var files = TryParseOptionalStringArray(root, "contextFiles");
            if (files.IsError)
                return Error(call, files.Error);
            contextFiles = files.Value;
        }
        catch (JsonException)
        {
            return Error(call, "StartSubagent: invalid JSON arguments.");
        }

        var started = await _session.CreateChildAsync(
                agentMode,
                task,
                context,
                initialTodos,
                modelSlug,
                reasoningEffort,
                contextFiles,
                cancellationToken)
            .ConfigureAwait(false);
        if (started.IsError)
            return Error(call, started.Error);

        var r = started.Value;
        return Ok(call, JsonSerializer.Serialize(new
        {
            subagentId = r.SubagentId,
            persistenceId = r.PersistenceId,
            agentMode = r.AgentMode,
            title = r.Title,
            modelSlug = r.ModelSlug,
            modelLabel = r.ModelLabel,
        }));
    }

    private async Task<DysonToolCallResult> ListSubagentsAsync(
        DysonToolCall call,
        CancellationToken cancellationToken) =>
        Ok(call, await _session.FormatListSubagentsJsonAsync(cancellationToken).ConfigureAwait(false));

    private async Task<DysonToolCallResult> ListTodosAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var listed = await _session.ListTodosAsync(cancellationToken).ConfigureAwait(false);
        if (listed.IsError)
            return Error(call, listed.Error);

        return Ok(call, SerializeTodos(listed.Value));
    }

    private async Task<DysonToolCallResult> CreateTodoAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string displayName;
        string taskCode;
        DysonSessionTodoStatus status;
        IReadOnlyList<string>? comments;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var root = doc.RootElement;
            var name = RequireString(root, "displayName");
            if (name.IsError)
                return Error(call, name.Error);
            var code = RequireString(root, "taskCode");
            if (code.IsError)
                return Error(call, code.Error);

            displayName = name.Value;
            taskCode = code.Value;

            var statusParse = TryParseOptionalTodoStatus(root, "status");
            if (statusParse.IsError)
                return Error(call, statusParse.Error);
            status = statusParse.Value ?? DysonSessionTodoStatus.Pending;

            var commentsParse = TryParseOptionalStringArray(root, "comments");
            if (commentsParse.IsError)
                return Error(call, commentsParse.Error);
            comments = commentsParse.Value;
        }
        catch (JsonException)
        {
            return Error(call, "CreateTodo: invalid JSON arguments.");
        }

        var created = await _session.CreateTodoAsync(
                taskCode,
                displayName,
                status,
                comments,
                cancellationToken)
            .ConfigureAwait(false);
        if (created.IsError)
            return Error(call, created.Error);

        return Ok(call, SerializeTodo(created.Value));
    }

    private async Task<DysonToolCallResult> UpdateTodoAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string taskCode;
        string? displayName;
        DysonSessionTodoStatus? status;
        IReadOnlyList<string>? comments;
        string? appendComment;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var root = doc.RootElement;
            var code = RequireString(root, "taskCode");
            if (code.IsError)
                return Error(call, code.Error);
            taskCode = code.Value;
            displayName = GetOptionalString(root, "displayName");

            var statusParse = TryParseOptionalTodoStatus(root, "status");
            if (statusParse.IsError)
                return Error(call, statusParse.Error);
            status = statusParse.Value;

            var hasComments = root.TryGetProperty("comments", out _);
            comments = null;
            if (hasComments)
            {
                var commentsParse = TryParseOptionalStringArray(root, "comments");
                if (commentsParse.IsError)
                    return Error(call, commentsParse.Error);
                comments = commentsParse.Value ?? [];
            }

            appendComment = GetOptionalString(root, "appendComment");
        }
        catch (JsonException)
        {
            return Error(call, "UpdateTodo: invalid JSON arguments.");
        }

        var updated = await _session.UpdateTodoAsync(
                taskCode,
                displayName,
                status,
                comments,
                appendComment,
                cancellationToken)
            .ConfigureAwait(false);
        if (updated.IsError)
            return Error(call, updated.Error);

        return Ok(call, SerializeTodo(updated.Value));
    }

    private async Task<DysonToolCallResult> DeleteTodoAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string taskCode;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var code = RequireString(doc.RootElement, "taskCode");
            if (code.IsError)
                return Error(call, code.Error);
            taskCode = code.Value;
        }
        catch (JsonException)
        {
            return Error(call, "DeleteTodo: invalid JSON arguments.");
        }

        var deleted = await _session.DeleteTodoAsync(taskCode, cancellationToken).ConfigureAwait(false);
        if (deleted.IsError)
            return Error(call, deleted.Error);

        return Ok(call, $"Deleted todo '{taskCode}'.");
    }

    /// <summary>
    /// Parses optional <paramref name="propertyName"/> array of todo seed objects
    /// (<c>displayName</c>, <c>taskCode</c>, optional <c>status</c>/<c>comments</c>).
    /// </summary>
    public static Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string> TryParseTodoSeedItems(
        JsonElement root,
        string propertyName = "todos")
    {
        if (!root.TryGetProperty(propertyName, out var prop))
            return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsValue(null);

        if (prop.ValueKind == JsonValueKind.Null)
            return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsValue(null);

        if (prop.ValueKind != JsonValueKind.Array)
        {
            return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsError(
                $"Field '{propertyName}' must be an array.");
        }

        var items = new List<DysonSessionTodoReplaceItem>();
        var index = 0;
        foreach (var el in prop.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object)
            {
                return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsError(
                    $"{propertyName}[{index}] must be an object.");
            }

            var displayName = RequireString(el, "displayName");
            if (displayName.IsError)
            {
                return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsError(
                    $"{propertyName}[{index}]: {displayName.Error}");
            }

            var taskCode = RequireString(el, "taskCode");
            if (taskCode.IsError)
            {
                return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsError(
                    $"{propertyName}[{index}]: {taskCode.Error}");
            }

            var statusParse = TryParseOptionalTodoStatus(el, "status");
            if (statusParse.IsError)
            {
                return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsError(
                    $"{propertyName}[{index}]: {statusParse.Error}");
            }

            var commentsParse = TryParseOptionalStringArray(el, "comments");
            if (commentsParse.IsError)
            {
                return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsError(
                    $"{propertyName}[{index}]: {commentsParse.Error}");
            }

            items.Add(new DysonSessionTodoReplaceItem
            {
                DisplayName = displayName.Value,
                TaskCode = taskCode.Value,
                Status = statusParse.Value ?? DysonSessionTodoStatus.Pending,
                Comments = commentsParse.Value,
            });
            index++;
        }

        return Result<IReadOnlyList<DysonSessionTodoReplaceItem>?, string>.AsValue(items);
    }

    private async Task<DysonToolCallResult> WaitForSubagentAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        int subagentId;
        int? timeoutMs;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var id = GetInt(doc.RootElement, "subagentId");
            if (id is null or < 1)
                return Error(call, "WaitForSubagent: subagentId (≥ 1) is required.");
            subagentId = id.Value;
            timeoutMs = GetInt(doc.RootElement, "timeoutMs");
        }
        catch (JsonException)
        {
            return Error(call, "WaitForSubagent: invalid JSON arguments.");
        }

        var waited = await _session.WaitForSubagentAsync(subagentId, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
        return waited.IsError ? Error(call, waited.Error) : Ok(call, waited.Value);
    }

    private Task<DysonToolCallResult> InspectSubagentLogAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        int subagentId;
        int? maxLines;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var id = GetInt(doc.RootElement, "subagentId");
            if (id is null or < 1)
                return Task.FromResult(Error(call, "InspectSubagentLog: subagentId (≥ 1) is required."));
            subagentId = id.Value;
            maxLines = GetInt(doc.RootElement, "maxLines");
        }
        catch (JsonException)
        {
            return Task.FromResult(Error(call, "InspectSubagentLog: invalid JSON arguments."));
        }

        var inspected = _session.InspectSubagentLog(subagentId, maxLines);
        return Task.FromResult(
            inspected.IsError ? Error(call, inspected.Error) : Ok(call, inspected.Value));
    }

    private async Task<DysonToolCallResult> StopSubagentAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        int subagentId;
        string? reason;
        var recursive = true;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var id = GetInt(doc.RootElement, "subagentId");
            if (id is null or < 1)
                return Error(call, "StopSubagent: subagentId (≥ 1) is required.");
            subagentId = id.Value;
            reason = GetOptionalString(doc.RootElement, "reason");
            recursive = GetBool(doc.RootElement, "recursive", defaultValue: true);
        }
        catch (JsonException)
        {
            return Error(call, "StopSubagent: invalid JSON arguments.");
        }

        if (!_session.TryGetSubagent(subagentId, out var child))
            return Error(call, $"Unknown subagentId {subagentId}.");

        var stopped = await _session.StopSubagentAsync(subagentId, reason, recursive, cancellationToken)
            .ConfigureAwait(false);
        if (stopped.IsError)
            return Error(call, stopped.Error);

        if (recursive)
        {
            foreach (var descendant in EnumerateStoppedDescendants(child))
            {
                await PersistSessionStatusAsync(descendant, descendant.Status, reason, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await PersistSessionStatusAsync(child, child.Status, reason, cancellationToken)
            .ConfigureAwait(false);

        return Ok(call, stopped.Value);
    }

    private static IEnumerable<DysonAgentSession> EnumerateStoppedDescendants(DysonAgentSession session)
    {
        foreach (var child in session.SubSessions)
        {
            foreach (var nested in EnumerateStoppedDescendants(child))
                yield return nested;
            yield return child;
        }
    }

    private async Task<DysonToolCallResult> ChangeSubagentAIModelAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        int subagentId;
        string? modelSlug;
        string? reasoningEffort;
        var rootTool = DysonSessionPolicy.IsMetaAgent(_session.Mode);
        var idName = rootTool ? "agentId" : "subagentId";
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var id = GetInt(doc.RootElement, "agentId") ?? GetInt(doc.RootElement, "subagentId");
            if (id is null or < 1)
                return Error(call, $"ChangeSubagentAIModel: {idName} (≥ 1) is required.");
            subagentId = id.Value;
            modelSlug = GetOptionalString(doc.RootElement, "modelSlug");
            reasoningEffort = GetOptionalString(doc.RootElement, "reasoningEffort");
        }
        catch (JsonException)
        {
            return Error(call, "ChangeSubagentAIModel: invalid JSON arguments.");
        }

        var changed = await _session.ChangeSubagentModelAsync(
                subagentId, modelSlug, reasoningEffort, cancellationToken)
            .ConfigureAwait(false);
        if (changed.IsError)
            return Error(call, changed.Error);

        var r = changed.Value;
        return Ok(call, JsonSerializer.Serialize(new
        {
            subagentId = rootTool ? (int?)null : r.SubagentId,
            agentId = rootTool ? r.SubagentId : (int?)null,
            persistenceId = r.PersistenceId,
            modelSlug = r.ModelSlug,
            reasoningEffort = r.ReasoningEffort,
            modelLabel = r.ModelLabel,
            applied = r.Applied,
        }));
    }

    private async Task<DysonToolCallResult> SubmitSubagentReportAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string summary;
        var failed = false;
        var blocked = false;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var summaryResult = RequireString(doc.RootElement, "summary");
            if (summaryResult.IsError)
                return Error(call, summaryResult.Error);
            summary = summaryResult.Value;

            if (doc.RootElement.TryGetProperty("status", out var statusProp)
                && statusProp.ValueKind == JsonValueKind.String)
            {
                var status = statusProp.GetString();
                if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                    failed = true;
                else if (string.Equals(status, "blocked", StringComparison.OrdinalIgnoreCase))
                    blocked = true;
                else if (!string.IsNullOrWhiteSpace(status)
                         && !string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    return Error(call, "SubmitSubagentReport: status must be 'completed', 'failed', or 'blocked'.");
                }
            }
        }
        catch (JsonException)
        {
            return Error(call, "SubmitSubagentReport: invalid JSON arguments.");
        }

        var submitted = await _session
            .SubmitSubagentReportAsync(summary, failed, cancellationToken, blocked: blocked)
            .ConfigureAwait(false);
        if (submitted.IsError)
            return Error(call, submitted.Error);

        // None from here: the report is accepted in memory; a run cancel must not skip
        // persisting it or turn the accepted submit into "Tool execution was cancelled.".
        await PersistSessionStatusAsync(
                _session,
                _session.Status,
                summary,
                CancellationToken.None)
            .ConfigureAwait(false);

        if (_session.Parent is not null
            && _store is not null
            && _session.Parent.PersistenceId != Guid.Empty)
        {
            var interruptLog = DysonSessionLogPayload.CreateEntry(
                _session.Parent.PersistenceId,
                DysonSessionLogKind.Interrupt,
                new DysonSessionLogInterrupt(
                    (blocked
                        ? DysonAgentInterruptKind.SubagentBlocked
                        : failed
                            ? DysonAgentInterruptKind.SubagentFailed
                            : DysonAgentInterruptKind.SubagentCompleted).ToString(),
                    SubagentId: _session.Id,
                    Summary: summary,
                    PersistenceId: _session.PersistenceId == Guid.Empty ? null : _session.PersistenceId));

            await _store.AppendLogAsync(interruptLog, CancellationToken.None).ConfigureAwait(false);
        }

        // First accepted handoff soft-closes the tool loop so the model cannot re-Submit this turn.
        return Ok(call, submitted.Value, endsCurrentTurn: true);
    }

    private async Task<DysonToolCallResult> AskQuestionAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var questionsJson = ExtractQuestionsJson(call);
        if (questionsJson.IsError)
            return Error(call, questionsJson.Error);

        var asked = await _session.AskQuestionAsync(questionsJson.Value, cancellationToken)
            .ConfigureAwait(false);
        return asked.IsError ? Error(call, asked.Error) : Ok(call, asked.Value);
    }

    private async Task<DysonToolCallResult> AskQuestionFromParentAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var questionsJson = ExtractQuestionsJson(call);
        if (questionsJson.IsError)
            return Error(call, questionsJson.Error);

        var asked = await _session.AskQuestionFromParentAsync(questionsJson.Value, cancellationToken)
            .ConfigureAwait(false);
        return asked.IsError ? Error(call, asked.Error) : Ok(call, asked.Value);
    }

    private async Task<DysonToolCallResult> PromptUserDialogAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var dialogJson = ExtractDialogJson(call);
        if (dialogJson.IsError)
            return Error(call, dialogJson.Error);

        var prompted = await _session.PromptUserDialogAsync(dialogJson.Value, cancellationToken)
            .ConfigureAwait(false);
        return prompted.IsError ? Error(call, prompted.Error) : Ok(call, prompted.Value);
    }

    private async Task<DysonToolCallResult> PromptUserDialogFromParentAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var dialogJson = ExtractDialogJson(call);
        if (dialogJson.IsError)
            return Error(call, dialogJson.Error);

        var prompted = await _session.PromptUserDialogFromParentAsync(dialogJson.Value, cancellationToken)
            .ConfigureAwait(false);
        return prompted.IsError ? Error(call, prompted.Error) : Ok(call, prompted.Value);
    }

    private async Task<DysonToolCallResult> TriggerParentEventAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        string kind;
        string payload;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var kindResult = RequireString(doc.RootElement, "kind");
            if (kindResult.IsError)
                return Error(call, kindResult.Error);
            kind = kindResult.Value;

            var payloadResult = RequireString(doc.RootElement, "payload");
            if (payloadResult.IsError)
                return Error(call, payloadResult.Error);
            payload = payloadResult.Value;
        }
        catch (JsonException)
        {
            return Error(call, "TriggerParentEvent: invalid JSON arguments.");
        }

        var triggered = await _session.TriggerParentEventAsync(kind, payload, cancellationToken)
            .ConfigureAwait(false);
        return triggered.IsError ? Error(call, triggered.Error) : Ok(call, triggered.Value);
    }

    private DysonToolCallResult RespondToSubagentEvent(DysonToolCall call)
    {
        int subagentId;
        Guid eventId;
        string reply;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var id = GetInt(doc.RootElement, "subagentId");
            if (id is null or < 1)
                return Error(call, "RespondToSubagentEvent: subagentId (≥ 1) is required.");
            subagentId = id.Value;

            var eventIdResult = RequireString(doc.RootElement, "eventId");
            if (eventIdResult.IsError)
                return Error(call, eventIdResult.Error);
            if (!Guid.TryParse(eventIdResult.Value, out eventId) || eventId == Guid.Empty)
                return Error(call, "RespondToSubagentEvent: eventId must be a non-empty Guid.");

            var replyResult = RequireString(doc.RootElement, "reply");
            if (replyResult.IsError)
                return Error(call, replyResult.Error);
            reply = replyResult.Value;
        }
        catch (JsonException)
        {
            return Error(call, "RespondToSubagentEvent: invalid JSON arguments.");
        }

        var responded = _session.RespondToSubagentEvent(subagentId, eventId, reply);
        return responded.IsError ? Error(call, responded.Error) : Ok(call, responded.Value);
    }

    private async Task<DysonToolCallResult> TriggerSubagentEventAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        int subagentId;
        string payload;
        int? timeoutSeconds;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (doc.RootElement.TryGetProperty("interruptSubagent", out _))
                return Error(call, "TriggerSubagentEvent: unknown property interruptSubagent. Use timeoutSeconds (omit = interrupt now).");

            var id = GetInt(doc.RootElement, "subagentId");
            if (id is null or < 1)
                return Error(call, "TriggerSubagentEvent: subagentId (≥ 1) is required.");
            subagentId = id.Value;

            var payloadResult = RequireString(doc.RootElement, "payload");
            if (payloadResult.IsError)
                return Error(call, payloadResult.Error);
            payload = payloadResult.Value;

            var timeout = GetInjectTimeoutSeconds(doc.RootElement);
            if (timeout.IsError)
                return Error(call, "TriggerSubagentEvent: " + timeout.Error);
            timeoutSeconds = timeout.Value;
        }
        catch (JsonException)
        {
            return Error(call, "TriggerSubagentEvent: invalid JSON arguments.");
        }

        var triggered = await _session
            .TriggerSubagentEventAsync(subagentId, payload, timeoutSeconds, cancellationToken)
            .ConfigureAwait(false);
        return triggered.IsError ? Error(call, triggered.Error) : Ok(call, triggered.Value);
    }

    private DysonToolCallResult CompleteTask(DysonToolCall call)
    {
        if (_session.Parent is not null)
            return Error(call, "CompleteTask: root sessions only.");

        if (_session.IsTerminal)
            return Error(call, $"CompleteTask: session already {_session.Status}.");

        string summary;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var summaryResult = RequireString(doc.RootElement, "summary");
            if (summaryResult.IsError)
                return Error(call, summaryResult.Error);
            summary = summaryResult.Value;
        }
        catch (JsonException)
        {
            return Error(call, "CompleteTask: invalid JSON arguments.");
        }

        var incomplete = _session.Todos
            .Where(t => t.Status is DysonSessionTodoStatus.Pending or DysonSessionTodoStatus.Ongoing)
            .Select(t => $"{t.TaskCode} ({t.DisplayName})={t.Status}")
            .ToArray();
        if (incomplete.Length > 0)
        {
            return Error(call,
                "CompleteTask: incomplete todos: " + string.Join("; ", incomplete));
        }

        var turn = DysonTaskCompletionFlow.CreateCompletionConfirmTurn(summary);
        if (!_session.EnqueuePendingTurn(turn))
            return Error(call, TurnRefusedError("CompleteTask"));

        return Ok(call, JsonSerializer.Serialize(new
        {
            status = "queued",
            nextTurnKind = DysonAgentTurnKind.TaskCompletionConfirm.ToString(),
            summary,
        }));
    }

    private DysonToolCallResult ConfirmTaskComplete(DysonToolCall call)
    {
        if (_session.Parent is not null)
            return Error(call, "ConfirmTaskComplete: root sessions only.");

        if (!_session.IsInTaskCompletionConfirmPhase)
        {
            return Error(call,
                "ConfirmTaskComplete: only valid during a TaskCompletionConfirm turn after CompleteTask.");
        }

        string? rationale = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            rationale = GetOptionalString(doc.RootElement, "rationale");
        }
        catch (JsonException)
        {
            return Error(call, "ConfirmTaskComplete: invalid JSON arguments.");
        }

        var turn = DysonTaskCompletionFlow.CreateReportSummaryTurn(rationale);
        if (!_session.EnqueuePendingTurn(turn))
            return Error(call, TurnRefusedError("ConfirmTaskComplete"));

        return Ok(call, JsonSerializer.Serialize(new
        {
            status = "queued",
            nextTurnKind = DysonAgentTurnKind.ReportSummary.ToString(),
            rationale,
        }));
    }

    private DysonToolCallResult ContinueWork(DysonToolCall call)
    {
        if (_session.Parent is not null)
            return Error(call, "ContinueWork: root sessions only.");

        if (!_session.IsInTaskCompletionConfirmPhase)
        {
            return Error(call,
                "ContinueWork: only valid during a TaskCompletionConfirm turn after CompleteTask.");
        }

        string? reason = null;
        string? remainingWork = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            reason = GetOptionalString(doc.RootElement, "reason");
            remainingWork = GetOptionalString(doc.RootElement, "remainingWork");
        }
        catch (JsonException)
        {
            return Error(call, "ContinueWork: invalid JSON arguments.");
        }

        if (string.IsNullOrWhiteSpace(reason) && string.IsNullOrWhiteSpace(remainingWork))
            return Error(call, "ContinueWork: reason or remainingWork is required.");

        var turn = DysonTaskCompletionFlow.CreateContinuationTurn(reason, remainingWork);
        if (!_session.EnqueuePendingTurn(turn))
            return Error(call, TurnRefusedError("ContinueWork"));

        return Ok(call, JsonSerializer.Serialize(new
        {
            status = "queued",
            nextTurnKind = DysonAgentTurnKind.Continuation.ToString(),
            reason,
            remainingWork,
        }));
    }

    private DysonToolCallResult ResumeCurrentTask(DysonToolCall call)
    {
        if (!_session.IsInRethinkToolUsagePhase)
        {
            var inFlight = _session.InFlightPromptTurn;
            DysonAgentTurn? source;
            string sourceLabel;
            if (inFlight is not null)
            {
                source = inFlight;
                sourceLabel = "inFlight";
            }
            else if (_session.Turns.Count > 0)
            {
                source = _session.Turns[^1];
                sourceLabel = "history";
            }
            else
            {
                source = null;
                sourceLabel = "none";
            }

            var kindText = source?.Kind.ToString() ?? "none";
            var completed = source?.CompletedUtc is not null;
            return Error(call,
                $"ResumeCurrentTask: only valid during a RethinkToolUsage turn after a tool-round soft-pause (current: {kindText}, source: {sourceLabel}, completed={completed}).");
        }

        string? rationale = null;
        string? continuationInstructions = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            rationale = GetOptionalString(doc.RootElement, "rationale");
            continuationInstructions = GetOptionalString(doc.RootElement, "continuationInstructions");
        }
        catch (JsonException)
        {
            return Error(call, "ResumeCurrentTask: invalid JSON arguments.");
        }

        if (string.IsNullOrWhiteSpace(rationale) && string.IsNullOrWhiteSpace(continuationInstructions))
            return Error(call, "ResumeCurrentTask: rationale or continuationInstructions is required.");

        // Exactly one continuation per rethink turn: a second (same-stage) resume is an error, not a second turn.
        var rethink = _session.InFlightPromptTurn ?? _session.Turns[^1];
        if (!rethink.TryClaimContinuation())
            return Error(call, "ResumeCurrentTask: continuation already queued for this rethink turn.");

        var turn = DysonRethinkToolUsageFlow.CreateResumeTurn(rationale, continuationInstructions);
        if (!_session.EnqueuePendingTurn(turn))
            return Error(call, TurnRefusedError("ResumeCurrentTask"));

        return Ok(
            call,
            JsonSerializer.Serialize(new
            {
                status = "queued",
                nextTurnKind = DysonAgentTurnKind.Normal.ToString(),
                rationale,
                continuationInstructions,
            }),
            endsCurrentTurn: true);
    }

    /// <summary>The session already submitted its report: the follow-up turn was refused, so nothing is queued.</summary>
    private static string TurnRefusedError(string tool) =>
        $"{tool}: the session already submitted its report; no follow-up turn was queued.";

    private DysonToolCallResult ExpandThoughtProcess(DysonToolCall call)
    {
        if (_session.IsInExpandThoughtProcessPhase)
        {
            return Error(call,
                "ExpandThoughtProcess: already on an ExpandThoughtProcess turn; recursion is not allowed.");
        }

        string? focus = null;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            focus = GetOptionalString(doc.RootElement, "focus");
        }
        catch (JsonException)
        {
            return Error(call, "ExpandThoughtProcess: invalid JSON arguments.");
        }

        var turn = _session.CreateExpandThoughtProcessTurn(focus);
        if (!_session.EnqueuePendingTurn(turn))
            return Error(call, TurnRefusedError("ExpandThoughtProcess"));

        return Ok(
            call,
            JsonSerializer.Serialize(new
            {
                status = "queued",
                nextTurnKind = DysonAgentTurnKind.ExpandThoughtProcess.ToString(),
                focus,
            }),
            endsCurrentTurn: true);
    }

    private DysonToolCallResult StartNewTurn(DysonToolCall call)
    {
        string promptInstructions;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var required = RequireString(doc.RootElement, "promptInstructions");
            if (required.IsError)
                return Error(call, "StartNewTurn: promptInstructions (non-empty string) is required.");
            promptInstructions = required.Value;
        }
        catch (JsonException)
        {
            return Error(call, "StartNewTurn: invalid JSON arguments.");
        }

        var turn = DysonAgentSession.CreateNormalTurn(promptInstructions);
        turn.FromStartNewTurn = true;
        if (!_session.EnqueuePendingTurn(turn))
            return Error(call, TurnRefusedError("StartNewTurn"));

        return Ok(
            call,
            JsonSerializer.Serialize(new
            {
                status = "queued",
                nextTurnKind = DysonAgentTurnKind.Normal.ToString(),
                promptInstructions = turn.Instruction,
            }),
            endsCurrentTurn: true);
    }

    private async Task<DysonToolCallResult> DropTurnContextAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string>? turnIdStrings;
        string reason;
        string resume;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var parsed = TryParseOptionalStringArray(doc.RootElement, "turnIds");
            if (parsed.IsError)
                return Error(call, parsed.Error);
            turnIdStrings = parsed.Value;

            var reasonResult = RequireString(doc.RootElement, "reason");
            if (reasonResult.IsError)
                return Error(call, "DropTurnContext: reason (non-empty string) is required.");
            reason = reasonResult.Value;

            var resumeResult = RequireString(doc.RootElement, "resume");
            if (resumeResult.IsError)
                return Error(call, "DropTurnContext: resume (non-empty string) is required.");
            resume = resumeResult.Value;
        }
        catch (JsonException)
        {
            return Error(call, "DropTurnContext: invalid JSON arguments.");
        }

        if (turnIdStrings is null || turnIdStrings.Count == 0)
            return Error(call, "DropTurnContext: turnIds (non-empty array) is required.");

        if (new DysonTiktokenTokenCounter().CountTokens(resume) > MaxDropResumeTokens)
            return Error(call, $"DropTurnContext: resume must be under {MaxDropResumeTokens} tokens.");

        var invoking = _session.InFlightPromptTurn;
        if (invoking is null && _session.Turns.Count > 0)
            invoking = _session.Turns[^1];

        var invokingId = invoking?.Id ?? Guid.Empty;
        var dropped = new List<string>();
        var skipped = new List<string>();
        var listed = new List<string>();
        var newlyExcluded = new List<DysonAgentTurn>();

        foreach (var raw in turnIdStrings)
        {
            if (!Guid.TryParse(raw, out var id))
            {
                skipped.Add($"{raw}: invalid guid");
                continue;
            }

            if (id == invokingId)
            {
                skipped.Add($"{id:D}: cannot drop the in-flight turn");
                continue;
            }

            var match = _session.Turns.FirstOrDefault(t => t.Id == id);
            if (match is null)
            {
                skipped.Add($"{id:D}: unknown turn id");
                continue;
            }

            var idText = id.ToString("D");
            if (match.IsExcludedFromContext)
            {
                NoteDropped(dropped, listed, idText);
                continue;
            }

            match.IsExcludedFromContext = true;
            _session.BumpTranscriptGeneration();
            _session.AppendLog($"Turn {idText} dropped, reason: {reason}");
            newlyExcluded.Add(match);

            var upserted = await UpsertTurnIfPersistedAsync(match, cancellationToken).ConfigureAwait(false);
            if (upserted.IsError)
                return Error(call, upserted.Error);

            NoteDropped(dropped, listed, idText);
        }

        // Resume lives on the calling turn's reply. Ids are injected after the token check.
        if (listed.Count > 0)
        {
            if (invoking is null)
            {
                await RollbackNewlyExcludedAsync(newlyExcluded, cancellationToken).ConfigureAwait(false);
                return Error(call, "DropTurnContext: no invoking turn to store the resume.");
            }

            var priorAssistant = invoking.AssistantText;
            invoking.AssistantText = AppendDropResume(priorAssistant, FormatDropResumeBlock(listed, resume));
            _session.BumpTranscriptGeneration();
            var stored = await UpsertTurnIfPersistedAsync(invoking, cancellationToken).ConfigureAwait(false);
            if (stored.IsError)
            {
                invoking.AssistantText = priorAssistant;
                await RollbackNewlyExcludedAsync(newlyExcluded, cancellationToken).ConfigureAwait(false);
                return Error(call, stored.Error);
            }
        }

        return Ok(call, JsonSerializer.Serialize(new
        {
            status = skipped.Count == 0 ? "ok" : "partial",
            reason,
            resume,
            dropped,
            skipped,
        }));
    }

    /// <summary>Marker prefixed onto the calling turn when <c>DropTurnContext</c> stores its resume.</summary>
    internal const string DropResumeMarker = "Dropped turn ids:";

    /// <summary>Ids first (code-injected), then the model resume. Not counted against the resume token cap.</summary>
    internal static string FormatDropResumeBlock(IReadOnlyList<string> turnIds, string resume)
    {
        var sb = new StringBuilder();
        sb.AppendLine(DropResumeMarker);
        foreach (var id in turnIds)
        {
            sb.Append("- ");
            sb.AppendLine(id);
        }

        sb.AppendLine();
        sb.Append(resume);
        return sb.ToString();
    }

    /// <summary>Appends a drop-resume block. Existing assistant text is kept.</summary>
    internal static string AppendDropResume(string? existing, string block)
    {
        if (string.IsNullOrEmpty(existing))
            return block;

        return existing.TrimEnd() + "\n\n---\n\n" + block;
    }

    /// <summary>
    /// Final model text replaces <paramref name="prior"/> unless that text is a drop resume.
    /// A drop resume stays after the closing reply so later transcripts still list the ids.
    /// </summary>
    internal static string MergeAssistantTextPreservingDropResume(string? prior, string modelBody)
    {
        if (string.IsNullOrEmpty(prior)
            || prior.IndexOf(DropResumeMarker, StringComparison.Ordinal) < 0)
        {
            return modelBody;
        }

        if (string.IsNullOrWhiteSpace(modelBody) || modelBody.Contains(prior, StringComparison.Ordinal))
            return string.IsNullOrWhiteSpace(modelBody) ? prior : modelBody;

        return modelBody.TrimEnd() + "\n\n---\n\n" + prior;
    }

    private static void NoteDropped(List<string> dropped, List<string> listed, string idText)
    {
        dropped.Add(idText);
        if (!listed.Contains(idText))
            listed.Add(idText);
    }

    private async Task RollbackNewlyExcludedAsync(
        List<DysonAgentTurn> newlyExcluded,
        CancellationToken cancellationToken)
    {
        foreach (var turn in newlyExcluded)
        {
            turn.IsExcludedFromContext = false;
            _ = await UpsertTurnIfPersistedAsync(turn, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<DysonToolCallResult> RestoreTurnContextAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string>? turnIdStrings;
        string reason;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var parsed = TryParseOptionalStringArray(doc.RootElement, "turnIds");
            if (parsed.IsError)
                return Error(call, parsed.Error);
            turnIdStrings = parsed.Value;

            var reasonResult = RequireString(doc.RootElement, "reason");
            if (reasonResult.IsError)
                return Error(call, "RestoreTurnContext: reason (non-empty string) is required.");
            reason = reasonResult.Value;
        }
        catch (JsonException)
        {
            return Error(call, "RestoreTurnContext: invalid JSON arguments.");
        }

        if (turnIdStrings is null || turnIdStrings.Count == 0)
            return Error(call, "RestoreTurnContext: turnIds (non-empty array) is required.");

        var restored = new List<string>();
        var skipped = new List<string>();

        foreach (var raw in turnIdStrings)
        {
            if (!Guid.TryParse(raw, out var id))
            {
                skipped.Add($"{raw}: invalid guid");
                continue;
            }

            var match = _session.Turns.FirstOrDefault(t => t.Id == id);
            if (match is null)
            {
                skipped.Add($"{id:D}: unknown turn id");
                continue;
            }

            if (!match.IsExcludedFromContext)
            {
                restored.Add(id.ToString("D"));
                continue;
            }

            match.IsExcludedFromContext = false;
            // A summary on this turn would still hide the body. The drop resume lives on the caller, not here.
            match.ContextSummary = null;
            _session.BumpTranscriptGeneration();
            restored.Add(id.ToString("D"));
            _session.AppendLog($"Turn {id:D} restored, reason: {reason}");

            var upserted = await UpsertTurnIfPersistedAsync(match, cancellationToken).ConfigureAwait(false);
            if (upserted.IsError)
                return Error(call, upserted.Error);
        }

        return Ok(call, JsonSerializer.Serialize(new
        {
            status = skipped.Count == 0 ? "ok" : "partial",
            reason,
            restored,
            skipped,
        }));
    }

    /// <summary>Max tiktoken count for the model-written <c>DropTurnContext</c> resume.</summary>
    internal const int MaxDropResumeTokens = 1000;

    private Task<VoidResult<string>> UpsertTurnIfPersistedAsync(
        DysonAgentTurn turn,
        CancellationToken cancellationToken)
    {
        if (_store is null || _session.PersistenceId == Guid.Empty)
            return Task.FromResult(VoidResult<string>.Success);

        var entity = DysonTurnPersistence.ToEntity(turn, _session.PersistenceId, IndexOfTurn(turn));
        return _store.UpsertTurnAsync(entity, cancellationToken);
    }

    private int IndexOfTurn(DysonAgentTurn match)
    {
        for (var i = 0; i < _session.Turns.Count; i++)
        {
            if (ReferenceEquals(_session.Turns[i], match) || _session.Turns[i].Id == match.Id)
                return i;
        }

        return -1;
    }

    private async Task<DysonToolCallResult> WaitForSecondsAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        int seconds;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (!doc.RootElement.TryGetProperty("seconds", out var secondsProp)
                || secondsProp.ValueKind != JsonValueKind.Number
                || !secondsProp.TryGetInt32(out seconds))
            {
                return Error(call, "WaitForSeconds: seconds (integer) is required.");
            }
        }
        catch (JsonException)
        {
            return Error(call, "WaitForSeconds: invalid JSON arguments.");
        }

        if (seconds < 1 || seconds > 300)
            return Error(call, "WaitForSeconds: seconds must be between 1 and 300.");

        var span = TimeSpan.FromSeconds(seconds);
        if (!string.Equals(_session.Mode, DysonAgentModes.MetaAgentDrone, StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(span, cancellationToken).ConfigureAwait(false);
            return WaitOk(call, seconds);
        }

        // Meta Agent Drone: a child's parent event ends the wait with a successful result (plan 365).
        var started = DateTime.UtcNow;
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnInterrupt(object? sender, DysonAgentInterrupt interrupt)
        {
            if (interrupt.Kind == DysonAgentInterruptKind.SubagentEvent)
                wake.TrySetResult();
        }

        _session.InterruptEnqueued += OnInterrupt;
        try
        {
            var delay = Task.Delay(span, cancellationToken);
            while (true)
            {
                // A cancelled wait aborts as before; never surface (and flag) an event the model will not see.
                cancellationToken.ThrowIfCancellationRequested();
                var events = CollectWakeEvents();
                if (events.Count > 0)
                    return WaitInterrupted(call, seconds, started, events);

                if (await Task.WhenAny(delay, wake.Task).ConfigureAwait(false) == delay)
                {
                    await delay.ConfigureAwait(false);
                    return WaitOk(call, seconds);
                }

                // Re-arm before re-checking so an event landing in between still wakes the next loop.
                wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        finally
        {
            _session.InterruptEnqueued -= OnInterrupt;
        }
    }

    private static DysonToolCallResult WaitOk(DysonToolCall call, int seconds) =>
        Ok(call, JsonSerializer.Serialize(new
        {
            status = "ok",
            waitedSeconds = seconds,
        }));

    private static DysonToolCallResult WaitInterrupted(
        DysonToolCall call,
        int seconds,
        DateTime started,
        IReadOnlyList<DysonParentEvent> events)
    {
        foreach (var evt in events)
            evt.WokeWait = true;

        return Ok(call, JsonSerializer.Serialize(new
        {
            status = "interrupted",
            reason = "subagentEvent",
            requestedSeconds = seconds,
            waitedSeconds = (int)(DateTime.UtcNow - started).TotalSeconds,
            events = events.Select(e => new
            {
                subagentId = e.SubagentId,
                persistenceId = e.PersistenceId,
                eventId = e.EventId,
                kind = e.Kind,
                payload = e.Payload,
            }),
            instruction =
                "A subagent is blocked on you. Call RespondToSubagentEvent(subagentId, eventId, reply) this turn. " +
                "If only your parent can answer, TriggerParentEvent kind message first, then Respond.",
        }));
    }

    /// <summary>
    /// Pending child events this drone's WaitForSeconds should surface. Empty while the drone itself
    /// blocks in TriggerParentEvent (a sibling wait cannot answer then).
    /// ponytail: reads <see cref="DysonAgentSession.PendingOrRecentParentEvents"/> (20 newest), and an
    /// event surfaced before a compaction keeps WokeWait; the deferred host continuation still delivers both.
    /// </summary>
    private List<DysonParentEvent> CollectWakeEvents()
    {
        if (_session.HasPendingParentEventWait)
            return [];

        var inFlight = _session.InFlightPromptTurns;
        return _session.PendingOrRecentParentEvents
            .Where(e => ShouldWakeForParentEvent(e, inFlight))
            .ToList();
    }

    /// <summary>
    /// True for a still-pending event not yet surfaced by a wait and not being answered by an
    /// in-flight turn (its continuation prompt carries the eventId).
    /// </summary>
    internal static bool ShouldWakeForParentEvent(DysonParentEvent evt, IReadOnlyList<DysonAgentTurn> inFlight)
    {
        if (evt.Status != DysonParentEventStatus.Pending || evt.WokeWait)
            return false;

        var id = evt.EventId.ToString("D");
        foreach (var turn in inFlight)
        {
            if (turn.Instruction?.Contains(id, StringComparison.OrdinalIgnoreCase) == true
                || turn.HiddenInstruction?.Contains(id, StringComparison.OrdinalIgnoreCase) == true)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<DysonToolCallResult> JsonDynamicStructuredLanguageToolchainAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        JsonElement programEl;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (!doc.RootElement.TryGetProperty("program", out programEl))
                return Error(call, "JsonDynamicStructuredLanguageToolchain: program is required.");
            programEl = programEl.Clone();
        }
        catch (JsonException)
        {
            return Error(call, "JsonDynamicStructuredLanguageToolchain: invalid JSON arguments.");
        }

        var parsed = DysonJsonDynamicToolchainSchema.ParseProgram(programEl);
        if (parsed.IsError)
            return Error(call, parsed.Error);

        var outcome = await DysonJsonDynamicToolchainInterpreter.RunAsync(
                parsed.Value,
                call,
                _session.McpPipeline.Tools,
                ExecuteAsync,
                cancellationToken)
            .ConfigureAwait(false);

        var content = DysonJsonDynamicToolchainSchema.SerializeResult(outcome.Result);
        if (outcome.IsError)
        {
            return new DysonToolCallResult
            {
                CallId = call.CallId,
                ToolName = call.ToolName,
                Stage = call.Stage,
                IsError = true,
                Content = content,
                EndsCurrentTurn = outcome.EndsCurrentTurn,
            };
        }

        return Ok(call, content, endsCurrentTurn: outcome.EndsCurrentTurn);
    }

    private static Result<string, string> ExtractQuestionsJson(DysonToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (!doc.RootElement.TryGetProperty("questions", out var questions))
                return Result<string, string>.AsError("questions is required.");

            return Result<string, string>.AsValue(questions.GetRawText());
        }
        catch (JsonException)
        {
            return Result<string, string>.AsError("invalid JSON arguments.");
        }
    }

    private static Result<string, string> ExtractDialogJson(DysonToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var parsed = DysonPromptUserDialog.ParseDialogElement(doc.RootElement);
            if (parsed.IsError)
                return Result<string, string>.AsError(parsed.Error);

            return Result<string, string>.AsValue(DysonPromptUserDialog.SerializeRequest(parsed.Value));
        }
        catch (JsonException)
        {
            return Result<string, string>.AsError("invalid JSON arguments.");
        }
    }

    private async Task PersistSessionStatusAsync(
        DysonAgentSession session,
        DysonSessionStatus status,
        string? reason,
        CancellationToken cancellationToken)
    {
        if (_store is null || session.PersistenceId == Guid.Empty)
            return;

        var persist = await _store.UpdateSessionMetaAsync(
            new DysonSessionMetaUpdate
            {
                SessionId = session.PersistenceId,
                Status = status,
            },
            cancellationToken).ConfigureAwait(false);

        if (persist.IsError)
            return;

        var statusLog = DysonSessionLogPayload.CreateEntry(
            session.PersistenceId,
            DysonSessionLogKind.SessionStatusChanged,
            new DysonSessionLogSessionStatusChanged(status, reason));

        await _store.AppendLogAsync(statusLog, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DysonToolCallResult> ReadFileAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var path = RequireString(doc.RootElement, "path");
        if (path.IsError)
            return Error(call, path.Error);

        var exists = await _fs.FileExistsAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (exists.IsError)
            return Error(call, exists.Error);
        if (!exists.Value)
            return Error(call, $"File not found: {path.Value}");

        var kind = await ClassifyGrepFileAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (kind is GrepFileKind.Binary or GrepFileKind.Image)
        {
            var head = await _fs.ReadFileHeadAsync(path.Value, DysonPdf.HeadBytes, cancellationToken).ConfigureAwait(false);
            if (head.IsSuccess && DysonPdf.IsPdf(path.Value, head.Value))
                return Error(call, LoadBinaryPdfRejection(path.Value, "ReadFile"));

            return Error(
                call,
                $"ReadFile: binary/image file. Use LoadBinary to inspect {path.Value}.");
        }

        var offset = GetInt(doc.RootElement, "offset") ?? 1;
        var limit = GetInt(doc.RootElement, "limit");
        int startLine;
        int? maxLines = limit;
        if (offset < 0)
        {
            var mag = offset == int.MinValue ? int.MaxValue : -offset;
            var tailN = Math.Min(mag, DysonToolResultLimits.MaxReadFileTailLines);
            startLine = -tailN;
        }
        else
        {
            startLine = offset == 0 ? 1 : offset;
        }

        var sliceResult = await _fs.ReadLineSliceAsync(
            path.Value,
            startLine,
            maxLines,
            DysonToolResultLimits.MaxReadFileChars,
            DysonToolResultLimits.MaxReadFileLineChars,
            cancellationToken).ConfigureAwait(false);
        if (sliceResult.IsError)
            return Error(call, sliceResult.Error);

        var slice = sliceResult.Value;
        var sb = new StringBuilder();
        foreach (var line in slice.Lines)
        {
            sb.Append(line.LineNumber);
            sb.Append('|');
            sb.AppendLine(line.Text);
            if (line.Clipped)
            {
                sb.AppendLine(
                    $"line {line.LineNumber} clipped at {DysonToolResultLimits.MaxReadFileLineChars} chars");
            }
        }

        var formatted = sb.Length == 0 ? "(empty)" : sb.ToString().TrimEnd();
        var limitSatisfied = limit is int l && l > 0 && slice.Lines.Count == l;
        var overCap = formatted.Length > DysonToolResultLimits.MaxReadFileChars
            || (slice.Truncated && !limitSatisfied);
        if (overCap)
        {
            var start = slice.Lines.Count == 0 ? startLine : slice.StartLine;
            var msg =
                $"ReadFile exceeds the 32KiB cap (~<20K tokens; file {slice.FileLengthBytes} bytes, started at line {start}).\n" +
                "Do not re-read the whole file. Pass offset (1-based; negative = tail) and limit to read a slice, or Grep first to find the relevant lines.";
            if (slice.NextLine > 0)
                msg += $"\nExample: offset={slice.NextLine} limit=80";
            return Error(call, msg);
        }

        return Ok(call, formatted);
    }

    private async Task<DysonToolCallResult> LoadSkillAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var name = RequireString(doc.RootElement, "name");
        if (name.IsError)
            return Error(call, name.Error);

        var loadIndexOnly = RequireBool(doc.RootElement, "loadIndexOnly");
        if (loadIndexOnly.IsError)
            return Error(call, loadIndexOnly.Error);

        var loaded = await DysonSkillLoader
            .ResolveAndLoadAsync(
                name.Value,
                loadIndexOnly.Value,
                _fs,
                cancellationToken,
                _session.Config.PluginContributions)
            .ConfigureAwait(false);
        if (loaded.IsError)
            return Error(call, loaded.Error);

        if (string.Equals(_session.Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase)
            && loaded.Value.Source == DysonSkillSource.Literal)
        {
            return Error(call, DysonMetaAgentTools.LoadSkillLiteralRejectedMessage);
        }

        var turn = _session.Turns.Count > 0 ? _session.Turns[^1] : null;
        if (turn is not null && turn.CompletedUtc is null)
            turn.AttachContextFile(loaded.Value, DysonContextFileKind.Skill);

        var header =
            $"Loaded skill '{loaded.Value.DisplayName}' " +
            $"(source={loaded.Value.Source}, path={loaded.Value.ResolvedPath}, " +
            $"loadIndexOnly={loaded.Value.LoadIndexOnly})";
        return Ok(call, header + "\n\n" + loaded.Value.Markdown);
    }

    private async Task<DysonToolCallResult> CreateFileAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var path = RequireString(doc.RootElement, "path");
            if (path.IsError)
                return Error(call, path.Error);

            var hasStringContent = doc.RootElement.TryGetProperty("content", out var contentProperty)
                && contentProperty.ValueKind == JsonValueKind.String;
            var content = hasStringContent ? contentProperty.GetString() ?? "" : "";
            var overwrite = GetBool(doc.RootElement, "overwrite");
            if (GetBool(doc.RootElement, "isTempFile"))
            {
                if (!hasStringContent)
                    return Error(call, "Missing required string field 'content'.");
                if (doc.RootElement.TryGetProperty("overwrite", out var overwriteProperty)
                    && overwriteProperty.ValueKind != JsonValueKind.False)
                {
                    return Error(
                        call,
                        "CreateFile: overwrite must be omitted or false when isTempFile is true.");
                }

                return await CreateTemporaryFileAsync(call, path.Value, content, overwrite, cancellationToken)
                    .ConfigureAwait(false);
            }

            var exists = await _fs.FileExistsAsync(path.Value, cancellationToken).ConfigureAwait(false);
            if (exists.IsError)
                return Error(call, exists.Error);
            if (exists.Value && !overwrite)
                return Error(call, $"File already exists: {path.Value}");

            // Change Stream only: an unreadable prior file logs as a full-text Overwritten, never fails the write.
            string? prior = null;
            if (exists.Value)
            {
                var priorRead = await _fs.ReadAllTextAsync(path.Value, cancellationToken).ConfigureAwait(false);
                if (priorRead.IsSuccess)
                    prior = priorRead.Value;
            }

            var written = await _fs.WriteAllTextAsync(path.Value, content, cancellationToken)
                .ConfigureAwait(false);
            if (written.IsError)
                return Error(call, written.Error);

            await RecordFileChangeAsync(
                    "CreateFile", path.Value, prior, content,
                    exists.Value ? DysonFileChangeKind.Overwritten : DysonFileChangeKind.Created,
                    null, cancellationToken)
                .ConfigureAwait(false);
            return Ok(call, $"Created {path.Value} ({content.Length} chars).");
        }
        catch (JsonException)
        {
            return Error(call, "CreateFile: invalid JSON arguments.");
        }
    }

    private async Task<DysonToolCallResult> WriteTempFileAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(_session.Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase))
            return Error(call, "WriteTempFile is only available in Meta Agent mode.");

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (!doc.RootElement.TryGetProperty("path", out var pathProperty)
                || pathProperty.ValueKind != JsonValueKind.String)
            {
                return Error(call, "WriteTempFile: temporary path must be a non-empty leaf file name.");
            }

            if (!doc.RootElement.TryGetProperty("content", out var contentProperty)
                || contentProperty.ValueKind != JsonValueKind.String)
            {
                return Error(call, "WriteTempFile: missing required string field 'content'.");
            }

            return await CreateTemporaryFileAsync(
                    call,
                    pathProperty.GetString() ?? "",
                    contentProperty.GetString() ?? "",
                    overwrite: false,
                    cancellationToken,
                    toolName: "WriteTempFile")
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Error(call, "WriteTempFile: invalid JSON arguments.");
        }
    }

    private async Task<DysonToolCallResult> ReadTempFileAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(_session.Mode, DysonAgentModes.MetaAgent, StringComparison.OrdinalIgnoreCase))
            return Error(call, "ReadTempFile is only available in Meta Agent mode.");

        cancellationToken.ThrowIfCancellationRequested();
        string path;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            if (!doc.RootElement.TryGetProperty("path", out var pathProperty)
                || pathProperty.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(pathProperty.GetString()))
            {
                return Error(call, "ReadTempFile: path must be an exact generated file under .dyson/temp/.");
            }

            path = pathProperty.GetString()!;
        }
        catch (JsonException)
        {
            return Error(call, "ReadTempFile: invalid JSON arguments.");
        }

        if (!IsGeneratedTemporaryLeaf(path))
            return Error(call, "ReadTempFile: path must be an exact generated file under .dyson/temp/.");

        var nativePath = _fs.ResolvePath(path);
        if (nativePath.IsError)
            return Error(call, nativePath.Error);
        if (HasReparsePoint(nativePath.Value))
            return Error(call, "ReadTempFile: cannot include a symlink or reparse point.");

        const int maxTempBytes = 512 * 1024;
        var length = await _fs.GetFileLengthAsync(path, cancellationToken).ConfigureAwait(false);
        if (length.IsError)
            return Error(call, length.Error);
        if (length.Value > maxTempBytes)
            return Error(call, "ReadTempFile: file exceeds the 512 KiB UTF-8 limit.");

        var read = await _fs.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        if (read.IsError)
            return Error(call, read.Error);

        return Ok(call, JsonSerializer.Serialize(new
        {
            path,
            content = read.Value,
            byteLength = length.Value,
        }));
    }

    private async Task<DysonToolCallResult> CreateTemporaryFileAsync(
        DysonToolCall call,
        string requestedName,
        string content,
        bool overwrite,
        CancellationToken cancellationToken,
        string toolName = "CreateFile")
    {
        const int maxTempBytes = 512 * 1024;
        if (overwrite)
            return Error(call, $"{toolName}: overwrite must be omitted or false when isTempFile is true.");
        if (Encoding.UTF8.GetByteCount(content) > maxTempBytes)
            return Error(call, $"{toolName}: temporary content exceeds the 512 KiB UTF-8 limit.");

        var sanitizedName = SanitizeTemporaryLeafName(requestedName, toolName);
        if (sanitizedName.IsError)
            return Error(call, sanitizedName.Error);

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = ".dyson/temp/" + AddRandomSuffix(sanitizedName.Value);
            var exists = await _fs.FileExistsAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (exists.IsError)
                return Error(call, exists.Error);
            if (exists.Value)
                continue;

            var written = await _fs.WriteAllTextAsync(candidate, content, cancellationToken)
                .ConfigureAwait(false);
            if (written.IsError)
                return Error(call, written.Error);

            var acknowledgement = JsonSerializer.Serialize(new
            {
                path = candidate,
                fileName = Path.GetFileName(candidate),
                isTempFile = true,
                byteLength = Encoding.UTF8.GetByteCount(content),
            });
            return Ok(call, acknowledgement);
        }

        return Error(call, $"{toolName}: could not allocate a unique temporary file name.");
    }

    private static Result<string, string> SanitizeTemporaryLeafName(string requestedName, string toolName = "CreateFile")
    {
        if (string.IsNullOrWhiteSpace(requestedName)
            || Path.IsPathRooted(requestedName)
            || requestedName.IndexOfAny(['/', '\\']) >= 0
            || requestedName is "." or "..")
        {
            return Result<string, string>.AsError(
                $"{toolName}: temporary path must be a non-empty leaf file name.");
        }

        var extension = Path.GetExtension(requestedName);
        var stem = Path.GetFileNameWithoutExtension(requestedName);
        if (string.IsNullOrWhiteSpace(stem) || string.IsNullOrWhiteSpace(extension) || extension == ".")
            return Result<string, string>.AsError($"{toolName}: temporary file name must include an extension.");

        var invalid = Path.GetInvalidFileNameChars();
        var sanitizedStem = new string(stem.Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim();
        var sanitizedExtension = new string(extension.Skip(1).Select(c => invalid.Contains(c) ? '-' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(sanitizedStem) || string.IsNullOrWhiteSpace(sanitizedExtension))
            return Result<string, string>.AsError($"{toolName}: temporary file name is invalid.");

        return Result<string, string>.AsValue(
            $"{sanitizedStem[..Math.Min(sanitizedStem.Length, 96)]}.{sanitizedExtension[..Math.Min(sanitizedExtension.Length, 16)]}");
    }

    private static string AddRandomSuffix(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        return $"{stem}-{Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}{extension}";
    }

    // ponytail: dictionary grows with distinct WriteFile native paths for process lifetime; upgrade = prune unused gates.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> WriteFileGates =
        new(StringComparer.OrdinalIgnoreCase);

    private async Task<DysonToolCallResult> WriteFileAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var path = RequireString(doc.RootElement, "path");
        if (path.IsError)
            return Error(call, path.Error);

        var resolved = _fs.ResolvePath(path.Value);
        if (resolved.IsError)
            return Error(call, resolved.Error);

        var gate = WriteFileGates.GetOrAdd(resolved.Value, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var exists = await _fs.FileExistsAsync(path.Value, cancellationToken).ConfigureAwait(false);
            if (exists.IsError)
                return Error(call, exists.Error);

            if (!exists.Value
                && !(doc.RootElement.TryGetProperty("content", out var fullContentProp)
                     && fullContentProp.ValueKind == JsonValueKind.String))
            {
                return Error(call, $"File not found: {path.Value}");
            }

            if (doc.RootElement.TryGetProperty("content", out var contentProp)
                && contentProp.ValueKind == JsonValueKind.String
                && !doc.RootElement.TryGetProperty("old_text", out _)
                && !doc.RootElement.TryGetProperty("edits", out _))
            {
                var full = contentProp.GetString() ?? "";
                // Change Stream only: an unreadable prior file logs as a full-text Overwritten, never fails the write.
                string? prior = null;
                if (exists.Value)
                {
                    var priorRead = await _fs.ReadAllTextAsync(path.Value, cancellationToken).ConfigureAwait(false);
                    if (priorRead.IsSuccess)
                        prior = priorRead.Value;
                }

                var written = await _fs.WriteAllTextAsync(path.Value, full, cancellationToken)
                    .ConfigureAwait(false);
                if (written.IsError)
                    return Error(call, written.Error);

                await RecordFileChangeAsync(
                        "WriteFile", path.Value, prior, full,
                        exists.Value ? DysonFileChangeKind.Overwritten : DysonFileChangeKind.Created,
                        null, cancellationToken)
                    .ConfigureAwait(false);
                return Ok(call, $"Wrote full content to {path.Value} ({full.Length} chars).");
            }

            var read = await _fs.ReadAllTextAsync(path.Value, cancellationToken).ConfigureAwait(false);
            if (read.IsError)
                return Error(call, read.Error);

            var text = read.Value;
            var edits = new List<DysonTextEditApplier.Edit>();
            var defaultReplaceAll = GetBool(doc.RootElement, "replace_all");

            if (doc.RootElement.TryGetProperty("old_text", out var oldProp)
                && doc.RootElement.TryGetProperty("new_text", out var newProp))
            {
                edits.Add(new(oldProp.GetString() ?? "", newProp.GetString() ?? "", defaultReplaceAll));
            }

            if (doc.RootElement.TryGetProperty("edits", out var editsArr)
                && editsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var edit in editsArr.EnumerateArray())
                {
                    if (!edit.TryGetProperty("old_text", out var o) || !edit.TryGetProperty("new_text", out var n))
                        continue;
                    var itemReplaceAll = edit.TryGetProperty("replace_all", out var ra)
                        ? ra.ValueKind == JsonValueKind.True
                        : defaultReplaceAll;
                    edits.Add(new(o.GetString() ?? "", n.GetString() ?? "", itemReplaceAll));
                }
            }

            if (edits.Count == 0)
                return Error(call, "WriteFile: provide content, or old_text/new_text, or edits[].");

            var batch = DysonTextEditApplier.TryApplyEdits(text, edits);
            if (batch.IsError)
            {
                var failure = batch.Error.Failure;
                return Error(
                    call,
                    failure.Kind == DysonTextEditApplier.FailureKind.EmptyOldText
                        ? "WriteFile: old_text must be non-empty."
                        : $"WriteFile: {failure.Message} ({path.Value})");
            }

            text = batch.Value.Content;
            var appliedEdits = edits.Count;
            var replacementCount = batch.Value.ReplacementCount;

            var saved = await _fs.WriteAllTextAsync(path.Value, text, cancellationToken).ConfigureAwait(false);
            if (saved.IsError)
                return Error(call, saved.Error);

            await RecordFileChangeAsync("WriteFile", path.Value, read.Value, text, DysonFileChangeKind.Edited, null, cancellationToken).ConfigureAwait(false);
            return Ok(
                call,
                $"Applied {appliedEdits} edit(s) ({replacementCount} replacement(s)) to {path.Value}.");
        }
        finally
        {
            gate.Release();
        }
    }

    private const int GrepMaxLineChars = 400;
    private const int GrepMaxResultChars = 48 * 1024;
    private const int LoadBinaryMaxBytes = 5 * 1024 * 1024;
    private const int ConvertImageMaxBytes = 50 * 1024 * 1024;
    private const int GrepBinarySniffBytes = 512;

    // ponytail: fixed IO depth per Grep call, not per disk; upgrade = measured depth if this clamp shows up in profiles.
    private static readonly int GrepIoConcurrency =
        Math.Clamp(Environment.ProcessorCount * 2, 8, 64);

    private static readonly HashSet<string> GrepExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", ".vs", "packages", ".idea", "dist",
        "__pycache__", ".hg", ".svn", ".tox", ".venv", "venv",
    };

    private static readonly HashSet<string> GrepImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp", ".tif", ".tiff",
    };

    private static readonly HashSet<string> GrepBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dll", ".exe", ".pdb", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".bmp",
        ".tif", ".tiff", ".pak", ".bin", ".so", ".dylib", ".o", ".a", ".lib", ".wasm",
        ".zip", ".7z", ".rar", ".gz", ".tar", ".bz2", ".xz", ".class", ".jar", ".nupkg",
        ".snupkg", ".ttf", ".otf", ".woff", ".woff2", ".eot", ".mp3", ".mp4", ".wav",
        ".avi", ".mov", ".webm", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".sqlite", ".db", ".dat", ".cache", ".ilk", ".exp", ".suo", ".user", ".vsidx",
    };

    private async Task<DysonToolCallResult> GrepAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var pattern = RequireString(doc.RootElement, "pattern");
        if (pattern.IsError)
            return Error(call, pattern.Error);

        var searchPath = doc.RootElement.TryGetProperty("path", out var pathProp)
            ? pathProp.GetString() ?? "."
            : ".";
        var glob = doc.RootElement.TryGetProperty("glob", out var globProp)
            ? globProp.GetString()
            : null;
        var caseInsensitive = doc.RootElement.TryGetProperty("caseInsensitive", out var ci)
            && ci.ValueKind == JsonValueKind.True;
        var maxMatches = GetInt(doc.RootElement, "maxMatches") ?? 100;

        var resolved = _fs.ResolvePath(searchPath);
        if (resolved.IsError)
            return Error(call, resolved.Error);

        Regex regex;
        try
        {
            regex = new Regex(
                pattern.Value,
                (caseInsensitive ? RegexOptions.IgnoreCase : RegexOptions.None)
                | RegexOptions.Compiled,
                TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return Error(call, $"Invalid regex: {ex.Message}");
        }

        var literal = !caseInsensitive && IsGrepLiteralPattern(pattern.Value);
        using var io = new SemaphoreSlim(GrepIoConcurrency, GrepIoConcurrency);

        List<string> paths;
        var fileExists = await _fs.FileExistsAsync(searchPath, cancellationToken).ConfigureAwait(false);
        var dirExists = await _fs.DirectoryExistsAsync(searchPath, cancellationToken).ConfigureAwait(false);
        if (fileExists.IsSuccess && fileExists.Value)
        {
            var relResult = _fs.GetRelativePath(resolved.Value);
            if (relResult.IsError)
                return Error(call, relResult.Error);
            paths = [relResult.Value];
        }
        else if (dirExists.IsSuccess && dirExists.Value)
        {
            var bag = new ConcurrentBag<string>();
            var globPattern = string.IsNullOrWhiteSpace(glob) ? "*" : glob;
            await WalkGrepFilesAsync(searchPath, globPattern, bag, io, cancellationToken)
                .ConfigureAwait(false);
            paths = [.. bag];
            paths.Sort(StringComparer.Ordinal);
        }
        else
        {
            return Error(call, $"Path not found: {searchPath}");
        }

        var sb = new StringBuilder();
        var matches = 0;
        var binaryHits = 0;
        var cappedByChars = false;
        using var capCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        for (var offset = 0; offset < paths.Count && matches < maxMatches && !cappedByChars; offset += GrepIoConcurrency)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(GrepIoConcurrency, paths.Count - offset);
            var slotHits = new List<GrepHit>[count];
            var slotDone = new bool[count];
            var nextSlot = 0;
            var gate = new object();

            void Drain()
            {
                while (nextSlot < count && slotDone[nextSlot])
                {
                    var slot = slotHits[nextSlot] ?? [];
                    foreach (var hit in slot)
                    {
                        if (matches >= maxMatches)
                        {
                            capCts.Cancel();
                            return;
                        }

                        var formatted = FormatGrepHit(hit);
                        if (sb.Length + formatted.Length + 1 > GrepMaxResultChars)
                        {
                            cappedByChars = true;
                            capCts.Cancel();
                            return;
                        }

                        sb.AppendLine(formatted);
                        matches++;
                        if (hit.Kind != GrepFileKind.Text)
                            binaryHits++;
                        if (matches >= maxMatches)
                        {
                            capCts.Cancel();
                            return;
                        }
                    }

                    nextSlot++;
                }
            }

            var window = new Task[count];
            for (var i = 0; i < count; i++)
            {
                var index = i;
                var rel = paths[offset + index];
                window[index] = ScanSlotAsync(rel, index);
            }

            await WhenAllGrepAsync(window, cancellationToken, ignoreCapCancellation: true)
                .ConfigureAwait(false);

            lock (gate)
                Drain();

            async Task ScanSlotAsync(string rel, int index)
            {
                List<GrepHit> found;
                try
                {
                    found = await SearchGrepFileAsync(
                            rel,
                            literal,
                            pattern.Value,
                            regex,
                            maxMatches,
                            io,
                            cancellationToken,
                            capCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    found = [];
                }

                lock (gate)
                {
                    slotHits[index] = found;
                    slotDone[index] = true;
                    Drain();
                }
            }
        }

        if (matches == 0)
            return Ok(call, "No matches.");

        if (binaryHits > 0)
            sb.AppendLine("Use LoadBinary to inspect binary/image files (PDFs: ConvertImage pages to PNG first).");

        var text = sb.ToString().TrimEnd();
        if (matches >= maxMatches)
            text += $"\n… capped at {maxMatches} matches";
        else if (cappedByChars)
            text += $"\n… capped at {GrepMaxResultChars} chars";

        return Ok(call, text);
    }

    private async Task WalkGrepFilesAsync(
        string relativeDir,
        string globPattern,
        ConcurrentBag<string> files,
        SemaphoreSlim io,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await io.WaitAsync(cancellationToken).ConfigureAwait(false);
        Result<IReadOnlyList<DysonWorkspaceEntry>, string> entries;
        try
        {
            entries = await _fs.EnumerateEntriesAsync(relativeDir, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            io.Release();
        }

        if (entries.IsError)
            return;

        var children = new List<Task>();
        foreach (var entry in entries.Value)
        {
            var childRel = CombineWorkspaceRelative(relativeDir, entry.Name);
            if (entry.IsDirectory)
            {
                if (GrepExcludedDirNames.Contains(entry.Name))
                    continue;
                children.Add(WalkGrepFilesAsync(childRel, globPattern, files, io, cancellationToken));
                continue;
            }

            if (!MatchesSimpleGlob(entry.Name, globPattern))
                continue;

            var resolved = _fs.ResolvePath(childRel);
            if (resolved.IsSuccess)
                files.Add(childRel);
        }

        if (children.Count > 0)
            await WhenAllGrepAsync(children, cancellationToken, ignoreCapCancellation: false)
                .ConfigureAwait(false);
    }

    private async Task<List<GrepHit>> SearchGrepFileAsync(
        string rel,
        bool literal,
        string pattern,
        Regex regex,
        int maxMatches,
        SemaphoreSlim io,
        CancellationToken callerToken,
        CancellationToken capToken)
    {
        var entered = false;
        var hits = new List<GrepHit>();
        try
        {
            await io.WaitAsync(capToken).ConfigureAwait(false);
            entered = true;
            callerToken.ThrowIfCancellationRequested();

            var kind = await ClassifyGrepFileAsync(rel, capToken).ConfigureAwait(false);
            if (kind is GrepFileKind.Binary or GrepFileKind.Image)
            {
                if (!GrepLineMatches(literal, pattern, regex, rel))
                    return [];
                return [new GrepHit(rel, 0, "", kind)];
            }

            var localChars = 0;
            var read = await _fs.ForEachTextLineAsync(rel, (lineNumber, line) =>
            {
                if (callerToken.IsCancellationRequested)
                    callerToken.ThrowIfCancellationRequested();
                if (capToken.IsCancellationRequested)
                    return false;
                if (!GrepLineMatches(literal, pattern, regex, line))
                    return true;

                var content = TruncateGrepLine(line, GrepMaxLineChars);
                hits.Add(new GrepHit(rel, lineNumber, content, GrepFileKind.Text));
                localChars += rel.Length + content.Length + 8;
                return hits.Count < maxMatches && localChars <= GrepMaxResultChars;
            }, capToken).ConfigureAwait(false);

            if (read.IsError)
                return [];
            return hits;
        }
        catch (OperationCanceledException)
        {
            if (callerToken.IsCancellationRequested)
                throw;
            return hits;
        }
        finally
        {
            if (entered)
                io.Release();
        }
    }

    private static async Task WhenAllGrepAsync(
        IEnumerable<Task> tasks,
        CancellationToken callerToken,
        bool ignoreCapCancellation)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Exception? timeout = null;
            Exception? other = null;
            var sawCancel = false;
            foreach (var inner in FlattenGrepExceptions(ex))
            {
                if (inner is RegexMatchTimeoutException)
                    timeout ??= inner;
                else if (inner is OperationCanceledException)
                    sawCancel = true;
                else
                    other ??= inner;
            }

            if (timeout is not null)
                throw timeout;
            if (other is not null)
                throw other;
            if (callerToken.IsCancellationRequested || !ignoreCapCancellation || !sawCancel)
                throw new OperationCanceledException(callerToken);
        }
    }

    private static IEnumerable<Exception> FlattenGrepExceptions(Exception ex)
    {
        if (ex is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
                yield return inner;
            yield break;
        }

        yield return ex;
    }

    private static bool IsGrepLiteralPattern(string pattern)
    {
        foreach (var c in pattern)
        {
            if (c is '.' or '^' or '$' or '*' or '+' or '?' or '(' or ')' or '[' or ']' or '{' or '}' or '\\' or '|')
                return false;
        }

        return true;
    }

    private static bool GrepLineMatches(bool literal, string pattern, Regex regex, string text) =>
        literal
            ? text.Contains(pattern, StringComparison.Ordinal)
            : regex.IsMatch(text);

    private readonly record struct GrepHit(string Rel, int Line, string Text, GrepFileKind Kind);

    private static string FormatGrepHit(GrepHit hit) =>
        hit.Kind == GrepFileKind.Text
            ? $"{hit.Rel}:{hit.Line}:{hit.Text}"
            : $"{(hit.Kind == GrepFileKind.Image ? "image" : "binary")}\t{hit.Rel}";

    private async Task<DysonToolCallResult> LoadBinaryAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var path = RequireString(doc.RootElement, "path");
        if (path.IsError)
            return Error(call, path.Error);

        var exists = await _fs.FileExistsAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (exists.IsError)
            return Error(call, exists.Error);
        if (!exists.Value)
            return Error(call, $"File not found: {path.Value}");

        var head = await _fs.ReadFileHeadAsync(path.Value, DysonPdf.HeadBytes, cancellationToken).ConfigureAwait(false);
        if (head.IsError)
            return Error(call, head.Error);
        if (DysonPdf.IsPdf(path.Value, head.Value))
            return Error(call, LoadBinaryPdfRejection(path.Value));

        var length = await _fs.GetFileLengthAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (length.IsError)
            return Error(call, length.Error);
        if (length.Value > LoadBinaryMaxBytes)
        {
            return Error(call,
                $"LoadBinary: file is {length.Value} bytes; max is {LoadBinaryMaxBytes} bytes.");
        }

        var bytes = await _fs.ReadAllBytesAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (bytes.IsError)
            return Error(call, bytes.Error);

        var fileName = Path.GetFileName(path.Value.Replace('/', Path.DirectorySeparatorChar));
        var extension = Path.GetExtension(fileName);
        var mimeType = MimeTypeFromExtension(extension);
        var payload = bytes.Value;
        string? convertedFromMimeType = null;

        if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            && !DysonImageNormalize.IsProviderNativeImageMime(mimeType))
        {
            try
            {
                var normalized = DysonImageNormalize.ToPngMaxEdge(
                    payload,
                    readFormat: DysonImageNormalize.TryMagickFormatFromImageMime(mimeType));
                convertedFromMimeType = mimeType;
                payload = normalized.Bytes;
                mimeType = "image/png";
                var baseName = Path.GetFileNameWithoutExtension(fileName);
                if (string.IsNullOrEmpty(baseName))
                    baseName = "image";
                fileName = baseName + ".png";
                extension = ".png";
            }
            catch (Exception ex) when (ex is MagickException or ArgumentException or ArgumentOutOfRangeException)
            {
                return Error(call,
                    $"LoadBinary: could not convert {fileName} ({mimeType}) to PNG: {ex.Message}");
            }
        }

        var attachment = new DysonBinaryAttachment
        {
            FileName = fileName,
            Extension = extension,
            MimeType = mimeType,
            Base64Data = Convert.ToBase64String(payload),
        };

        object ackPayload = convertedFromMimeType is null
            ? new
            {
                path = path.Value.Replace('\\', '/'),
                fileName,
                extension,
                mimeType,
                byteLength = payload.Length,
            }
            : new
            {
                path = path.Value.Replace('\\', '/'),
                fileName,
                extension,
                mimeType,
                byteLength = payload.Length,
                convertedFromMimeType,
                convertedToMimeType = "image/png",
            };

        return await AttachVisionOrRequireStorageAsync(
                call,
                attachment,
                JsonSerializer.Serialize(ackPayload),
                cancellationToken)
            .ConfigureAwait(false);
    }

    internal static string LoadBinaryPdfRejection(string path, string toolName = "LoadBinary")
    {
        var rel = path.Replace('\\', '/');
        var stem = Path.GetFileNameWithoutExtension(rel);
        if (string.IsNullOrEmpty(stem))
            stem = "page";
        return $"{toolName}: PDF files can't be loaded directly. Call ConvertImage with inputFile \"{rel}\", " +
            $"outputFile \".dyson/temp/pdf/{stem}.png\", desiredFormat \"png\" and pages \"1\" " +
            $"(or e.g. \"1-3\"; max {DysonPdf.MaxPagesPerCall} per call), then LoadBinary the resulting PNG(s).";
    }

    /// <summary>
    /// Non-image attachments (dll etc.) pass through. Images require
    /// <see cref="DysonAgentSessionConfig.FileStorage"/> and a successful
    /// <see cref="DysonS3FileStorage.EnsureRemoteUrlAsync"/> before the
    /// BinaryAttachment is returned — no data-URL fallback.
    /// </summary>
    private async Task<DysonToolCallResult> AttachVisionOrRequireStorageAsync(
        DysonToolCall call,
        DysonBinaryAttachment attachment,
        string ackJson,
        CancellationToken cancellationToken)
    {
        if (!attachment.IsImage)
            return Ok(call, ackJson, attachment);

        var storage = await _session.Config.ResolveFileStorageAsync(cancellationToken).ConfigureAwait(false);
        if (storage.IsError)
            return Error(call, storage.Error);
        if (storage.Value is null)
            return Error(call, DysonS3FileStorage.NotConfiguredMessage);

        var uploaded = await storage.Value
            .EnsureRemoteUrlAsync(attachment, cancellationToken)
            .ConfigureAwait(false);
        if (uploaded.IsError)
            return Error(call, uploaded.Error);

        return Ok(call, ackJson, attachment);
    }

    private async Task<DysonToolCallResult> ConvertImageAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));

        var inputFile = RequireString(doc.RootElement, "inputFile");
        if (inputFile.IsError)
            return Error(call, inputFile.Error);

        var outputArg = RequireString(doc.RootElement, "outputFile");
        if (outputArg.IsError)
            return Error(call, outputArg.Error);

        // One normalized target for both branches; rooted / ../ escapes fail the shared work-root check up front.
        var outputFile = outputArg.Value.Replace('\\', '/');
        var outputResolved = _fs.ResolvePath(outputFile);
        if (outputResolved.IsError)
            return Error(call, $"ConvertImage: outputFile: {outputResolved.Error}");

        var inputResolved = _fs.ResolvePath(inputFile.Value);
        if (inputResolved.IsError)
            return Error(call, inputResolved.Error);
        if (string.Equals(
                inputResolved.Value,
                outputResolved.Value,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return Error(call, "ConvertImage: outputFile must differ from inputFile.");
        }

        var desiredFormat = RequireString(doc.RootElement, "desiredFormat");
        if (desiredFormat.IsError)
            return Error(call, desiredFormat.Error);

        var quality = GetInt(doc.RootElement, "quality") ?? DysonImageConvert.DefaultQuality;
        if (quality is < 1 or > 100)
        {
            return Error(call,
                $"ConvertImage: quality must be 1–100 (got {quality}).");
        }

        var overwrite = GetBool(doc.RootElement, "overwrite");

        var inputExists = await _fs.FileExistsAsync(inputFile.Value, cancellationToken).ConfigureAwait(false);
        if (inputExists.IsError)
            return Error(call, inputExists.Error);
        if (!inputExists.Value)
            return Error(call, $"File not found: {inputFile.Value}");

        var length = await _fs.GetFileLengthAsync(inputFile.Value, cancellationToken).ConfigureAwait(false);
        if (length.IsError)
            return Error(call, length.Error);
        if (length.Value > ConvertImageMaxBytes)
        {
            return Error(call,
                $"ConvertImage: file is {length.Value} bytes; max is {ConvertImageMaxBytes} bytes.");
        }

        var bytes = await _fs.ReadAllBytesAsync(inputFile.Value, cancellationToken).ConfigureAwait(false);
        if (bytes.IsError)
            return Error(call, bytes.Error);

        if (DysonPdf.IsPdf(inputFile.Value, bytes.Value.AsSpan(0, Math.Min(DysonPdf.HeadBytes, bytes.Value.Length))))
        {
            return await ConvertPdfAsync(
                    call, doc.RootElement, inputFile.Value, outputFile, desiredFormat.Value, quality, overwrite, bytes.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        var outputExists = await _fs.FileExistsAsync(outputFile, cancellationToken).ConfigureAwait(false);
        if (outputExists.IsError)
            return Error(call, outputExists.Error);
        if (outputExists.Value && !overwrite)
            return Error(call, $"File already exists: {outputFile}");

        var extension = Path.GetExtension(
            Path.GetFileName(inputFile.Value.Replace('/', Path.DirectorySeparatorChar)));
        var readFormat = DysonImageConvert.TryMagickFormatFromExtension(extension);

        var converted = DysonImageConvert.Convert(
            bytes.Value,
            desiredFormat.Value,
            quality,
            readFormat);
        if (converted.IsError)
            return Error(call, $"ConvertImage: {converted.Error}");

        var written = await _fs.WriteAllBytesAsync(outputFile, converted.Value.Bytes, cancellationToken)
            .ConfigureAwait(false);
        if (written.IsError)
            return Error(call, written.Error);

        await RecordFileChangeAsync("ConvertImage", outputFile, null, null, DysonFileChangeKind.Binary, converted.Value.Bytes.Length, cancellationToken).ConfigureAwait(false);

        var ack = new
        {
            inputFile = inputFile.Value.Replace('\\', '/'),
            outputFile,
            desiredFormat = converted.Value.DesiredFormat,
            quality = converted.Value.Quality,
            byteLength = converted.Value.Bytes.Length,
            width = converted.Value.Width,
            height = converted.Value.Height,
            inputByteLength = bytes.Value.Length,
        };

        return Ok(call, JsonSerializer.Serialize(ack));
    }

    /// <summary>
    /// ConvertImage PDF branch: render <c>pages</c> at <c>dpi</c> via <see cref="DysonPdf"/>, re-encode to
    /// desiredFormat, write one file per page (single page → outputFile; several → {stem}-p{N}{ext}).
    /// Every target is overwrite-checked before anything is written.
    /// </summary>
    private async Task<DysonToolCallResult> ConvertPdfAsync(
        DysonToolCall call,
        JsonElement args,
        string inputFile,
        string outputFile,
        string desiredFormat,
        int quality,
        bool overwrite,
        byte[] pdf,
        CancellationToken cancellationToken)
    {
        var format = DysonImageConvert.TryParseDesiredFormat(desiredFormat);
        if (format.IsError)
            return Error(call, $"ConvertImage: {format.Error}");

        var dpi = GetInt(args, "dpi") ?? DysonPdf.DefaultDpi;
        if (dpi is < DysonPdf.MinDpi or > DysonPdf.MaxDpi)
            return Error(call, $"ConvertImage: dpi must be {DysonPdf.MinDpi}–{DysonPdf.MaxDpi} (got {dpi}).");

        var pagesSpec = GetOptionalString(args, "pages")
            ?? (args.TryGetProperty("pages", out var pagesProp) && pagesProp.ValueKind == JsonValueKind.Number
                ? pagesProp.GetRawText()
                : null);
        var rendered = await Task.Run(() => DysonPdf.RenderPages(pdf, pagesSpec, dpi), cancellationToken)
            .ConfigureAwait(false);
        if (rendered.IsError)
            return Error(call, $"ConvertImage: {rendered.Error}");

        var pages = rendered.Value;
        var outputRel = outputFile.Replace('\\', '/');
        var slash = outputRel.LastIndexOf('/');
        var dir = slash < 0 ? "" : outputRel[..(slash + 1)];
        var name = outputRel[(slash + 1)..];
        var ext = Path.GetExtension(name);
        var stem = name[..^ext.Length];
        var targets = pages.Count == 1
            ? [outputFile]
            : pages.Select(p => $"{dir}{stem}-p{p.Page}{ext}").ToArray();

        foreach (var target in targets)
        {
            var exists = await _fs.FileExistsAsync(target, cancellationToken).ConfigureAwait(false);
            if (exists.IsError)
                return Error(call, exists.Error);
            if (exists.Value && !overwrite)
                return Error(call, $"File already exists: {target}");
        }

        var canonical = DysonImageConvert.CanonicalFormatId(desiredFormat);
        var encoded = new List<(string Target, int Page, byte[] Bytes, int Width, int Height)>(pages.Count);
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (canonical == "png")
            {
                encoded.Add((targets[i], page.Page, page.Png, page.Width, page.Height));
                continue;
            }

            var converted = DysonImageConvert.Convert(page.Png, desiredFormat, quality, MagickFormat.Png);
            if (converted.IsError)
                return Error(call, $"ConvertImage: page {page.Page}: {converted.Error}");
            encoded.Add((targets[i], page.Page, converted.Value.Bytes, converted.Value.Width, converted.Value.Height));
        }

        foreach (var item in encoded)
        {
            var written = await _fs.WriteAllBytesAsync(item.Target, item.Bytes, cancellationToken).ConfigureAwait(false);
            if (written.IsError)
                return Error(call, written.Error);
            await RecordFileChangeAsync("ConvertImage", item.Target, null, null, DysonFileChangeKind.Binary, item.Bytes.Length, cancellationToken).ConfigureAwait(false);
        }

        var first = encoded[0];
        var ack = new
        {
            inputFile = inputFile.Replace('\\', '/'),
            outputFile = first.Target.Replace('\\', '/'),
            pageCount = encoded.Count,
            dpi,
            desiredFormat = canonical,
            quality,
            byteLength = first.Bytes.Length,
            width = first.Width,
            height = first.Height,
            inputByteLength = pdf.Length,
            outputs = encoded.Select(e => new
            {
                outputFile = e.Target.Replace('\\', '/'),
                page = e.Page,
                width = e.Width,
                height = e.Height,
                byteLength = e.Bytes.Length,
            }).ToArray(),
        };

        return Ok(call, JsonSerializer.Serialize(ack));
    }

    private enum GrepFileKind
    {
        Text,
        Binary,
        Image,
    }

    internal static string MimeTypeFromExtension(string? extension)
    {
        if (string.IsNullOrEmpty(extension))
            return "application/octet-stream";

        return extension.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".ico" => "image/x-icon",
            ".bmp" => "image/bmp",
            ".tif" or ".tiff" => "image/tiff",
            ".svg" => "image/svg+xml",
            ".json" => "application/json",
            ".txt" => "text/plain",
            ".html" or ".htm" => "text/html",
            ".css" => "text/css",
            ".js" => "application/javascript",
            ".wasm" => "application/wasm",
            ".zip" => "application/zip",
            ".dll" or ".exe" => "application/octet-stream",
            _ => "application/octet-stream",
        };
    }

    private async Task<GrepFileKind> ClassifyGrepFileAsync(
        string workspaceRelativePath,
        CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(workspaceRelativePath);
        if (GrepImageExtensions.Contains(ext))
            return GrepFileKind.Image;
        if (GrepBinaryExtensions.Contains(ext))
            return GrepFileKind.Binary;

        if (await FileLooksBinaryByNulSniffAsync(workspaceRelativePath, cancellationToken).ConfigureAwait(false))
            return GrepFileKind.Binary;

        return GrepFileKind.Text;
    }

    private async Task<bool> FileLooksBinaryByNulSniffAsync(
        string workspaceRelativePath,
        CancellationToken cancellationToken)
    {
        var head = await _fs.ReadFileHeadAsync(workspaceRelativePath, GrepBinarySniffBytes, cancellationToken)
            .ConfigureAwait(false);
        if (head.IsError)
            return true;

        foreach (var b in head.Value)
        {
            if (b == 0)
                return true;
        }

        return false;
    }

    /// <summary>Minimal <c>*</c> / <c>?</c> matcher for file names (same role as Directory.EnumerateFiles pattern).</summary>
    private static bool MatchesSimpleGlob(string fileName, string pattern)
    {
        if (pattern is "*" or "*.*")
            return true;

        try
        {
            return Path.GetFileName(fileName).Equals(
                       Path.GetFileName(pattern),
                       StringComparison.OrdinalIgnoreCase)
                   || System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(
                       pattern,
                       fileName,
                       ignoreCase: OperatingSystem.IsWindows());
        }
        catch
        {
            return false;
        }
    }

    private static string TruncateGrepLine(string line, int maxChars)
    {
        if (line.Length <= maxChars)
            return line;
        return line[..maxChars] + "…";
    }

    private async Task<DysonToolCallResult> ListDirectoryAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var path = RequireString(doc.RootElement, "path");
        if (path.IsError)
            return Error(call, path.Error);

        var recursive = doc.RootElement.TryGetProperty("recursive", out var r)
            && r.ValueKind == JsonValueKind.True;

        var dirExists = await _fs.DirectoryExistsAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (dirExists.IsError)
            return Error(call, dirExists.Error);
        if (!dirExists.Value)
            return Error(call, $"Directory not found: {path.Value}");

        var lines = new List<string>();
        if (!recursive)
        {
            var entries = await _fs.EnumerateEntriesAsync(path.Value, cancellationToken).ConfigureAwait(false);
            if (entries.IsError)
                return Error(call, entries.Error);

            foreach (var entry in entries.Value.Take(500))
            {
                var childRel = CombineWorkspaceRelative(path.Value, entry.Name);
                var kind = entry.IsDirectory ? "dir" : "file";
                lines.Add($"{kind}\t{childRel.Replace('\\', '/')}");
            }
        }
        else
        {
            var stack = new Stack<string>();
            stack.Push(path.Value);
            while (stack.Count > 0 && lines.Count < 500)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = stack.Pop();
                var entries = await _fs.EnumerateEntriesAsync(current, cancellationToken).ConfigureAwait(false);
                if (entries.IsError)
                    continue;

                foreach (var entry in entries.Value)
                {
                    if (lines.Count >= 500)
                        break;

                    var childRel = CombineWorkspaceRelative(current, entry.Name);
                    var kind = entry.IsDirectory ? "dir" : "file";
                    lines.Add($"{kind}\t{childRel.Replace('\\', '/')}");
                    if (entry.IsDirectory)
                        stack.Push(childRel);
                }
            }
        }

        var text = string.Join('\n', lines);
        return Ok(call, string.IsNullOrEmpty(text) ? "(empty)" : text);
    }

    private static string CombineWorkspaceRelative(string parent, string name)
    {
        if (string.IsNullOrEmpty(parent) || parent is "." or "./")
            return name.Replace('\\', '/');
        return $"{parent.TrimEnd('/').Replace('\\', '/')}/{name.Replace('\\', '/')}";
    }

    private async Task<DysonToolCallResult> CreateDirectoryAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var path = RequireString(doc.RootElement, "path");
        if (path.IsError)
            return Error(call, path.Error);

        // createParents is accepted for schema compatibility; CreateDirectory always creates parents.
        _ = !doc.RootElement.TryGetProperty("createParents", out var cp)
            || cp.ValueKind != JsonValueKind.False;

        var created = await _fs.CreateDirectoryAsync(path.Value, cancellationToken).ConfigureAwait(false);
        if (created.IsError)
            return Error(call, created.Error);

        return Ok(call, $"Created directory {path.Value}.");
    }

    private async Task<DysonToolCallResult> ShellExecuteAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var shellName = RequireString(doc.RootElement, "shell");
        if (shellName.IsError)
            return Error(call, shellName.Error);

        var command = RequireString(doc.RootElement, "command");
        if (command.IsError)
            return Error(call, command.Error);

        var resolve = ResolveConfiguredShell(shellName.Value);
        if (resolve.IsError)
            return Error(call, resolve.Error);

        var workDirRel = doc.RootElement.TryGetProperty("workingDirectory", out var wdProp)
            ? wdProp.GetString()
            : null;
        var workDir = string.IsNullOrWhiteSpace(workDirRel)
            ? Result<string, string>.AsValue(WorkRoot)
            : _fs.ResolvePath(workDirRel);
        if (workDir.IsError)
            return Error(call, workDir.Error);

        var dirExists = await _fs.DirectoryExistsAsync(
            string.IsNullOrWhiteSpace(workDirRel) ? "." : workDirRel!,
            cancellationToken).ConfigureAwait(false);
        if (dirExists.IsError)
            return Error(call, dirExists.Error);
        if (!dirExists.Value)
            return Error(call, $"Working directory not found: {workDirRel ?? "."}");

        var parsedTimeout = GetInt(doc.RootElement, "timeoutMs");
        if (parsedTimeout is null or <= 0)
            return Error(call, "ShellExecute: timeoutMs (integer > 0) is required.");

        var run = await DysonWindowsShell
            .ExecuteWithPathAsync(
                resolve.Value.ExecutablePath,
                command.Value,
                workDir.Value,
                parsedTimeout.Value,
                cancellationToken,
                resolve.Value.FixedArgs,
                ShellPromotionFor(_session.Mode, _workDirectoryId, resolve.Value.Name))
            .ConfigureAwait(false);
        if (run.IsError)
            return Error(call, run.Error);

        if (DysonVcsCommandDetector.InvokesVcs(shellName.Value, command.Value))
            PublishVcsCommandRan();

        var r = run.Value;
        var sb = new StringBuilder();
        sb.Append("exitCode=");
        sb.Append(r.ExitCode);
        if (r.TimedOut)
            sb.Append(" timedOut=true");
        if (r.PromotedShellId is int promotedId)
        {
            sb.Append(" promotedToLongRunningShell id=").Append(promotedId).Append(" (")
                .Append(r.TimedOut ? "still running past timeoutMs" : "background process still running")
                .Append("; use ReadLongRunningShellTail / WaitForLongRunningShellCompletion / AbortLongRunningShell with this id)");
        }

        sb.AppendLine();
        if (!string.IsNullOrEmpty(r.Stdout))
        {
            sb.AppendLine("--- stdout ---");
            sb.AppendLine(r.Stdout.TrimEnd());
        }

        if (!string.IsNullOrEmpty(r.Stderr))
        {
            sb.AppendLine("--- stderr ---");
            sb.AppendLine(r.Stderr.TrimEnd());
        }

        if (r.StdoutTruncated)
            sb.AppendLine($"… truncated (stdout captured {DysonToolResultLimits.MaxShellStreamBytes} bytes)");
        if (r.StderrTruncated)
            sb.AppendLine($"… truncated (stderr captured {DysonToolResultLimits.MaxShellStreamBytes} bytes)");

        var content = sb.ToString().TrimEnd();
        if (string.IsNullOrEmpty(content))
            content = "(no output)";

        // Soft Plan gate: command already ran; reinforce read-only shell policy in the result.
        var planMode = string.Equals(_session.Mode, DysonAgentModes.Plan, StringComparison.OrdinalIgnoreCase);
        content = DysonMcpPipeline.PrefixPlanShellWarning(planMode, content);

        // A promoted timeout is not a failure: the process lives on as a long-running shell.
        var failed = r.TimedOut ? r.PromotedShellId is null : r.ExitCode != 0;
        return failed ? Error(call, content) : Ok(call, content);
    }

    /// <summary>
    /// Read-only modes keep kill-on-timeout: a promoted run outlives the call, which they must not leave behind.
    /// </summary>
    internal static DysonShellPromotion? ShellPromotionFor(string? mode, Guid workDirectoryId, string shellName) =>
        workDirectoryId == Guid.Empty || NoShellPromotionModes.Contains(mode ?? "", StringComparer.OrdinalIgnoreCase)
            ? null
            : new DysonShellPromotion(workDirectoryId, shellName);

    private static readonly string[] NoShellPromotionModes =
    [
        DysonAgentModes.Ask,
        DysonAgentModes.Plan,
        DysonAgentModes.Explore,
        DysonAgentModes.BugReview,
        DysonAgentModes.SecurityReview,
    ];

    private async Task<DysonToolCallResult> StartLongRunningShellAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var shellName = RequireString(doc.RootElement, "shell");
        if (shellName.IsError)
            return Error(call, shellName.Error);

        var command = RequireString(doc.RootElement, "command");
        if (command.IsError)
            return Error(call, command.Error);

        var resolve = ResolveConfiguredShell(shellName.Value);
        if (resolve.IsError)
            return Error(call, resolve.Error);

        var workDirRel = doc.RootElement.TryGetProperty("workingDirectory", out var wdProp)
            ? wdProp.GetString()
            : null;
        var workDir = string.IsNullOrWhiteSpace(workDirRel)
            ? Result<string, string>.AsValue(WorkRoot)
            : _fs.ResolvePath(workDirRel);
        if (workDir.IsError)
            return Error(call, workDir.Error);

        var dirExists = await _fs.DirectoryExistsAsync(
            string.IsNullOrWhiteSpace(workDirRel) ? "." : workDirRel!,
            cancellationToken).ConfigureAwait(false);
        if (dirExists.IsError)
            return Error(call, dirExists.Error);
        if (!dirExists.Value)
            return Error(call, $"Working directory not found: {workDirRel ?? "."}");

        var started = await DysonLongRunningShellRegistry
            .StartAsync(
                _workDirectoryId,
                resolve.Value.Name,
                resolve.Value.ExecutablePath,
                command.Value,
                workDir.Value,
                cancellationToken,
                resolve.Value.FixedArgs)
            .ConfigureAwait(false);
        if (started.IsError)
            return Error(call, started.Error);

        var info = started.Value;
        // Wall-clock 1s so early boot output lands in the ring (not ReadTail timeoutMs=1000,
        // which returns on the first pump signal).
        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);

        var tailText = "(no output)";
        var tail = await DysonLongRunningShellRegistry
            .ReadTailAsync(
                _workDirectoryId,
                info.Id,
                maxChars: 8 * 1024,
                sinceOffset: null,
                timeoutMs: 0,
                cancellationToken)
            .ConfigureAwait(false);
        if (!tail.IsError && !string.IsNullOrEmpty(tail.Value.Text))
            tailText = tail.Value.Text.TrimEnd();

        var content =
            $"longRunningShellId={info.Id}\nstatus={info.Status}\nshell={info.ShellName}\ncommand={info.Command}" +
            "\n---\n" +
            tailText;

        var planMode = string.Equals(_session.Mode, DysonAgentModes.Plan, StringComparison.OrdinalIgnoreCase);
        content = DysonMcpPipeline.PrefixPlanShellWarning(planMode, content);
        return Ok(call, content);
    }

    private DysonToolCallResult ListLongRunningShells(DysonToolCall call)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        var list = DysonLongRunningShellRegistry.List(_workDirectoryId, WorkRoot);
        if (list.Count == 0)
            return Ok(call, "[]");

        var sb = new StringBuilder();
        sb.Append('[');
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0)
                sb.Append(',');
            var s = list[i];
            var cmd = s.Command.Length > 80 ? s.Command[..80] + "…" : s.Command;
            sb.Append('{');
            sb.Append("\"id\":").Append(s.Id);
            sb.Append(",\"status\":\"").Append(s.Status).Append('"');
            sb.Append(",\"shell\":").Append(JsonSerializer.Serialize(s.ShellName));
            sb.Append(",\"command\":").Append(JsonSerializer.Serialize(cmd));
            if (s.ExitCode is int code)
                sb.Append(",\"exitCode\":").Append(code);
            sb.Append(",\"startedUtc\":\"").Append(s.StartedUtc.ToString("O")).Append('"');
            sb.Append('}');
        }

        sb.Append(']');
        return Ok(call, sb.ToString());
    }

    private Result<DysonConfiguredShellSpec, string> ResolveConfiguredShell(string shellName)
    {
        var available = _session.Config.AvailableShells;
        var match = available.FirstOrDefault(
            s => string.Equals(s.Name, shellName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            var listed = string.Join(", ", available.Select(s => s.Name));
            return Result<DysonConfiguredShellSpec, string>.AsError(
                string.IsNullOrEmpty(listed)
                    ? $"Shell '{shellName}' is not available for this session."
                    : $"Shell '{shellName}' is not available for this session. Available: {listed}.");
        }

        return Result<DysonConfiguredShellSpec, string>.AsValue(match);
    }

    private async Task<DysonToolCallResult> ReadLongRunningShellTailAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var id = GetInt(doc.RootElement, "longRunningShellId");
        if (id is null)
            return Error(call, "Missing required integer field 'longRunningShellId'.");

        var requested = GetInt(doc.RootElement, "maxChars") ?? 8 * 1024;
        var maxChars = Math.Clamp(requested, 1, DysonToolResultLimits.MaxLongRunningTailChars);
        var timeoutMs = GetInt(doc.RootElement, "timeoutMs") ?? 0;

        var tail = await DysonLongRunningShellRegistry
            .ReadTailAsync(_workDirectoryId, id.Value, maxChars, sinceOffset: null, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
        if (tail.IsError)
            return Error(call, tail.Error);

        var t = tail.Value;
        var sb = new StringBuilder();
        sb.Append("longRunningShellId=");
        sb.Append(id.Value);
        sb.Append(" status=");
        sb.Append(t.Status);
        if (t.ExitCode is int code)
        {
            sb.Append(" exitCode=");
            sb.Append(code);
        }

        sb.Append(" nextOffset=");
        sb.Append(t.NextOffset);
        sb.AppendLine();
        if (!string.IsNullOrEmpty(t.Text))
            sb.Append(t.Text.TrimEnd());
        else
            sb.Append("(no output)");

        return Ok(call, sb.ToString());
    }

    private async Task<DysonToolCallResult> AbortLongRunningShellAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var id = GetInt(doc.RootElement, "longRunningShellId");
        if (id is null)
            return Error(call, "Missing required integer field 'longRunningShellId'.");

        var timeoutMs = GetInt(doc.RootElement, "timeoutMs") ?? 10_000;
        var result = await DysonLongRunningShellRegistry
            .AbortAsync(_workDirectoryId, id.Value, timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsError)
            return Error(call, result.Error);

        var status = DysonLongRunningShellRegistry.TryGet(_workDirectoryId, id.Value, out var shell) && shell is not null
            ? shell.Status.ToString()
            : "Aborted";
        return Ok(call, $"longRunningShellId={id.Value} status={status} aborted=true");
    }

    private async Task<DysonToolCallResult> RequestLongRunningShellCancellationAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var id = GetInt(doc.RootElement, "longRunningShellId");
        if (id is null)
            return Error(call, "Missing required integer field 'longRunningShellId'.");

        var timeoutMs = GetInt(doc.RootElement, "timeoutMs") ?? 10_000;
        var result = await DysonLongRunningShellRegistry
            .RequestCancellationAsync(_workDirectoryId, id.Value, timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        if (result.IsError)
            return Error(call, result.Error);

        var status = DysonLongRunningShellRegistry.TryGet(_workDirectoryId, id.Value, out var shell) && shell is not null
            ? shell.Status.ToString()
            : "unknown";
        return Ok(call, $"longRunningShellId={id.Value} status={status} cancelRequested=true");
    }

    private async Task<DysonToolCallResult> LongRunningShellInteractAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var id = GetInt(doc.RootElement, "longRunningShellId");
        if (id is null)
            return Error(call, "Missing required integer field 'longRunningShellId'.");

        var input = RequireString(doc.RootElement, "input");
        if (input.IsError)
            return Error(call, input.Error);

        var timeoutMs = GetInt(doc.RootElement, "timeoutMs") ?? 5_000;
        var result = await DysonLongRunningShellRegistry
            .InteractAsync(_workDirectoryId, id.Value, input.Value, timeoutMs, cancellationToken)
            .ConfigureAwait(false);

        return result.IsError
            ? Error(call, result.Error)
            : Ok(call, $"longRunningShellId={id.Value} written=true");
    }

    private DysonToolCallResult SubscribeToLongRunningShellCompletion(DysonToolCall call)
    {
        if (_session.Parent is not null)
            return Error(call, "SubscribeToLongRunningShellCompletion: root sessions only.");

        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var id = GetInt(doc.RootElement, "longRunningShellId");
        if (id is null)
            return Error(call, "Missing required integer field 'longRunningShellId'.");

        var requested = GetInt(doc.RootElement, "includeTailMaxChars")
            ?? DysonLongRunningShellExitedFlow.DefaultIncludeTailMaxChars;
        var maxChars = Math.Clamp(requested, 1, DysonToolResultLimits.MaxLongRunningTailChars);

        var result = DysonLongRunningShellRegistry.SubscribeToCompletion(
            _workDirectoryId, id.Value, _session, maxChars);
        return result.IsError
            ? Error(call, result.Error)
            : Ok(call, $"longRunningShellId={id.Value} subscribed=true includeTailMaxChars={maxChars}");
    }

    private async Task<DysonToolCallResult> WaitForLongRunningShellCompletionAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        if (_workDirectoryId == Guid.Empty)
            return Error(call, "Work directory id is required for long-running shells.");

        int id;
        int timeoutMs;
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var parsedId = GetInt(doc.RootElement, "longRunningShellId");
            if (parsedId is null)
                return Error(call, "Missing required integer field 'longRunningShellId'.");
            id = parsedId.Value;

            var parsedTimeout = GetInt(doc.RootElement, "timeoutMs");
            if (parsedTimeout is null or <= 0)
                return Error(call, "WaitForLongRunningShellCompletion: timeoutMs (integer > 0) is required.");
            timeoutMs = parsedTimeout.Value;
        }
        catch (JsonException)
        {
            return Error(call, "WaitForLongRunningShellCompletion: invalid JSON arguments.");
        }

        var waited = await DysonLongRunningShellRegistry
            .WaitForCompletionAsync(_workDirectoryId, id, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
        return waited.IsError ? Error(call, waited.Error) : Ok(call, waited.Value);
    }

    private async Task<DysonToolCallResult> FreeSearchAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var options = ParseSearchOptions(call, defaultCount: 10, waterfallDefault: false, enrichDefault: false);
        if (options.IsError)
            return Error(call, options.Error);

        var result = await SearchOrchestrator.FreeSearchAsync(options.Value, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsError)
            return Error(call, result.Error);

        return await SummarizeWebOkAsync(
                call,
                SearchOrchestrator.ToJson(result.Value),
                ReadSummarizePrompt(call),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<DysonToolCallResult> FreeSearchAdvancedAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var options = ParseSearchOptions(call, defaultCount: 5, waterfallDefault: true, enrichDefault: true);
        if (options.IsError)
            return Error(call, options.Error);

        var result = await SearchOrchestrator.FreeSearchAdvancedAsync(options.Value, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsError)
            return Error(call, result.Error);

        return await SummarizeWebOkAsync(
                call,
                SearchOrchestrator.ToJson(result.Value),
                ReadSummarizePrompt(call),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<DysonToolCallResult> SearchWithSynthesisAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        var options = ParseSearchOptions(call, defaultCount: 10, waterfallDefault: true, enrichDefault: true);
        if (options.IsError)
            return Error(call, options.Error);

        var result = await SearchOrchestrator.SearchWithSynthesisAsync(options.Value, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsError)
            return Error(call, result.Error);

        return await SummarizeWebOkAsync(
                call,
                SearchOrchestrator.ToJson(result.Value),
                ReadSummarizePrompt(call),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<DysonToolCallResult> WebFetchAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var root = doc.RootElement;
        var url = RequireString(root, "url");
        if (url.IsError)
            return Error(call, url.Error);

        var fullHtml = GetBool(root, "fullHtml");
        var summarizePrompt = GetOptionalString(root, "summarizePrompt");
        // Explicit maxBytes wins; else 2MB for fullHtml, 64KB when summarizing.
        var maxBytes = GetInt(root, "maxBytes") ?? (fullHtml ? 2_000_000 : 64_000);
        var result = await SearchFetch.WebFetchAsync(url.Value, maxBytes, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsError)
            return Error(call, result.Error);

        var payload = SearchFetch.WebFetchToJson(result.Value);
        if (fullHtml)
            return Ok(call, payload);

        return await SummarizeWebOkAsync(call, payload, summarizePrompt, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<DysonToolCallResult> FetchGithubReadmeAsync(
        DysonToolCall call,
        CancellationToken cancellationToken)
    {
        using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
        var root = doc.RootElement;
        var url = RequireString(root, "url");
        if (url.IsError)
            return Error(call, url.Error);

        var summarizePrompt = GetOptionalString(root, "summarizePrompt");
        var result = await SearchFetch.FetchGithubReadmeAsync(url.Value, cancellationToken)
            .ConfigureAwait(false);
        if (result.IsError)
            return Error(call, result.Error);

        return await SummarizeWebOkAsync(call, result.Value, summarizePrompt, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns summary-only MCP Content when policy says summarize; otherwise raw
    /// (already ≤1500 tokens). Parent never sees raw when summarization runs.
    /// </summary>
    private async Task<DysonToolCallResult> SummarizeWebOkAsync(
        DysonToolCall call,
        string rawContent,
        string? summarizePrompt,
        CancellationToken cancellationToken)
    {
        var tokens = new DysonTiktokenTokenCounter();
        if (!DysonWebSearchSummarizer.ShouldSummarize(call.ToolName, rawContent, tokens))
            return Ok(call, rawContent);

        var provider = ResolveSummarizerProvider();
        if (provider is null)
            return Ok(call, rawContent);

        var summary = await DysonWebSearchSummarizer
            .SummarizeAsync(
                provider,
                _http,
                call.ToolName,
                call.ArgumentsJson ?? "{}",
                rawContent,
                summarizePrompt,
                tokens,
                cancellationToken,
                _session is OpenAiCompatibleAgentSession openAi
                    ? (usage, token) => openAi.AppendUsageAsync(provider, usage, token)
                    : null)
            .ConfigureAwait(false);

        return Ok(call, summary);
    }

    private OpenAiCompatibleAgentProvider? ResolveSummarizerProvider()
    {
        if (_session.Config.SummarizerProvider is OpenAiCompatibleAgentProvider configured)
            return configured;

        return _session.Provider as OpenAiCompatibleAgentProvider;
    }

    private static string? ReadSummarizePrompt(DysonToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            return GetOptionalString(doc.RootElement, "summarizePrompt");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Result<SearchOptions, string> ParseSearchOptions(
        DysonToolCall call,
        int defaultCount,
        bool waterfallDefault,
        bool enrichDefault)
    {
        try
        {
            using var doc = JsonDocument.Parse(ArgsOrEmpty(call));
            var root = doc.RootElement;
            var query = RequireString(root, "query");
            if (query.IsError)
                return Result<SearchOptions, string>.AsError(query.Error);

            List<string>? engines = null;
            if (root.TryGetProperty("engines", out var enginesProp) && enginesProp.ValueKind == JsonValueKind.Array)
            {
                engines = [];
                foreach (var item in enginesProp.EnumerateArray())
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        engines.Add(s);
                }
            }

            List<string>? includeDomains = ReadStringArray(root, "includeDomains");
            List<string>? excludeDomains = ReadStringArray(root, "excludeDomains");

            var waterfall = waterfallDefault;
            if (root.TryGetProperty("waterfall", out var wf))
                waterfall = wf.ValueKind != JsonValueKind.False;

            var enrich = enrichDefault;
            if (root.TryGetProperty("enrich", out var en))
                enrich = en.ValueKind != JsonValueKind.False;

            double waterfallMinConfidence = 0.6;
            if (root.TryGetProperty("waterfallMinConfidence", out var wmc)
                && wmc.ValueKind == JsonValueKind.Number
                && wmc.TryGetDouble(out var wmcVal))
            {
                waterfallMinConfidence = wmcVal;
            }

            return Result<SearchOptions, string>.AsValue(new SearchOptions
            {
                Query = query.Value,
                Count = GetInt(root, "count") ?? defaultCount,
                Engines = engines,
                MinConfidence = GetInt(root, "minConfidence") ?? 1,
                IncludeDomains = includeDomains,
                ExcludeDomains = excludeDomains,
                Waterfall = waterfall,
                WaterfallMinResults = GetInt(root, "waterfallMinResults") ?? 3,
                WaterfallMinConfidence = waterfallMinConfidence,
                Enrich = enrich,
                EnrichMax = GetInt(root, "enrichMax") ?? 3,
                BraveApiKey = SearchOrchestrator.ResolveBraveApiKey(_session.Config),
            });
        }
        catch (JsonException)
        {
            return Result<SearchOptions, string>.AsError($"{call.ToolName}: invalid JSON arguments.");
        }
    }

    private static List<string>? ReadStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            var s = item.GetString();
            if (!string.IsNullOrWhiteSpace(s))
                list.Add(s);
        }

        return list.Count > 0 ? list : null;
    }

    private Result<string, string> ResolveUnderWorkRoot(string path) =>
        _fs.ResolvePath(path);

    private bool IsUnderWorkRoot(string fullPath)
    {
        var resolved = _fs.ResolvePath(fullPath);
        return resolved.IsSuccess;
    }

    private static string ArgsOrEmpty(DysonToolCall call) =>
        string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson;

    private static Result<string, string> RequireString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return Result<string, string>.AsError($"Missing required string field '{name}'.");

        var value = prop.GetString();
        if (string.IsNullOrWhiteSpace(value))
            return Result<string, string>.AsError($"Field '{name}' must be non-empty.");

        return Result<string, string>.AsValue(value);
    }

    private static Result<bool, string> RequireBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop)
            || prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return Result<bool, string>.AsError($"Missing required boolean field '{name}'.");
        }

        return Result<bool, string>.AsValue(prop.GetBoolean());
    }

    private static int? GetInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var i))
            return i;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var parsed))
            return parsed;
        return null;
    }

    private static long? GetInt64(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop))
            return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var l))
            return l;
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out var parsed))
            return parsed;
        return null;
    }

    /// <summary>Optional non-negative integer <c>timeoutSeconds</c> for parent → child inject (null when omitted).</summary>
    private static Result<int?, string> GetInjectTimeoutSeconds(JsonElement root)
    {
        if (!root.TryGetProperty("timeoutSeconds", out var prop) || prop.ValueKind == JsonValueKind.Null)
            return Result<int?, string>.AsValue(null);
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var seconds) || seconds < 0)
            return Result<int?, string>.AsError("timeoutSeconds must be a non-negative integer.");
        return Result<int?, string>.AsValue(seconds);
    }

    private static bool GetBool(JsonElement root, string name, bool defaultValue = false)
    {
        if (!root.TryGetProperty(name, out var prop))
            return defaultValue;
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue,
        };
    }

    private static string? GetOptionalString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var value = prop.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static Result<DysonSessionTodoStatus?, string> TryParseOptionalTodoStatus(
        JsonElement root,
        string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return Result<DysonSessionTodoStatus?, string>.AsValue(null);

        if (prop.ValueKind != JsonValueKind.String)
            return Result<DysonSessionTodoStatus?, string>.AsError($"Field '{name}' must be a string.");

        var raw = prop.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return Result<DysonSessionTodoStatus?, string>.AsValue(null);

        if (Enum.TryParse<DysonSessionTodoStatus>(raw, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed))
        {
            return Result<DysonSessionTodoStatus?, string>.AsValue(parsed);
        }

        return Result<DysonSessionTodoStatus?, string>.AsError(
            $"Field '{name}' must be one of: pending, ongoing, complete.");
    }

    /// <summary>
    /// Parses optional <paramref name="name"/> string array. Missing or null → null (omit).
    /// </summary>
    public static Result<IReadOnlyList<string>?, string> TryParseOptionalStringArray(
        JsonElement root,
        string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return Result<IReadOnlyList<string>?, string>.AsValue(null);

        if (prop.ValueKind != JsonValueKind.Array)
            return Result<IReadOnlyList<string>?, string>.AsError($"Field '{name}' must be an array.");

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return Result<IReadOnlyList<string>?, string>.AsError($"Field '{name}' items must be strings.");

            list.Add(item.GetString() ?? "");
        }

        return Result<IReadOnlyList<string>?, string>.AsValue(list);
    }

    private static string SerializeTodos(IReadOnlyList<DysonSessionTodo> todos) =>
        JsonSerializer.Serialize(todos.Select(ToTodoDto));

    private static string SerializeTodo(DysonSessionTodo todo) =>
        JsonSerializer.Serialize(ToTodoDto(todo));

    private static object ToTodoDto(DysonSessionTodo todo) => new
    {
        id = todo.Id,
        sessionId = todo.SessionId,
        taskCode = todo.TaskCode,
        displayName = todo.DisplayName,
        status = todo.Status.ToString().ToLowerInvariant(),
        comments = todo.Comments,
        sequence = todo.Sequence,
        createdUtc = todo.CreatedUtc,
        updatedUtc = todo.UpdatedUtc,
    };
}
