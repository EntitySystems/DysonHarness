using System.Reflection;
using System.Text.Json;
using DysonHarness;
using Harness.UI.Remote;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>The one method-name-to-facade table: drift against the SignalR hub, JSON binding, and the error contract.</summary>
public class DysonRemoteDispatcherTests
{
    private static readonly DysonRemoteDeviceIdentity Caller = new(Guid.NewGuid(), "phone", "android", DateTime.UtcNow);
    private static readonly object?[] NoArgs = [];

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;

        public DysonSessionRuntimeRegistry Registry { get; }
        public DysonRemoteConnections Connections { get; } = new();
        public DysonRemoteDispatcher Dispatcher { get; }
        public IDysonSessionRepository Sessions { get; }

        public static ServerInfo Info { get; } = new("install-1", "Desk", "1.2.3", 1);

        public Fixture()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            var services = new ServiceCollection();
            services.AddScoped<IDysonSessionRepository>(_ => DysonTempDb.Sessions(accessor));
            services.AddScoped<IDysonWorkDirectoryRepository>(_ => DysonTempDb.WorkDirectories(accessor));
            _services = services.BuildServiceProvider();
            Sessions = DysonTempDb.Sessions(accessor);
            Registry = new DysonSessionRuntimeRegistry(new ScopeFactory(this));
            var facade = new DysonRemoteSessionFacade(_services.GetRequiredService<IServiceScopeFactory>(), Registry);
            Dispatcher = new DysonRemoteDispatcher(facade, Connections, Info);
        }

        public async ValueTask DisposeAsync()
        {
            Connections.Dispose();
            await Registry.DisposeAsync();
            await _services.DisposeAsync();
            _connection.Dispose();
        }

        private sealed class ScopeFactory(Fixture owner) : IDysonSessionRuntimeScopeFactory
        {
            public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default)
            {
                var runtime = new DysonSessionRuntime(
                    new DysonTempDb.MutableSubjectContext(subjectId),
                    owner.Sessions,
                    new Loader(),
                    new DysonSessionEventPublisher(new DysonMessageBus()));
                return Task.FromResult(Result<RuntimeScopeLease, string>.AsValue(new RuntimeScopeLease(subjectId, runtime)));
            }
        }

        /// <summary>Knows no session at all: every load is "Session not found.", which the facade reports as unknown_session.</summary>
        private sealed class Loader : IDysonAgentSessionRuntimeFactory
        {
            public Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
                DysonAgentSessionRuntimeCreateRequest request, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
                Guid sessionId, CancellationToken cancellationToken = default) =>
                Task.FromResult(Result<DysonAgentSessionRuntimeLease, string>.AsError("Session not found."));
        }
    }

    private static string FixturePath(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "mobile", "contract-fixtures")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "mobile", "contract-fixtures", "v1", name);
    }

    private static List<JsonElement> FixtureArgs(string name)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(FixturePath(name)));
        return [.. doc.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    [Fact]
    public void Dispatcher_table_matches_hub_methods()
    {
        string[] notHubMethods = ["OnConnectedAsync", "OnDisconnectedAsync", "Dispose"];
        var hub = typeof(DysonRemoteHub)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !notHubMethods.Contains(m.Name) && !m.IsSpecialName)
            .ToDictionary(m => m.Name, m => m.GetParameters().Select(p => p.ParameterType).ToArray(), StringComparer.Ordinal);

        Assert.Equal(
            hub.Keys.Order(StringComparer.Ordinal),
            DysonRemoteDispatcher.Methods.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, parameters) in hub)
            Assert.True(parameters.SequenceEqual(DysonRemoteDispatcher.Methods[name]), $"Parameter types differ for {name}.");
    }

    [Theory]
    [InlineData("hub-send-prompt-images-args.json", "SendPromptWithImages")]
    [InlineData("hub-submit-a2ui-action-args.json", "SubmitA2uiAction")]
    [InlineData("hub-stop-agent-args.json", "StopAgent")]
    public async Task Json_args_bind_positionally_like_signalr(string fixture, string method)
    {
        await using var f = new Fixture();

        var result = await f.Dispatcher.InvokeAsync(Caller, "c1", method, FixtureArgs(fixture), CancellationToken.None);

        // Binding worked when the call reached the facade: its own error text (unknown session, image decode) comes back.
        Assert.True(result.IsError);
        Assert.NotEqual(DysonRemoteDispatcher.InvalidArgumentsError, result.Error);
        Assert.NotEqual(DysonRemoteDispatcher.UnknownMethodError, result.Error);
        if (method != "SendPromptWithImages")
            Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, result.Error);
    }

    [Fact]
    public async Task Pending_user_question_methods_bind_positionally_and_reach_the_facade()
    {
        await using var f = new Fixture();
        using var id = JsonDocument.Parse($"\"{Guid.NewGuid()}\"");
        using var card = JsonDocument.Parse($"\"{Guid.NewGuid()}\"");

        var listed = await f.Dispatcher.InvokeAsync(
            Caller, "c1", "ListPendingUserQuestions", new List<JsonElement> { id.RootElement.Clone() }, CancellationToken.None);
        var dismissed = await f.Dispatcher.InvokeAsync(
            Caller, "c1", "DismissPendingQuestion", new List<JsonElement> { id.RootElement.Clone(), card.RootElement.Clone() }, CancellationToken.None);
        var oneArg = await f.Dispatcher.InvokeAsync(
            Caller, "c1", "DismissPendingQuestion", new List<JsonElement> { id.RootElement.Clone() }, CancellationToken.None);

        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, listed.Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, dismissed.Error);
        Assert.Equal(DysonRemoteDispatcher.InvalidArgumentsError, oneArg.Error);
    }

    [Fact]
    public async Task Json_binding_is_case_insensitive_for_dto_properties()
    {
        await using var f = new Fixture();
        using var doc = JsonDocument.Parse("""["a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d", "hi", null, [{"FileName":"x.png","DATABASE64":""}]]""");
        var args = doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

        var result = await f.Dispatcher.InvokeAsync(Caller, "c1", "SendPromptWithImages", args, CancellationToken.None);

        // The empty image is rejected by the facade ("Image 1 is empty."), so the DataBase64 property was bound.
        Assert.True(result.IsError);
        Assert.Equal("Image 1 is empty.", result.Error);
    }

    [Fact]
    public async Task Wrong_arg_count_is_invalid_arguments()
    {
        await using var f = new Fixture();

        var typed = await f.Dispatcher.InvokeAsync(Caller, "c1", "StopAgent", NoArgs, CancellationToken.None);
        var json = await f.Dispatcher.InvokeAsync(Caller, "c1", "StopAgent", Array.Empty<JsonElement>(), CancellationToken.None);
        var extra = await f.Dispatcher.InvokeAsync(
            Caller, "c1", "StopAgent", FixtureArgs("hub-submit-a2ui-action-args.json"), CancellationToken.None);

        Assert.Equal(DysonRemoteDispatcher.InvalidArgumentsError, typed.Error);
        Assert.Equal(DysonRemoteDispatcher.InvalidArgumentsError, json.Error);
        Assert.Equal(DysonRemoteDispatcher.InvalidArgumentsError, extra.Error);
    }

    [Fact]
    public async Task Unbindable_arg_is_invalid_arguments()
    {
        await using var f = new Fixture();
        using var notAGuid = JsonDocument.Parse("\"nope\"");
        using var nullGuid = JsonDocument.Parse("null");

        var bad = await f.Dispatcher.InvokeAsync(
            Caller, "c1", "StopAgent", new List<JsonElement> { notAGuid.RootElement.Clone() }, CancellationToken.None);
        var nulled = await f.Dispatcher.InvokeAsync(
            Caller, "c1", "StopAgent", new List<JsonElement> { nullGuid.RootElement.Clone() }, CancellationToken.None);

        Assert.Equal(DysonRemoteDispatcher.InvalidArgumentsError, bad.Error);
        Assert.Equal(DysonRemoteDispatcher.InvalidArgumentsError, nulled.Error);
    }

    [Fact]
    public async Task Unknown_method_is_method_does_not_exist()
    {
        await using var f = new Fixture();

        var typed = await f.Dispatcher.InvokeAsync(Caller, "c1", "Nope", NoArgs, CancellationToken.None);
        var json = await f.Dispatcher.InvokeAsync(Caller, "c1", "Nope", Array.Empty<JsonElement>(), CancellationToken.None);

        Assert.Equal("Method does not exist.", DysonRemoteDispatcher.UnknownMethodError);
        Assert.Equal(DysonRemoteDispatcher.UnknownMethodError, typed.Error);
        Assert.Equal(DysonRemoteDispatcher.UnknownMethodError, json.Error);
    }

    [Fact]
    public async Task GetServerInfo_returns_server_info()
    {
        await using var f = new Fixture();

        var typed = await f.Dispatcher.InvokeAsync(Caller, "c1", "GetServerInfo", NoArgs, CancellationToken.None);
        var json = await f.Dispatcher.InvokeAsync(Caller, "c1", "GetServerInfo", Array.Empty<JsonElement>(), CancellationToken.None);

        Assert.Same(Fixture.Info, typed.Value);
        Assert.Same(Fixture.Info, json.Value);
    }

    [Fact]
    public async Task Subscribe_and_Unsubscribe_go_to_the_connection_registry()
    {
        await using var f = new Fixture();

        // No such connection: the registry's own error proves the call reached it, not the facade.
        var subscribed = await f.Dispatcher.InvokeAsync(Caller, "nope", "Subscribe", [Guid.NewGuid()], CancellationToken.None);
        var unsubscribed = await f.Dispatcher.InvokeAsync(Caller, "nope", "Unsubscribe", [Guid.NewGuid()], CancellationToken.None);

        Assert.True(subscribed.IsError);
        Assert.Equal("Connection is closed.", subscribed.Error);
        Assert.True(unsubscribed.IsSuccess);
        Assert.Null(unsubscribed.Value);
    }

    [Fact]
    public async Task Void_facade_method_returns_a_null_value_and_facade_error_passes_through()
    {
        await using var f = new Fixture();

        var stopped = await f.Dispatcher.InvokeAsync(Caller, "c1", "StopAgent", [Guid.NewGuid()], CancellationToken.None);
        var cancelled = await f.Dispatcher.InvokeAsync(Caller, "c1", "CancelPrompt", [Guid.Empty], CancellationToken.None);

        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, stopped.Error);
        Assert.Equal("Session id is required.", cancelled.Error);
    }
}
