using System.Text.Json;
using System.Text.Json.Nodes;

using DysonHarness;

namespace Harness.Tests;

/// <summary>ActualizeA2UISurface: the surface moves to a new newest bubble, the old bubble loses it, and the guards.</summary>
public class DysonActualizeA2uiSurfaceTests
{
    [Fact]
    public void Move_puts_surface_on_a_new_last_turn_and_clears_the_old_bubble()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        var first = Apply(session, "status", "Build status");
        Apply(session, "other", "Other");
        session.AppendDisplayInfoTurn("A later plain post");
        var updated = new List<DysonAgentTurn>();
        var added = new List<DysonAgentTurn>();
        session.TurnUpdated += (_, t) => updated.Add(t);
        session.TurnAdded += (_, t) => added.Add(t);

        var moved = session.TryActualizeA2uiSurface("status", null);

        Assert.False(moved.IsError, moved.IsError ? moved.Error : null);
        Assert.True(moved.Value.Moved);
        Assert.Equal(first, moved.Value.FromTurnId);
        var last = session.Turns[^1];
        Assert.Equal(moved.Value.TurnId, last.Id);
        Assert.Equal("Build status", last.AssistantText);
        Assert.Equal("status", last.A2uiSurface!.SurfaceId);
        Assert.Equal("one", last.A2uiSurface.Components["root"]["text"]!.GetValue<string>());

        var old = session.Turns.Single(t => t.Id == first);
        Assert.Null(old.A2uiSurface);
        Assert.EndsWith(DysonAgentSession.A2uiMovedMarker, old.AssistantText, StringComparison.Ordinal);
        Assert.Equal([old], updated);
        Assert.Equal([last], added);

        // The old position no longer shows it: exactly one chat item carries the surface, the newest.
        var items = MetaChatItems.Build(session.Turns, []);
        var withSurface = Assert.Single(items, i => i.A2uiSurface?.SurfaceId == "status");
        Assert.Equal(last.Id, withSurface.TurnId);
        Assert.Equal(items[^1].Key, withSurface.Key);

        // Updates keep targeting the moved copy.
        var again = session.TryApplyA2ui(Parse(Update("status", "two")), null, null);
        Assert.False(again.IsError);
        Assert.Equal(last.Id, again.Value.TurnId);
    }

    [Fact]
    public void Message_replaces_the_bubble_text_and_a_second_move_does_not_stack_markers()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        Apply(session, "status", "Build status");
        session.AppendDisplayInfoTurn("later");

        var moved = session.TryActualizeA2uiSurface("status", "  Here it is again  ");
        Assert.Equal("Here it is again", session.Turns[^1].AssistantText);

        session.AppendDisplayInfoTurn("even later");
        var twice = session.TryActualizeA2uiSurface("status", null);
        Assert.True(twice.Value.Moved);
        Assert.Equal("Here it is again", session.Turns[^1].AssistantText);
        Assert.Equal(moved.Value.TurnId, twice.Value.FromTurnId);
        Assert.Single(session.Turns, t => t.A2uiSurface is not null);
    }

    [Fact]
    public void Aged_out_surface_counts_as_newest_and_renders_again()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        for (var i = 0; i <= DysonA2uiProtocol.MaxRenderedSurfaces; i++)
            Apply(session, "s" + i, "post " + i);
        Assert.True(DysonA2uiSurfaceWindow.FirstRenderedIndex(session.Turns) > 0);
        Assert.DoesNotContain(MetaChatItems.Build(session.Turns, []), i => i.A2uiSurface?.SurfaceId == "s0");

        var moved = session.TryActualizeA2uiSurface("s0", null);

        Assert.True(moved.Value.Moved);
        Assert.True(session.Turns.Count - 1 >= DysonA2uiSurfaceWindow.FirstRenderedIndex(session.Turns));
        var items = MetaChatItems.Build(session.Turns, []);
        Assert.Equal("s0", items[^1].A2uiSurface?.SurfaceId);
        // s1 is now the one that aged out.
        Assert.DoesNotContain(items, i => i.A2uiSurface?.SurfaceId == "s1");
    }

    [Fact]
    public void Hud_unknown_and_stub_ids_are_rejected_and_change_nothing()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        Assert.False(session.TryApplyA2ui(Parse(Create(DysonMetaHud.SurfaceId, Text("root", "hud"))), null, null).IsError);
        session.NoteA2uiError("broken", null, null, DysonA2uiError.Validation("broken", "/messages/0", "bad"));
        var before = session.Turns.Count;

        var hud = session.TryActualizeA2uiSurface(DysonMetaHud.SurfaceId, null);
        Assert.True(hud.IsError);
        Assert.Contains("HUD", hud.Error, StringComparison.Ordinal);

        var unknown = session.TryActualizeA2uiSurface("nope", null);
        Assert.True(unknown.IsError);
        Assert.Contains("not found", unknown.Error, StringComparison.Ordinal);

        var stub = session.TryActualizeA2uiSurface("broken", null);
        Assert.True(stub.IsError);

        Assert.Equal(before, session.Turns.Count);
        Assert.NotNull(DysonMetaHud.FindTurn(session.Turns)!.A2uiSurface);
    }

    [Fact]
    public void Latest_bubble_is_a_no_op_with_moved_false()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        var turnId = Apply(session, "status", "Build status");
        var updates = 0;
        session.TurnUpdated += (_, _) => updates++;

        var same = session.TryActualizeA2uiSurface("status", null);

        Assert.False(same.IsError);
        Assert.False(same.Value.Moved);
        Assert.Equal(turnId, same.Value.TurnId);
        Assert.Single(session.Turns);
        Assert.Equal("Build status", session.Turns[0].AssistantText);
        Assert.Equal(0, updates);
    }

    [Fact]
    public void Open_question_form_moves_with_its_card_and_answered_one_is_refused()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        var question = new DysonUserQuestion(Guid.NewGuid(), "Pick", ["A", "B"], false, true, null);
        var questionTurn = session.AppendDisplayInfoTurn("Which one?", userQuestion: question);
        Assert.False(session.TryApplyA2ui(Parse(Create("form", Text("root", "pick"))), question.Id, null).IsError);
        session.AppendDisplayInfoTurn("later");

        var moved = session.TryActualizeA2uiSurface("form", null);

        Assert.True(moved.Value.Moved);
        var last = session.Turns[^1];
        Assert.Equal(question.Id, last.UserQuestion!.Id);
        Assert.Equal(question.Id, last.A2uiSurface!.QuestionId);
        Assert.Null(questionTurn.UserQuestion);
        Assert.Null(questionTurn.A2uiSurface);
        Assert.Equal(question.Id, Assert.Single(session.ListUserQuestions(false)).Id);

        // The answer path still finds the card on its new turn.
        Assert.False(session.TryRecordUserQuestionAnswer(question.Id, ["A"], null).IsError);
        session.AppendDisplayInfoTurn("after the answer");
        var answered = session.TryActualizeA2uiSurface("form", null);
        Assert.True(answered.IsError);
        Assert.Contains("answered", answered.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Bound_form_of_an_embedded_question_and_a_double_embedding_layout_are_refused()
    {
        var session = new StubSession(DysonAgentModes.MetaAgent);
        var question = new DysonUserQuestion(Guid.NewGuid(), "Pick", ["A", "B"], false, true, null);
        session.AppendDisplayInfoTurn("Which one?", userQuestion: question);
        Assert.False(session.TryApplyA2ui(Parse(Create("form", Text("root", "pick"))), question.Id, null).IsError);
        Assert.False(session.TryApplyA2ui(Parse(Slot("layout", question.Id)), null, "Layout").IsError);
        session.AppendDisplayInfoTurn("later");
        var before = session.Turns.Count;

        // The question is drawn inside 'layout', which hides its own card and bound form: moving the form would show nothing.
        var form = session.TryActualizeA2uiSurface("form", null);
        Assert.True(form.IsError);
        Assert.Contains("embedded in surface 'layout'", form.Error, StringComparison.Ordinal);
        Assert.Equal(before, session.Turns.Count);

        // An aged-out layout embedding the same question as a rendered one must not come back (two embeddings).
        var second = new DysonUserQuestion(Guid.NewGuid(), "Next", ["A", "B"], false, true, null);
        session.AppendDisplayInfoTurn("Second?", userQuestion: second);
        Assert.False(session.TryApplyA2ui(Parse(Slot("old_layout", second.Id)), null, "Old").IsError);
        for (var i = 0; i < DysonA2uiProtocol.MaxRenderedSurfaces; i++)
            Apply(session, "fill" + i, "fill " + i);
        Assert.False(session.TryApplyA2ui(Parse(Slot("new_layout", second.Id)), null, "New").IsError);

        var stale = session.TryActualizeA2uiSurface("old_layout", null);
        Assert.True(stale.IsError);
        Assert.Contains("'new_layout' already embeds", stale.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Tool_is_root_meta_only_and_returns_ids()
    {
        var meta = DysonSessionToolsetBuilder.Build(new DysonAgentSessionConfig(), DysonAgentModes.MetaAgent);
        Assert.True(meta.Tools.ContainsKey("ActualizeA2UISurface"));
        Assert.Contains("bottom of the meta chat as the newest message", meta.Tools["ActualizeA2UISurface"].Description, StringComparison.Ordinal);
        foreach (var mode in new[] { DysonAgentModes.Work, DysonAgentModes.MetaAgentDrone, DysonAgentModes.Drone, DysonAgentModes.Explore })
            Assert.False(DysonSessionToolsetBuilder.Build(new DysonAgentSessionConfig(), mode).Tools.ContainsKey("ActualizeA2UISurface"), mode);

        using var http = new HttpClient();
        var work = new StubSession(DysonAgentModes.Work);
        work.McpPipeline.Tools["ActualizeA2UISurface"] = meta.Tools["ActualizeA2UISurface"];
        var workExecutor = await DysonWorkspaceTestFs.CreateExecutorAsync(work, Path.GetTempPath(), http);
        var rejected = await workExecutor.ExecuteAsync(Call("""{"surfaceId":"s"}"""));
        Assert.True(rejected.IsError);
        Assert.Equal("ActualizeA2UISurface is only available in Meta Agent mode.", rejected.Content);

        var session = new StubSession(DysonAgentModes.MetaAgent);
        var executor = await DysonWorkspaceTestFs.CreateExecutorAsync(session, Path.GetTempPath(), http);
        var from = Apply(session, "status", "Build status");
        session.AppendDisplayInfoTurn("later");

        var unknown = await executor.ExecuteAsync(Call("""{"surfaceId":"missing"}"""));
        Assert.True(unknown.IsError);
        Assert.StartsWith("ActualizeA2UISurface: surface 'missing' not found", unknown.Content, StringComparison.Ordinal);
        var hud = await executor.ExecuteAsync(Call("""{"surfaceId":"meta_hud_surface"}"""));
        Assert.True(hud.IsError);

        var ok = await executor.ExecuteAsync(Call("""{"surfaceId":"status","message":"Again"}"""));
        Assert.False(ok.IsError, ok.Content);
        using var doc = JsonDocument.Parse(ok.Content);
        Assert.True(doc.RootElement.GetProperty("moved").GetBoolean());
        Assert.Equal(from, doc.RootElement.GetProperty("fromTurnId").GetGuid());
        Assert.Equal(session.Turns[^1].Id, doc.RootElement.GetProperty("turnId").GetGuid());

        var noop = await executor.ExecuteAsync(Call("""{"surfaceId":"status"}"""));
        using var noopDoc = JsonDocument.Parse(noop.Content);
        Assert.False(noopDoc.RootElement.GetProperty("moved").GetBoolean());
    }

    [Fact]
    public async Task Pending_row_insert_is_idempotent_and_repoints_the_turn_keeping_the_parked_event()
    {
        var (accessor, path) = DysonTempDb.OpenFileAccessor();
        try
        {
            var created = await DysonTempDb.Sessions(accessor).CreateSessionAsync(new DysonSessionCreateRequest
            {
                AgentMode = DysonAgentModes.MetaAgent,
                SystemPromptSnapshot = "root",
                Title = "move",
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            var sessionId = created.Value;
            var repo = DysonTempDb.PendingUserQuestions(accessor);
            var session = new StubSession(DysonAgentModes.MetaAgent, repo, sessionId);

            var question = new DysonUserQuestion(Guid.NewGuid(), "Pick", ["A", "B"], false, true, null);
            var oldTurn = session.AppendDisplayInfoTurn("Which one?", userQuestion: question);
            var eventId = Guid.NewGuid();
            var row = await repo.CreateAsync(new DysonPendingUserQuestion(
                0, sessionId, oldTurn.Id, question.Id, "Which one?", "Pick", ["A", "B"], false, true, 7, eventId, DateTime.UtcNow));
            Assert.False(row.IsError, row.IsError ? row.Error : null);

            // Same turn again: no second row.
            var same = await DysonPendingUserQuestionHooks.InsertAsync(session, oldTurn);
            Assert.Equal(row.Value, same.Value);
            var createdUtc = Assert.Single((await repo.ListAsync(sessionId)).Value).CreatedUtc;

            Assert.False(session.TryApplyA2ui(Parse(Create("form", Text("root", "pick"))), question.Id, null).IsError);
            session.AppendDisplayInfoTurn("later");
            var moved = session.TryActualizeA2uiSurface("form", null);
            var reinserted = await DysonPendingUserQuestionHooks.InsertAsync(session, moved.Value.Turn);
            Assert.False(reinserted.IsError, reinserted.IsError ? reinserted.Error : null);

            var only = Assert.Single((await repo.ListAsync(sessionId)).Value);
            Assert.Equal(row.Value, only.Id);
            Assert.Equal(createdUtc, only.CreatedUtc);
            Assert.Equal(moved.Value.TurnId, only.TurnId);
            Assert.Equal(question.Id, only.QuestionGuid);
            Assert.Equal(7, only.SubagentId);
            Assert.Equal(eventId, only.EventId);
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    private static Guid Apply(StubSession session, string surfaceId, string message)
    {
        var applied = session.TryApplyA2ui(Parse(Create(surfaceId, Text("root", "one"))), null, message);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        return applied.Value.TurnId;
    }

    private static DysonToolCall Call(string args) => new()
    {
        CallId = Guid.NewGuid().ToString("N"),
        ToolName = "ActualizeA2UISurface",
        Stage = 1,
        ArgumentsJson = args,
    };

    private static IReadOnlyList<DysonA2uiMessage> Parse(params JsonObject[] envelopes)
    {
        var parsed = DysonA2uiValidator.Parse(new JsonArray(envelopes).ToJsonString());
        Assert.False(parsed.IsError, parsed.IsError ? parsed.Error.ToWireJson() : null);
        return parsed.Value;
    }

    private static JsonObject Env(string kind, JsonObject body) =>
        new() { ["version"] = "1.0", [kind] = body };

    private static JsonObject Create(string surfaceId, params JsonObject[] components) =>
        Env("createSurface", new JsonObject { ["surfaceId"] = surfaceId, ["components"] = new JsonArray(components) });

    private static JsonObject Update(string surfaceId, string text) =>
        Env("updateComponents", new JsonObject { ["surfaceId"] = surfaceId, ["components"] = new JsonArray(Text("root", text)) });

    private static JsonObject Slot(string surfaceId, Guid questionId) =>
        Create(
            surfaceId,
            new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray("q") },
            new JsonObject { ["id"] = "q", ["component"] = "QuestionSlot", ["questionId"] = questionId.ToString("D") });

    private static JsonObject Text(string id, string text) =>
        new() { ["id"] = id, ["component"] = "Text", ["text"] = text };

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession : DysonAgentSession
    {
        public StubSession(string mode, IDysonPendingUserQuestionRepository? pending = null, Guid persistenceId = default)
            : base(mode, new DysonAgentSessionConfig { PendingUserQuestions = pending }, new StubProvider())
        {
            if (persistenceId != Guid.Empty)
                PersistenceId = persistenceId;
        }

        public override Task<Result<DysonStartSubagentResult, string>> CreateChildAsync(
            string agentMode,
            string task,
            string? context = null,
            IReadOnlyList<DysonSessionTodoReplaceItem>? initialTodos = null,
            string? modelSlug = null,
            string? reasoningEffort = null,
            IReadOnlyList<string>? contextFiles = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(string prompt, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(DysonAgentTurn turn, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptBeginBuildPlanAsync(
            string planRelativePath,
            IReadOnlyList<string>? reportBlocks = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            DysonAgentInterrupt interrupt,
            string? title = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptSubagentReportProcessingAsync(
            string instruction,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptShellExitedAsync(
            DysonAgentInterrupt interrupt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
