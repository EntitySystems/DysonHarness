using System.Net;
using System.Text;
using System.Text.Json;

using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// ListSubagentReports / ReadSubagentReport / DeleteSubagentReport (root Meta Agent only) and the record hook at
/// <c>PromptSubagentReportProcessingAsync</c>: one row per delivered report, failure isolation, non-root stores nothing.
/// </summary>
public class DysonSubagentReportToolTests
{
    private static readonly string[] ToolNames = ["ListSubagentReports", "ReadSubagentReport", "DeleteSubagentReport"];

    [Fact]
    public async Task Root_List_Read_Delete_HappyPath()
    {
        await using var fixture = await DysonPlanToolFixture.CreateAsync();
        using var http = new HttpClient();
        var executor = await fixture.ExecutorAsync(Root(fixture), http);
        var body = new string('r', 100_000) + "END";
        var first = (await fixture.SubagentReports.AddAsync(fixture.RootSessionId, "one · #1 · completed", "small")).Value;
        var second = (await fixture.SubagentReports.AddAsync(fixture.RootSessionId, "two · #2 · failed", body)).Value;

        var list = await Run(executor, "ListSubagentReports", "{}");
        Assert.False(list.IsError, list.Content);
        var reports = JsonDocument.Parse(list.Content).RootElement.GetProperty("reports");
        Assert.Equal(2, reports.GetArrayLength());
        Assert.Equal(second, reports[0].GetProperty("id").GetInt64());
        Assert.Equal("two · #2 · failed", reports[0].GetProperty("title").GetString());
        Assert.Equal(first, reports[1].GetProperty("id").GetInt64());
        Assert.False(reports[0].TryGetProperty("report", out _));

        var read = await Run(executor, "ReadSubagentReport", Args(new { id = second }));
        Assert.False(read.IsError, read.Content[..Math.Min(200, read.Content.Length)]);
        Assert.True(read.Content.Length > DysonToolResultLimits.MaxContentChars);
        Assert.Equal(body, JsonDocument.Parse(read.Content).RootElement.GetProperty("report").GetString());

        var session = Root(fixture);
        var deleter = await fixture.ExecutorAsync(session, http);
        var deleted = await Run(deleter, "DeleteSubagentReport", Args(new { id = first }));
        Assert.False(deleted.IsError, deleted.Content);
        var json = JsonDocument.Parse(deleted.Content).RootElement;
        Assert.Equal(first, json.GetProperty("id").GetInt64());
        Assert.True(json.GetProperty("deleted").GetBoolean());
        Assert.Contains(session.SnapshotLog(), l => l == $"DeleteSubagentReport #{first}");
        Assert.True((await Run(deleter, "ReadSubagentReport", Args(new { id = first }))).IsError);
    }

    [Fact]
    public async Task InvalidAndUnknownIds_ReturnErrors()
    {
        await using var fixture = await DysonPlanToolFixture.CreateAsync();
        using var http = new HttpClient();
        var executor = await fixture.ExecutorAsync(Root(fixture), http);

        var zero = await Run(executor, "ReadSubagentReport", Args(new { id = 0 }));
        Assert.True(zero.IsError);
        Assert.Contains("id must be a positive integer", zero.Content, StringComparison.Ordinal);
        Assert.True((await Run(executor, "DeleteSubagentReport", "{}")).IsError);

        var unknown = await Run(executor, "ReadSubagentReport", Args(new { id = 999 }));
        Assert.True(unknown.IsError);
        Assert.Contains("Subagent report '999' not found.", unknown.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DroneAndWork_GetRootOnlyError_AndNothingIsDeleted()
    {
        await using var fixture = await DysonPlanToolFixture.CreateAsync();
        using var http = new HttpClient();
        var id = (await fixture.SubagentReports.AddAsync(fixture.RootSessionId, "t", "r")).Value;

        foreach (var mode in new[] { DysonAgentModes.MetaAgentDrone, DysonAgentModes.Work })
        {
            var session = new DysonPlanToolStubSession(mode);
            session.SetPersistenceIdForTest(fixture.RootSessionId);
            foreach (var name in ToolNames)
                DysonPlanToolStubSession.GrantTool(session, name, DysonAgentModes.MetaAgent);
            var executor = await fixture.ExecutorAsync(session, http);

            foreach (var name in ToolNames)
            {
                var result = await Run(executor, name, Args(new { id }));
                Assert.True(result.IsError, $"{mode} {name}");
                Assert.Equal($"{name} is only available to the root Meta Agent.", result.Content);
            }
        }

        Assert.True((await fixture.SubagentReports.GetAsync(id, fixture.RootSessionId)).IsSuccess);
    }

    [Fact]
    public async Task Root_WithoutStoreOrPersistence_ReturnsUnavailableText()
    {
        await using var fixture = await DysonPlanToolFixture.CreateAsync();
        using var http = new HttpClient();

        var unpersisted = new DysonPlanToolStubSession(DysonAgentModes.MetaAgent);
        var executor = await fixture.ExecutorAsync(unpersisted, http);
        var result = await Run(executor, "ListSubagentReports", "{}");
        Assert.True(result.IsError);
        Assert.Equal("Session is not persisted; no subagent reports.", result.Content);

        var noStore = Root(fixture);
        var bare = await DysonWorkspaceTestFs.CreateExecutorAsync(noStore, Path.GetTempPath(), http);
        var none = await Run(bare, "ListSubagentReports", "{}");
        Assert.True(none.IsError);
        Assert.Equal("Subagent reports are not available in this session (no database).", none.Content);
    }

    [Fact]
    public void Tools_OnlyOnRootMetaAgentCatalog()
    {
        var root = DysonSessionToolsetBuilder.Build(new DysonAgentSessionConfig(), DysonAgentModes.MetaAgent).Tools;
        foreach (var name in ToolNames)
            Assert.True(root.ContainsKey(name), $"MetaAgent missing {name}");

        foreach (var mode in new[]
                 {
                     DysonAgentModes.MetaAgentDrone, DysonAgentModes.Work, DysonAgentModes.Explore,
                     DysonAgentModes.Plan, DysonAgentModes.Drone,
                 })
        {
            var tools = DysonSessionToolsetBuilder.Build(new DysonAgentSessionConfig(), mode).Tools;
            foreach (var name in ToolNames)
                Assert.False(tools.ContainsKey(name), $"{mode} has {name}");
        }

        Assert.Contains("newest 50", root["ListSubagentReports"].Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delivery_StoresExactlyOneRow_WithReportBlockAndTitle()
    {
        var workDir = CreateWorkDir();
        try
        {
            var repo = new FakeRepo();
            using var http = new HttpClient(new TextHandler());
            var root = CreateSession(http, workDir, DysonAgentModes.MetaAgent, repo, persisted: true);
            var interrupt = Interrupt();

            var result = await root.PromptSubagentReportProcessingAsync(interrupt, "kid");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
            var add = Assert.Single(repo.Adds);
            Assert.Equal(root.PersistenceId, add.SessionId);
            Assert.Equal("kid · #7 · completed", add.Title);
            Assert.Equal(DysonSubagentReportPrompt.FormatReportBlock(interrupt, "kid"), add.Report);
            Assert.Contains(root.Turns, t => t.Kind == DysonAgentTurnKind.SubagentReportProcessing);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoreFailure_DoesNotBlockTurn_AndIsLogged(bool throws)
    {
        var workDir = CreateWorkDir();
        try
        {
            var repo = new FakeRepo { Fail = throws ? FakeFail.Throw : FakeFail.Error };
            using var http = new HttpClient(new TextHandler());
            var root = CreateSession(http, workDir, DysonAgentModes.MetaAgent, repo, persisted: true);

            var result = await root.PromptSubagentReportProcessingAsync(Interrupt(), "kid");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : null);
            Assert.Contains(root.Turns, t => t.Kind == DysonAgentTurnKind.SubagentReportProcessing);
            Assert.Contains(root.SnapshotLog(), l => l.StartsWith("Subagent report not stored: ", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public void StoredTitle_ClipsName_KeepsSuffix()
    {
        var title = DysonSubagentReportPrompt.BuildStoredTitle(Interrupt(), new string('a', 300));

        Assert.Equal(200, title.Length);
        Assert.EndsWith(" · #7 · completed", title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonRootOrNonMeta_OrUnpersisted_StoresNothing()
    {
        var workDir = CreateWorkDir();
        try
        {
            var repo = new FakeRepo();
            using var http = new HttpClient(new TextHandler());

            var drone = CreateSession(http, workDir, DysonAgentModes.MetaAgentDrone, repo, persisted: true);
            var work = CreateSession(http, workDir, DysonAgentModes.Work, repo, persisted: true);
            var unpersisted = CreateSession(http, workDir, DysonAgentModes.MetaAgent, repo, persisted: false);
            var childMeta = CreateSession(http, workDir, DysonAgentModes.MetaAgent, repo, persisted: true);
            var parent = CreateSession(http, workDir, DysonAgentModes.MetaAgent, repo, persisted: true);
            typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(childMeta, 1);
            parent.RestoreRegisteredSubagent(childMeta);
            Assert.NotNull(childMeta.Parent);

            foreach (var session in new[] { drone, work, unpersisted, childMeta })
                await session.PromptSubagentReportProcessingAsync(Interrupt(), "kid");

            Assert.Empty(repo.Adds);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    private static DysonPlanToolStubSession Root(DysonPlanToolFixture fixture)
    {
        var session = new DysonPlanToolStubSession(DysonAgentModes.MetaAgent);
        session.SetPersistenceIdForTest(fixture.RootSessionId);
        return session;
    }

    private static DysonAgentInterrupt Interrupt() => new()
    {
        Kind = DysonAgentInterruptKind.SubagentCompleted,
        SubagentId = 7,
        PersistenceId = Guid.NewGuid(),
        Summary = "All done.",
    };

    private static OpenAiCompatibleAgentSession CreateSession(
        HttpClient http,
        string workDir,
        string mode,
        IDysonMetaSubagentReportRepository repo,
        bool persisted)
    {
        var entity = new DysonModelProviderEntity
        {
            Id = Guid.NewGuid(),
            DisplayName = "test",
            ProviderKind = DysonProviderKinds.OpenAICompatible,
            BaseUrl = "https://api.openai.com/v1",
            ApiKey = "sk-test",
            OpenAiApiMode = DysonOpenAiApiModes.Completions,
        };
        var provider = new OpenAiCompatibleAgentProvider(
            entity,
            new DysonModelSlugEntity
            {
                Id = Guid.NewGuid(),
                ProviderId = entity.Id,
                Slug = "gpt-test",
                DisplayAlias = "gpt-test",
                Provider = entity,
            });
        var session = new OpenAiCompatibleAgentSession(
            mode,
            new DysonAgentSessionConfig { MetaSubagentReports = repo },
            provider,
            http,
            workDir);
        if (persisted)
            typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.PersistenceId))!.SetValue(session, Guid.NewGuid());
        return session;
    }

    private static string Args(object value) => JsonSerializer.Serialize(value);

    private static Task<DysonToolCallResult> Run(DysonWorkspaceToolExecutor executor, string tool, string args) =>
        executor.ExecuteAsync(new DysonToolCall
        {
            CallId = Guid.NewGuid().ToString("N"),
            ToolName = tool,
            Stage = 0,
            ArgumentsJson = args,
        });

    private static string CreateWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dyson-subreport-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDelete(string workDir)
    {
        try
        {
            Directory.Delete(workDir, recursive: true);
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    private enum FakeFail { None, Error, Throw }

    private sealed class FakeRepo : IDysonMetaSubagentReportRepository
    {
        public FakeFail Fail { get; init; }

        public List<(Guid SessionId, string Title, string Report)> Adds { get; } = [];

        public Task<Result<long, string>> AddAsync(Guid sessionId, string title, string report, CancellationToken cancellationToken = default)
        {
            if (Fail == FakeFail.Throw)
                throw new InvalidOperationException("boom");
            if (Fail == FakeFail.Error)
                return Task.FromResult(Result<long, string>.AsError("disk full"));
            Adds.Add((sessionId, title, report));
            return Task.FromResult(Result<long, string>.AsValue(Adds.Count));
        }

        public Task<Result<IReadOnlyList<DysonMetaSubagentReport>, string>> ListAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<DysonMetaSubagentReport, string>> GetAsync(long id, Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<VoidResult<string>> DeleteAsync(long id, Guid sessionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class TextHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            const string chunk = """{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream"),
            });
        }
    }
}
