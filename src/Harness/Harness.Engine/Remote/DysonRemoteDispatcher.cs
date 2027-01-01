using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DysonHarness;

/// <summary>
/// The one method-name-to-facade table of the remote contract. The SignalR hub's typed methods delegate here (typed
/// overload); a relay or other raw-JSON transport binds positional <see cref="JsonElement"/> arguments the same way
/// SignalR would (JSON overload). Same facade calls and argument order as the hub; the caller device id is passed where
/// the hub passes it. Expected failures are error results, never exceptions.
/// </summary>
public sealed class DysonRemoteDispatcher
{
    /// <summary>Clients feature-detect on this text (SignalR's own wording for an unknown hub method).</summary>
    public const string UnknownMethodError = "Method does not exist.";

    public const string InvalidArgumentsError = "invalid_arguments";

    /// <summary>A host without a session facade (host tests) has no dispatcher; the hub answers this instead.</summary>
    public const string UnavailableError = "unavailable";

    /// <summary>Mirrors SignalR's JSON hub protocol plus the host's <c>WhenWritingNull</c>: camelCase, case-insensitive.</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly record struct Ctx(
        DysonRemoteSessionFacade Facade,
        DysonRemoteConnections Connections,
        ServerInfo Info,
        DysonRemoteDeviceIdentity Caller,
        string ConnectionId,
        object?[] Args,
        CancellationToken Ct);

    private sealed record Entry(Type[] Params, Func<Ctx, Task<Result<object?, string>>> Run);

    private static Guid G(Ctx x, int i) => (Guid)x.Args[i]!;

    private static Guid? GN(Ctx x, int i) => (Guid?)x.Args[i];

    private static string S(Ctx x, int i) => (string)x.Args[i]!;

    private static string? SN(Ctx x, int i) => (string?)x.Args[i];

    private static long L(Ctx x, int i) => (long)x.Args[i]!;

    private static Task<Result<object?, string>> Done(object? value) =>
        Task.FromResult(Result<object?, string>.AsValue(value));

    private static Task<Result<object?, string>> Fail(string error) =>
        Task.FromResult(Result<object?, string>.AsError(error));

    private static async Task<Result<object?, string>> Box<T>(Task<Result<T, string>> task)
    {
        var result = await task.ConfigureAwait(false);
        return result.IsError
            ? Result<object?, string>.AsError(result.Error)
            : Result<object?, string>.AsValue(result.Value);
    }

    private static async Task<Result<object?, string>> BoxVoid(Task<VoidResult<string>> task)
    {
        var result = await task.ConfigureAwait(false);
        return result.IsError
            ? Result<object?, string>.AsError(result.Error)
            : Result<object?, string>.AsValue(null);
    }

    // One line per hub method. Keep in step with DysonRemoteHub: a drift test compares names and parameter types.
    private static readonly Dictionary<string, Entry> Table = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GetServerInfo"] = new([], x => Done(x.Info)),
        ["ListWorkDirectories"] = new([], x => Box(x.Facade.ListWorkDirectoriesAsync(x.Ct))),
        ["ListSessions"] = new([typeof(Guid)], x => Box(x.Facade.ListSessionsAsync(G(x, 0), x.Ct))),
        ["GetConversation"] = new(
            [typeof(Guid), typeof(Guid?), typeof(Guid?), typeof(int)],
            x => Box(x.Facade.GetConversationAsync(
                G(x, 0), GN(x, 1), GN(x, 2), (int)x.Args[3]!, x.Ct, x.Caller.DeviceId))),
        ["GetToolCall"] = new(
            [typeof(Guid), typeof(Guid), typeof(string)],
            x => Box(x.Facade.GetToolCallAsync(G(x, 0), G(x, 1), S(x, 2), x.Ct))),
        ["ListMetaAgents"] = new([typeof(Guid)], x => Box(x.Facade.ListMetaAgentsAsync(G(x, 0), x.Ct))),
        ["ListPendingQuestions"] = new([typeof(Guid)], x => Box(x.Facade.ListPendingQuestionsAsync(G(x, 0), x.Ct))),
        ["ListPendingUserQuestions"] = new([typeof(Guid)], x => Box(x.Facade.ListPendingUserQuestionsAsync(G(x, 0), x.Ct))),
        ["DismissPendingQuestion"] = new(
            [typeof(Guid), typeof(Guid)],
            x => BoxVoid(x.Facade.DismissPendingQuestionAsync(G(x, 0), G(x, 1), x.Ct))),
        ["ListPlans"] = new([typeof(Guid)], x => Box(x.Facade.ListPlansAsync(G(x, 0), x.Ct))),
        ["ListScratchFiles"] = new([typeof(Guid)], x => Box(x.Facade.ListScratchFilesAsync(G(x, 0), x.Ct))),
        ["GetMetaHud"] = new([typeof(Guid)], x => Box(x.Facade.GetMetaHudAsync(G(x, 0), x.Ct, x.Caller.DeviceId))),
        ["GetPlan"] = new(
            [typeof(Guid), typeof(long)],
            x => Box(x.Facade.GetPlanAsync(G(x, 0), L(x, 1), x.Ct))),
        ["GetScratchFile"] = new(
            [typeof(Guid), typeof(long)],
            x => Box(x.Facade.GetScratchFileAsync(G(x, 0), L(x, 1), x.Ct))),
        ["GetWorkFile"] = new(
            [typeof(Guid), typeof(string)],
            x => Box(x.Facade.GetWorkFileAsync(x.Caller.DeviceId, G(x, 0), S(x, 1), x.Ct))),
        ["ListWorkDirectoryEntries"] = new(
            [typeof(Guid), typeof(string)],
            x => Box(x.Facade.ListWorkDirectoryEntriesAsync(G(x, 0), S(x, 1), x.Ct))),
        ["Subscribe"] = new(
            [typeof(Guid)],
            x => BoxVoid(x.Connections.SubscribeAsync(x.ConnectionId, G(x, 0), x.Facade, x.Ct))),
        ["Unsubscribe"] = new(
            [typeof(Guid)],
            x =>
            {
                x.Connections.Unsubscribe(x.ConnectionId, G(x, 0));
                return Done(null);
            }),
        ["SendPrompt"] = new(
            [typeof(Guid), typeof(string), typeof(string)],
            x => Box(x.Facade.SendPromptAsync(G(x, 0), S(x, 1), SN(x, 2), x.Ct))),
        ["SendPromptWithImages"] = new(
            [typeof(Guid), typeof(string), typeof(string), typeof(PromptImageDto[])],
            x => Box(x.Facade.SendPromptWithImagesAsync(
                G(x, 0), SN(x, 1), SN(x, 2), (PromptImageDto[])x.Args[3]!, x.Ct))),
        ["GetSessionModel"] = new([typeof(Guid)], x => Box(x.Facade.GetSessionModelAsync(G(x, 0), x.Ct))),
        ["SetSessionModel"] = new(
            [typeof(Guid), typeof(string), typeof(string)],
            x => Box(x.Facade.SetSessionModelAsync(G(x, 0), S(x, 1), SN(x, 2), x.Ct))),
        ["OpenMetaSession"] = new([typeof(Guid)], x => Box(x.Facade.OpenMetaSessionAsync(G(x, 0), x.Ct))),
        ["CancelPrompt"] = new([typeof(Guid)], x => BoxVoid(x.Facade.CancelPromptAsync(G(x, 0), x.Ct))),
        ["AnswerQuestion"] = new(
            [typeof(Guid), typeof(Guid), typeof(string[]), typeof(string)],
            x => BoxVoid(x.Facade.AnswerQuestionAsync(
                G(x, 0), G(x, 1), (string[])x.Args[2]!, SN(x, 3), x.Ct))),
        ["SubmitA2uiAction"] = new(
            [typeof(Guid), typeof(Guid), typeof(string), typeof(string), typeof(JsonObject)],
            x => Box(x.Facade.SubmitA2uiActionAsync(
                G(x, 0), G(x, 1), S(x, 2), S(x, 3), (JsonObject?)x.Args[4], x.Ct))),
        ["GetSessionTodos"] = new([typeof(Guid)], x => Box(x.Facade.GetSessionTodosAsync(G(x, 0), x.Ct))),
        ["StopAgent"] = new([typeof(Guid)], x => BoxVoid(x.Facade.StopAgentAsync(G(x, 0), x.Ct))),
        ["GetPipelineCard"] = new(
            [typeof(Guid), typeof(Guid), typeof(string)],
            x => Box(x.Facade.GetPipelineCardAsync(G(x, 0), G(x, 1), S(x, 2), x.Ct))),
        ["SendPromptWithUploads"] = new(
            [typeof(Guid), typeof(string), typeof(string), typeof(Guid[])],
            x => Box(x.Facade.SendPromptWithUploadsAsync(
                x.Caller.DeviceId, G(x, 0), SN(x, 1), SN(x, 2), (Guid[])x.Args[3]!, x.Ct))),
    };

    /// <summary>Method name -> ordered parameter types (the hub's signature). Drift-tested against <c>DysonRemoteHub</c>.</summary>
    public static IReadOnlyDictionary<string, Type[]> Methods { get; } =
        Table.ToDictionary(e => e.Key, e => e.Value.Params, StringComparer.OrdinalIgnoreCase);

    private readonly DysonRemoteSessionFacade _facade;
    private readonly DysonRemoteConnections _connections;

    public DysonRemoteDispatcher(DysonRemoteSessionFacade facade, DysonRemoteConnections connections, ServerInfo info)
    {
        _facade = facade ?? throw new ArgumentNullException(nameof(facade));
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        Info = info ?? throw new ArgumentNullException(nameof(info));
    }

    public ServerInfo Info { get; }

    /// <summary>Typed call (SignalR hub path). Void methods return a null value.</summary>
    public Task<Result<object?, string>> InvokeAsync(
        DysonRemoteDeviceIdentity caller,
        string connectionId,
        string method,
        object?[] args,
        CancellationToken ct)
    {
        if (!Table.TryGetValue(method, out var entry))
            return Fail(UnknownMethodError);
        if (args.Length != entry.Params.Length)
            return Fail(InvalidArgumentsError);

        return entry.Run(new Ctx(_facade, _connections, Info, caller, connectionId, args, ct));
    }

    /// <summary>
    /// Raw JSON call (relay path): binds the arguments positionally with <see cref="JsonOptions"/>, exact count (SignalR does
    /// not fill optional parameters either), then calls the typed overload. A bind failure is <see cref="InvalidArgumentsError"/>.
    /// </summary>
    public Task<Result<object?, string>> InvokeAsync(
        DysonRemoteDeviceIdentity caller,
        string connectionId,
        string method,
        IReadOnlyList<JsonElement> args,
        CancellationToken ct)
    {
        if (!Table.TryGetValue(method, out var entry))
            return Fail(UnknownMethodError);
        if (args.Count != entry.Params.Length)
            return Fail(InvalidArgumentsError);

        var bound = new object?[args.Count];
        for (var i = 0; i < bound.Length; i++)
        {
            var type = entry.Params[i];
            try
            {
                bound[i] = args[i].Deserialize(type, JsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                // Boundary with untrusted input: a malformed argument is an error result, not a throw.
                return Fail(InvalidArgumentsError);
            }

            // A JSON null for a non-nullable value type (Guid, int, long) is not a valid argument.
            if (bound[i] is null && type.IsValueType && Nullable.GetUnderlyingType(type) is null)
                return Fail(InvalidArgumentsError);
        }

        return InvokeAsync(caller, connectionId, method, bound, ct);
    }
}
