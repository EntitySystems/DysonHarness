using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DysonHarness;

namespace Harness.Tests;

/// <summary>C27 tool-call log projection: statuses, rounds, caps, redaction, detail truncation, engine stamps, fixture drift.</summary>
public class DysonRemoteToolCallsTests
{
    internal static readonly JsonSerializerOptions HubJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static DysonAgentTurn NewTurn() => new()
    {
        Kind = DysonAgentTurnKind.Normal,
        Instruction = "go",
        StartedUtc = DateTime.UtcNow,
    };

    private static DysonToolCall Call(string id, string tool = "ReadFile", string args = """{"path":"src/A.cs"}""", int stage = 1) =>
        new() { CallId = id, ToolName = tool, Stage = stage, ArgumentsJson = args };

    private static DysonToolCallResult Result(DysonToolCall call, string content, bool isError = false, DateTimeOffset? at = null) => new()
    {
        CallId = call.CallId,
        ToolName = call.ToolName,
        Stage = call.Stage,
        Content = content,
        IsError = isError,
        CompletedAt = at ?? DateTimeOffset.UtcNow,
    };

    [Fact]
    public void Classic_turn_maps_statuses_rounds_summary_preview_and_stamps()
    {
        var turn = NewTurn();
        var a = Call("a");
        var b = Call("b", "ShellExecute", """{"shell":"PowerShell","command":"dotnet test"}""");
        var c = Call("c");
        var d = Call("d", "Grep", """{"pattern":"x"}""", stage: 2);
        turn.ToolCalls.AddRange([a, b, c, d]);
        turn.ToolRoundCallCounts.Add(2); // a, b = round 0; c, d past the recorded sum = current round 1
        turn.PrepareAdditionalTrackedCalls();
        var done = new DateTimeOffset(2026, 11, 29, 10, 0, 5, TimeSpan.Zero);
        var tracked = turn.TrackedToolCalls;
        tracked[0].SetWorking();
        tracked[0].SetCompleted(Result(a, "first line\nsecond line", at: done));
        tracked[1].SetWorking();
        tracked[1].SetFailed(Result(b, "exitCode=1", isError: true));
        tracked[2].SetWorking();
        turn.AppendReasoningRound(0, null, "Let me look.", includeInterimText: true);
        turn.AppendReasoningRound(0, "private thought", null, includeInterimText: false);

        var (calls, interim) = DysonRemoteToolCalls.Project(turn);

        Assert.NotNull(calls);
        Assert.Equal(["Completed", "Failed", "Working", "Queued"], calls.Select(x => x.Status));
        Assert.Equal([0, 0, 1, 1], calls.Select(x => x.Round));
        Assert.Equal(DysonToolCallUi.GetCollapsedSummary("ReadFile", a.ArgumentsJson, "first line\nsecond line", true).Text, calls[0].Summary);
        Assert.Equal("first line", calls[0].ResultPreview);
        Assert.Null(calls[0].IsError);
        Assert.NotNull(calls[0].StartedUtc);
        Assert.Equal(done.UtcDateTime, calls[0].CompletedUtc);
        Assert.True(calls[1].IsError);
        Assert.NotNull(calls[2].StartedUtc);
        Assert.Null(calls[2].ResultPreview);
        Assert.Null(calls[2].CompletedUtc);
        Assert.Null(calls[3].StartedUtc);
        Assert.Null(calls[3].ResultPreview);
        Assert.Equal(new InterimTextDto(0, "Let me look."), Assert.Single(interim!));
    }

    [Fact]
    public void Untracked_calls_are_queued_placeholders_and_empty_turn_projects_nulls()
    {
        var turn = NewTurn();
        Assert.Equal((null, null), DysonRemoteToolCalls.Project(turn));

        turn.ToolCalls.Add(Call("a"));
        var (calls, _) = DysonRemoteToolCalls.Project(turn);

        Assert.Equal("Queued", Assert.Single(calls!).Status);
    }

    [Fact]
    public void ToTurnDto_leaves_both_lists_null_for_a_meta_root()
    {
        var turn = NewTurn();
        turn.ToolCalls.Add(Call("a"));
        turn.AppendReasoningRound(0, null, "hello", includeInterimText: true);

        var classic = DysonRemoteSessionFacade.ToTurnDto(turn);
        var meta = DysonRemoteSessionFacade.ToTurnDto(turn, metaRoot: true);

        Assert.NotNull(classic.ToolCalls);
        Assert.NotNull(classic.InterimTexts);
        Assert.Null(meta.ToolCalls);
        Assert.Null(meta.InterimTexts);
    }

    [Fact]
    public void Caps_keep_the_newest_calls_and_cut_summary_preview_and_interim_with_an_ellipsis()
    {
        var turn = NewTurn();
        for (var i = 0; i < DysonRemoteToolCalls.MaxRemoteToolCallsPerTurn + 5; i++)
            turn.ToolCalls.Add(Call("c" + i));
        var long1 = Call("long", "ShellExecute", JsonSerializer.Serialize(new { shell = "PowerShell", command = new string('x', 500) }));
        turn.ToolCalls.Add(long1);
        turn.PrepareAdditionalTrackedCalls();
        var last = turn.TrackedToolCalls[^1];
        last.SetWorking();
        last.SetCompleted(Result(long1, new string('p', 500)));
        turn.AppendReasoningRound(0, null, new string('t', 5000), includeInterimText: true);

        var (calls, interim) = DysonRemoteToolCalls.Project(turn);

        Assert.Equal(DysonRemoteToolCalls.MaxRemoteToolCallsPerTurn, calls!.Count);
        Assert.Equal("c6", calls[0].CallId);
        Assert.Equal("long", calls[^1].CallId);
        Assert.InRange(calls[^1].Summary!.Length, 1, DysonRemoteToolCalls.MaxSummaryLength);
        Assert.EndsWith("…", calls[^1].Summary);
        Assert.Equal(DysonRemoteToolCalls.MaxPreviewLength, calls[^1].ResultPreview!.Length);
        Assert.EndsWith("…", calls[^1].ResultPreview);
        Assert.Equal(DysonRemoteToolCalls.MaxInterimTextLength, interim![0].Text.Length);
        Assert.EndsWith("…", interim[0].Text);
    }

    [Theory]
    [InlineData("RequestSecureData", """{"key":"GITHUB_TOKEN"}""")]
    [InlineData("ListSecureDataKeys", "{}")]
    [InlineData("WriteSecureDataToFile", """{"key":"GITHUB_TOKEN","path":"tmp.txt"}""")]
    [InlineData("DeleteSecureData", """{"key":"GITHUB_TOKEN"}""")]
    [InlineData("ReadFile", """{"path":"src/.env"}""")]
    [InlineData("WriteFile", """{"path":"certs/server.pem","content":"-----BEGIN"}""")]
    public void Secure_tools_and_secret_paths_are_redacted_everywhere(string tool, string args)
    {
        var turn = NewTurn();
        var call = Call("r1", tool, args);
        turn.ToolCalls.Add(call);
        turn.PrepareAdditionalTrackedCalls();
        turn.TrackedToolCalls[0].SetWorking();
        turn.TrackedToolCalls[0].SetCompleted(Result(call, "TOP-SECRET-VALUE"));

        var dto = Assert.Single(DysonRemoteToolCalls.Project(turn).ToolCalls!);
        var detail = DysonRemoteToolCalls.Detail(turn, "r1")!;

        Assert.True(dto.Redacted);
        Assert.Equal(tool, dto.Summary);
        Assert.Null(dto.ResultPreview);
        Assert.Null(dto.IsError);
        Assert.Equal("{}", detail.ArgumentsJson);
        Assert.Equal("[content not logged]", detail.Result);
        Assert.True(detail.Redacted);
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(detail, HubJson), StringComparison.Ordinal);
        Assert.DoesNotContain("GITHUB_TOKEN", JsonSerializer.Serialize(dto, HubJson), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"path":"C:\\x\\.env","content":"SEC""")]
    [InlineData("""{"content":"x","path": "certs/server.pem""")]
    public void Truncated_arguments_with_a_secret_path_are_redacted_everywhere(string args)
    {
        var turn = NewTurn();
        var call = new DysonToolCall { CallId = "t1", ToolName = "WriteFile", Stage = 1, ArgumentsJson = args, ArgumentsError = "unterminated" };
        turn.ToolCalls.Add(call);
        turn.PrepareAdditionalTrackedCalls();
        turn.TrackedToolCalls[0].SetWorking();
        turn.TrackedToolCalls[0].SetCompleted(Result(call, "TOP-SECRET-VALUE"));

        var dto = Assert.Single(DysonRemoteToolCalls.Project(turn).ToolCalls!);
        var detail = DysonRemoteToolCalls.Detail(turn, "t1")!;

        Assert.True(dto.Redacted);
        Assert.Equal("WriteFile", dto.Summary);
        Assert.Null(dto.ResultPreview);
        Assert.Equal("{}", detail.ArgumentsJson);
        Assert.Null(detail.ArgumentsError);
        Assert.DoesNotContain("SEC", JsonSerializer.Serialize(detail, HubJson), StringComparison.Ordinal);
    }

    [Fact]
    public void Truncated_arguments_with_a_plain_path_are_not_redacted()
    {
        Assert.False(DysonRemoteToolCalls.IsRedacted(Call("a", "WriteFile", """{"path":"src\\A.cs","content":"SEC""")));
    }

    [Fact]
    public void Plain_paths_are_not_redacted()
    {
        Assert.False(DysonRemoteToolCalls.IsRedacted(Call("a", "ReadFile", """{"path":"README.md"}""")));
        Assert.False(DysonRemoteToolCalls.IsRedacted(Call("a", "ShellExecute", """{"command":"ls"}""")));
    }

    [Fact]
    public void Detail_cuts_arguments_and_result_at_64Ki_and_flags_it()
    {
        var turn = NewTurn();
        var big = Call("big", "ShellExecute", "{\"command\":\"" + new string('a', 70_000) + "\"}");
        var small = Call("small");
        turn.ToolCalls.AddRange([big, small]);
        turn.PrepareAdditionalTrackedCalls();
        turn.TrackedToolCalls[0].SetWorking();
        turn.TrackedToolCalls[0].SetCompleted(Result(big, new string('r', 70_000)));
        turn.TrackedToolCalls[1].SetWorking();
        turn.TrackedToolCalls[1].SetCompleted(Result(small, "ok"));

        var cut = DysonRemoteToolCalls.Detail(turn, "big")!;
        var whole = DysonRemoteToolCalls.Detail(turn, "small")!;

        Assert.Equal(DysonRemoteToolCalls.MaxDetailLength, cut.ArgumentsJson.Length);
        Assert.True(cut.ArgumentsTruncated);
        Assert.Equal(DysonRemoteToolCalls.MaxDetailLength, cut.Result!.Length);
        Assert.True(cut.ResultTruncated);
        Assert.Null(whole.ArgumentsTruncated);
        Assert.Null(whole.ResultTruncated);
        Assert.Equal("ok", whole.Result);
        Assert.Null(DysonRemoteToolCalls.Detail(turn, "nope"));
    }

    [Fact]
    public void Snapshot_never_throws_while_another_thread_tracks_calls()
    {
        var turn = NewTurn();
        var done = false;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
                _ = turn.SnapshotTrackedToolCalls().Select(t => t.Call.CallId).ToList();
        });

        for (var i = 0; i < 1000; i++)
        {
            turn.ToolCalls.Add(Call("c" + i));
            turn.PrepareAdditionalTrackedCalls();
        }

        Volatile.Write(ref done, true);
        reader.GetAwaiter().GetResult();
        Assert.Equal(1000, turn.SnapshotTrackedToolCalls().Length);
    }

    [Fact]
    public void StartedUtc_survives_a_tool_state_round_trip_and_old_rows_still_load()
    {
        var turn = NewTurn();
        var call = Call("a");
        turn.ToolCalls.Add(call);
        turn.PrepareAdditionalTrackedCalls();
        Assert.Null(turn.TrackedToolCalls[0].StartedUtc);
        turn.TrackedToolCalls[0].SetWorking();
        var started = turn.TrackedToolCalls[0].StartedUtc;
        Assert.NotNull(started);
        turn.TrackedToolCalls[0].SetCompleted(Result(call, "ok"));

        var json = DysonTurnToolStateSerializer.CaptureFromTurn(turn);
        var state = DysonTurnToolStateSerializer.Deserialize(json);
        var restored = NewTurn();
        restored.ToolCalls.Add(call);
        DysonTurnToolStateSerializer.ApplyToTurn(restored, json);

        Assert.Contains("startedUtc", json, StringComparison.Ordinal);
        Assert.Equal(started, state.Tracked[0].StartedUtc);
        Assert.Equal(started, restored.TrackedToolCalls[0].StartedUtc);

        var old = DysonTurnToolStateSerializer.Deserialize("""{"tracked":[{"callId":"a","status":2}]}""");
        Assert.Null(old.Tracked[0].StartedUtc);
    }

    [Fact]
    public void Contract_fixtures_decode_into_the_dtos_and_keep_every_field_name()
    {
        var conversation = Load<ConversationDto>("hub-conversation-tool-calls.json", out var conversationNode);
        var detail = Load<ToolCallDetailDto>("hub-tool-call.json", out var detailNode);
        var eventNode = Parse("hub-event-turn-upserted-tool-calls.json");
        var turn = eventNode.AsArray()[1]!.Deserialize<TurnDto>(HubJson)!;

        Assert.Equal(312, conversation.Turns[0].ToolCallCount);
        Assert.True(conversation.Turns[0].ToolCallCount > conversation.Turns[0].ToolCalls!.Count);
        var calls = conversation.Turns[1].ToolCalls!;
        Assert.Equal(["Completed", "Failed", "Completed", "Completed", "Working", "Queued", "Paused"], calls.Select(c => c.Status));
        Assert.True(calls[1].IsError);
        Assert.True(calls[2].Redacted);
        Assert.Equal([0, 0, 0, 1, 1, 1, 1], calls.Select(c => c.Round));
        Assert.Equal(2, conversation.Turns[1].InterimTexts!.Count);
        Assert.True(detail.ArgumentsTruncated);
        Assert.True(detail.ResultTruncated);
        Assert.Equal("Working", turn.ToolCalls![0].Status);

        AssertSameKeys(conversationNode, JsonSerializer.SerializeToNode(conversation, HubJson)!);
        AssertSameKeys(detailNode, JsonSerializer.SerializeToNode(detail, HubJson)!);
        AssertSameKeys(eventNode.AsArray()[1]!, JsonSerializer.SerializeToNode(turn, HubJson)!);
    }

    internal static JsonNode Parse(string file)
    {
        var node = JsonNode.Parse(File.ReadAllText(Path.Combine(FindRepoRoot(), "mobile", "contract-fixtures", "v1", file)))!;
        StripKey(node, "futureField");
        return node;
    }

    internal static T Load<T>(string file, out JsonNode node)
    {
        node = Parse(file);
        return node.Deserialize<T>(HubJson)!;
    }

    // The fixtures deliberately carry a future field; the C# records ignore it, so it is stripped from the expectation.
    private static void StripKey(JsonNode node, string key)
    {
        if (node is JsonObject obj)
        {
            obj.Remove(key);
            foreach (var child in obj.Select(p => p.Value).ToList())
            {
                if (child is not null)
                    StripKey(child, key);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
            {
                if (child is not null)
                    StripKey(child, key);
            }
        }
    }

    /// <summary>Same property names at every level (values like timestamps may be re-formatted).</summary>
    internal static void AssertSameKeys(JsonNode expected, JsonNode actual, string path = "$")
    {
        switch (expected)
        {
            case JsonObject e:
                var a = Assert.IsType<JsonObject>(actual);
                Assert.Equal(e.Select(p => p.Key).Order(StringComparer.Ordinal), a.Select(p => p.Key).Order(StringComparer.Ordinal));
                foreach (var (key, value) in e)
                {
                    if (value is not null)
                        AssertSameKeys(value, a[key]!, path + "." + key);
                }

                break;
            case JsonArray ea:
                var aa = Assert.IsType<JsonArray>(actual);
                Assert.True(ea.Count == aa.Count, $"{path}: array length");
                for (var i = 0; i < ea.Count; i++)
                    AssertSameKeys(ea[i]!, aa[i]!, $"{path}[{i}]");
                break;
        }
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "mobile", "contract-fixtures")))
                return dir.FullName;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }
}
