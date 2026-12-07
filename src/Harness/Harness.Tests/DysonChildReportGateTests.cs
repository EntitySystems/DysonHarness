using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using DysonHarness;

namespace Harness.Tests;

/// <summary>
/// The provider-loop no-report gate (<c>OpenAiCompatibleAgentSession.RunTurnLoopAsync</c>) through the real Completions
/// path: one nudge, the exact sentinel after a second text-only reply, recovery by a valid report, and log lines that say
/// empty vs text without carrying any reply content.
/// </summary>
public class DysonChildReportGateTests
{
    private const string Secret = "SECRET-REPLY-BODY";

    [Fact]
    public async Task TextOnlyTwice_NudgesOnce_ThenReturnsExactSentinel_WithSafeLogs()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([() => Sse(Text(Secret, "stop")), () => Sse(Text(Secret, "stop"))]);
            using var http = new HttpClient(handler);
            var (_, child) = CreateChild(http, workDir);

            var result = await child.PromptAsync("# Task\n\ndo it");

            Assert.True(result.IsError);
            Assert.Equal(DysonChildReportWatch.PromptEndedWithoutReportReason, result.Error);
            Assert.Equal(2, handler.PostCount);
            Assert.Contains(
                "Harness: plain text does not finish this subagent. Call SubmitSubagentReport now with your findings (or blocker).",
                handler.Bodies[1],
                StringComparison.Ordinal);
            Assert.DoesNotContain("plain text does not finish", handler.Bodies[0], StringComparison.Ordinal);
            Assert.True(HasReportTool(handler.Bodies[0]));
            Assert.True(HasReportTool(handler.Bodies[1]));

            var gate = GateLogs(child);
            Assert.Equal(2, gate.Count);
            Assert.Equal(
                $"child report gate: nudged for SubmitSubagentReport (reply=text chars={Secret.Length} finish=stop reportTool=advertised)",
                gate[0]);
            Assert.Equal(
                $"child report gate: missing SubmitSubagentReport after nudge (reply=text chars={Secret.Length} finish=stop reportTool=advertised)",
                gate[1]);
            Assert.DoesNotContain(child.SnapshotLog(), l => l.Contains(Secret, StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task EmptyAndWhitespaceReplies_AreDistinguishableFromText_WithoutPlaceholderLeak()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([() => Sse(Text("", "stop")), () => Sse(Text("   ", "x-weird-provider-value"))]);
            using var http = new HttpClient(handler);
            var (_, child) = CreateChild(http, workDir);

            var result = await child.PromptAsync("# Task\n\ndo it");

            Assert.Equal(DysonChildReportWatch.PromptEndedWithoutReportReason, result.Error);
            var gate = GateLogs(child);
            Assert.Equal("child report gate: nudged for SubmitSubagentReport (reply=empty chars=0 finish=stop reportTool=advertised)", gate[0]);
            // Unknown raw finish strings never reach the log; whitespace keeps its real length, not the placeholder's.
            Assert.Equal("child report gate: missing SubmitSubagentReport after nudge (reply=whitespace chars=3 finish=unknown reportTool=advertised)", gate[1]);
            Assert.DoesNotContain(child.SnapshotLog(), l =>
                l.Contains("x-weird", StringComparison.Ordinal) || l.Contains("Empty reply", StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task ReportToolDisabled_IsLoggedAsAbsent_AndRequestOmitsIt()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler([() => Sse(Text("a", "stop")), () => Sse(Text("b", "stop"))]);
            using var http = new HttpClient(handler);
            var config = new DysonAgentSessionConfig { DisabledTools = new HashSet<string> { "SubmitSubagentReport" } };
            var (_, child) = CreateChild(http, workDir, config);

            var result = await child.PromptAsync("# Task\n\ndo it");

            Assert.Equal(DysonChildReportWatch.PromptEndedWithoutReportReason, result.Error);
            Assert.False(HasReportTool(handler.Bodies[0]));
            Assert.All(GateLogs(child), l => Assert.EndsWith("reportTool=absent)", l, StringComparison.Ordinal));
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task ValidReportAfterNudge_Succeeds_WithoutMissingReportLog()
    {
        var workDir = CreateWorkDir();
        try
        {
            var handler = new ScriptedHandler(
            [
                () => Sse(Text("thinking out loud", "stop")),
                () => Sse(ToolCall("call_1", "SubmitSubagentReport", """{\"summary\":\"all done\"}""")),
            ]);
            using var http = new HttpClient(handler);
            var (_, child) = CreateChild(http, workDir);

            var result = await child.PromptAsync("# Task\n\ndo it");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            Assert.Equal(2, handler.PostCount);
            Assert.Equal(DysonSessionStatus.Completed, child.Status);
            var gate = Assert.Single(GateLogs(child));
            Assert.StartsWith("child report gate: nudged for SubmitSubagentReport", gate, StringComparison.Ordinal);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Fact]
    public async Task InterimText_AfterANonToolRound_IsTaggedWithTheToolRoundOrdinal()
    {
        var workDir = CreateWorkDir();
        try
        {
            // Loop round 0 is a nudged text-only reply; the tool round is loop round 1 but tool round 0.
            const string words = """{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"interim words"}}]}""";
            var handler = new ScriptedHandler(
            [
                () => Sse(Text("thinking out loud", "stop")),
                () => Sse(words, ToolCall("call_1", "GetDateTime", "{}")),
                () => Sse(ToolCall("call_2", "SubmitSubagentReport", """{\"summary\":\"all done\"}""")),
            ]);
            using var http = new HttpClient(handler);
            var (_, child) = CreateChild(http, workDir);

            var result = await child.PromptAsync("# Task\n\ndo it");

            Assert.True(result.IsSuccess, result.IsError ? result.Error : "");
            var turn = Assert.Single(child.Turns);
            var interim = Assert.Single(turn.ReasoningLog, s => s.Kind == DysonReasoningSegmentKind.InterimText);
            Assert.Equal(0, interim.RoundIndex);
            var (calls, texts) = DysonRemoteToolCalls.Project(turn);
            Assert.Equal(0, calls![0].Round);
            Assert.Equal(0, Assert.Single(texts!).Round);
        }
        finally
        {
            TryDelete(workDir);
        }
    }

    [Theory]
    [InlineData("stop", "stop")]
    [InlineData("length", "length")]
    [InlineData("done", "done")]
    [InlineData("completed", "completed")]
    [InlineData("SECRET-provider-value", "unknown")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    public void NormalizeFinishReason_KnownPassesThrough_ElseUnknown(string? raw, string expected) =>
        Assert.Equal(expected, OpenAiCompatibleHttp.NormalizeFinishReason(raw));

    [Theory]
    [InlineData("""{"status":"completed","output":[]}""", "completed")]
    [InlineData("""{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[]}""", "max_output_tokens")]
    [InlineData("""{"status":"incomplete","incomplete_details":{"reason":"content_filter"},"output":[]}""", "incomplete")]
    [InlineData("""{"status":"failed","output":[]}""", "unknown")]
    public void ResponsesParse_FinishReason_IsNormalized(string json, string expected)
    {
        var parsed = OpenAiResponsesClient.Parse((JsonObject)JsonNode.Parse(json)!);

        Assert.True(parsed.IsSuccess);
        Assert.Equal(expected, parsed.Value.FinishReason);
    }

    private static List<string> GateLogs(DysonAgentSession session) =>
        session.SnapshotLog().Where(l => l.StartsWith("child report gate:", StringComparison.Ordinal)).ToList();

    private static bool HasReportTool(string body) =>
        JsonNode.Parse(body)!["tools"]!.AsArray()
            .Any(t => t?["function"]?["name"]?.GetValue<string>() == "SubmitSubagentReport");

    private static (OpenAiCompatibleAgentSession Parent, OpenAiCompatibleAgentSession Child) CreateChild(
        HttpClient http,
        string workDir,
        DysonAgentSessionConfig? childConfig = null)
    {
        var parent = CreateSession(http, workDir, DysonAgentModes.MetaAgent, new DysonAgentSessionConfig());
        var child = CreateSession(http, workDir, DysonAgentModes.Drone, childConfig ?? new DysonAgentSessionConfig());
        typeof(DysonAgentSession).GetProperty(nameof(DysonAgentSession.Id))!.SetValue(child, 1);
        parent.RestoreRegisteredSubagent(child);
        return (parent, child);
    }

    private static OpenAiCompatibleAgentSession CreateSession(
        HttpClient http,
        string workDir,
        string mode,
        DysonAgentSessionConfig config)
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
        return new OpenAiCompatibleAgentSession(mode, config, provider, http, workDir);
    }

    private static string Text(string jsonEscapedText, string finishReason) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","content":"{{{jsonEscapedText}}}"},"finish_reason":"{{{finishReason}}}"}]}""";

    private static string ToolCall(string callId, string name, string args) =>
        $$$"""{"id":"c1","choices":[{"index":0,"delta":{"role":"assistant","tool_calls":[{"index":0,"id":"{{{callId}}}","type":"function","function":{"name":"{{{name}}}","arguments":"{{{args}}}"}}]},"finish_reason":"tool_calls"}]}""";

    private static HttpResponseMessage Sse(params string[] chunks)
    {
        var sb = new StringBuilder();
        foreach (var chunk in chunks)
            sb.Append("data: ").Append(chunk).Append("\n\n");
        sb.Append("data: [DONE]\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream"),
        };
    }

    private static string CreateWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dyson-reportgate-" + Guid.NewGuid().ToString("N"));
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

    private sealed class ScriptedHandler(IReadOnlyList<Func<HttpResponseMessage>> responses) : HttpMessageHandler
    {
        private int _index;

        public int PostCount { get; private set; }

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            PostCount++;
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return _index < responses.Count
                ? responses[_index++]()
                : new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("no more scripted responses"),
                };
        }
    }
}
