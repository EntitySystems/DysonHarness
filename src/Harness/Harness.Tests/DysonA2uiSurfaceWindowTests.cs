using System.Text.Json.Nodes;

using DysonHarness;
using Harness.UI.Components.Meta;

namespace Harness.Tests;

/// <summary>Newest-50 A2UI display window: no creation cap, derived render set, update/delete/reload/question behavior.</summary>
public class DysonA2uiSurfaceWindowTests
{
    private const string DysonCatalog = "a2ui://dyson/catalogs/v1/catalog.json";
    private const int Max = DysonA2uiProtocol.MaxRenderedSurfaces;

    [Fact]
    public void Fifty_one_creations_succeed_and_exactly_the_newest_fifty_render_with_all_text()
    {
        var session = new StubSession();
        for (var i = 0; i < Max + 1; i++)
            Create(session, "s" + i, "t" + i);

        Assert.Equal(Max + 1, session.Turns.Count);
        var items = MetaChatItems.Build(session.Turns, []);

        Assert.Equal(Max + 1, items.Count);
        Assert.Equal(Enumerable.Range(0, Max + 1).Select(i => "t" + i), items.Select(i => i.Text));
        Assert.Null(items[0].A2uiSurface);
        Assert.Equal(
            Enumerable.Range(1, Max).Select(i => "s" + i),
            items.Skip(1).Select(i => i.A2uiSurface!.SurfaceId));
        // The aged-out surface is hidden, not destroyed.
        Assert.NotNull(session.Turns[0].A2uiSurface);
    }

    [Fact]
    public void Update_keeps_order_and_an_aged_out_surface_updates_without_coming_back()
    {
        var session = new StubSession();
        for (var i = 0; i < Max + 1; i++)
            Create(session, "s" + i, "t" + i);

        var visible = Update(session, "s1", "new");
        Assert.False(visible.IsError);
        Assert.True(visible.Value.Rendered);

        var aged = Update(session, "s0", "new");
        Assert.False(aged.IsError, aged.IsError ? aged.Error.Message : null);
        Assert.False(aged.Value.Rendered);
        Assert.Equal(2, session.Turns[0].A2uiSurface!.Revision);

        var items = MetaChatItems.Build(session.Turns, []);
        Assert.Null(items[0].A2uiSurface);
        Assert.Equal("s1", items[1].A2uiSurface!.SurfaceId);
        Assert.Equal(2, items[1].A2uiSurface!.Revision);
        Assert.Equal(Max, items.Count(i => i.A2uiSurface is not null));
    }

    [Fact]
    public void Deleting_a_visible_surface_lets_the_next_older_one_render_and_stubs_do_not_count()
    {
        var session = new StubSession();
        for (var i = 0; i < Max + 1; i++)
            Create(session, "s" + i, "t" + i);
        session.NoteA2uiError("bad", null, "stub", new DysonA2uiError(DysonA2uiProtocol.ValidationFailed, "bad", "/messages/0", "x"));

        Assert.Null(MetaChatItems.Build(session.Turns, [])[0].A2uiSurface);

        var deleted = session.TryApplyA2ui(
            Parse(Env("deleteSurface", new JsonObject { ["surfaceId"] = "s5" })), null, null);
        Assert.False(deleted.IsError);
        Assert.False(deleted.Value.Rendered);

        var items = MetaChatItems.Build(session.Turns, []);
        Assert.Equal("s0", items[0].A2uiSurface!.SurfaceId);
        Assert.Equal(Max, items.Count(i => i.A2uiSurface is { Components.Count: > 0 }));
    }

    [Fact]
    public void Reloaded_turns_give_the_same_window()
    {
        var session = new StubSession();
        for (var i = 0; i < Max + 3; i++)
            Create(session, "s" + i, "t" + i);
        Update(session, "s0", "x");

        var reloaded = session.Turns.Select(t => new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = t.AssistantText,
            A2uiSurface = DysonA2uiSurfaceSerializer.Deserialize(DysonA2uiSurfaceSerializer.Serialize(t.A2uiSurface)),
        }).ToList();

        Func<IReadOnlyList<DysonAgentTurn>, string[]> ids = turns =>
            [.. MetaChatItems.Build(turns, []).Where(i => i.A2uiSurface is not null).Select(i => i.A2uiSurface!.SurfaceId)];
        Assert.Equal(ids(session.Turns), ids(reloaded));
        Assert.Equal(Max, ids(reloaded).Length);
        Assert.Equal("s3", ids(reloaded)[0]);
    }

    [Fact]
    public void Aged_out_question_bound_surface_leaves_the_standalone_question_answerable()
    {
        var session = new StubSession();
        var question = new DysonUserQuestion(Guid.NewGuid(), "Pick", ["A", "B"], false, true, null);
        session.AppendDisplayInfoTurn("ask", userQuestion: question);
        Assert.False(session.TryApplyA2ui(Parse(Create("form", "pick")), question.Id, null).IsError);
        for (var i = 0; i < Max; i++)
            Create(session, "s" + i, "t" + i);

        var item = MetaChatItems.Build(session.Turns, [])[0];
        Assert.Null(item.A2uiSurface);
        Assert.Equal("ask", item.Text);
        Assert.Equal(question.Id, item.UserQuestion!.Id);

        var recorded = session.TryRecordUserQuestionAnswer(question.Id, ["A"], null);
        Assert.False(recorded.IsError, recorded.IsError ? recorded.Error : null);
    }

    [Fact]
    public void Aged_out_layout_does_not_block_a_new_QuestionSlot_embedding()
    {
        var session = new StubSession();
        var question = new DysonUserQuestion(Guid.NewGuid(), "Pick", ["A", "B"], false, true, null);
        session.AppendDisplayInfoTurn("ask", userQuestion: question);
        Assert.False(session.TryApplyA2ui(Parse(Slot("old", question.Id)), null, null).IsError);
        // Fill the window so "old" ages out.
        for (var i = 0; i < Max; i++)
            Create(session, "s" + i, "t" + i);

        var again = session.TryApplyA2ui(Parse(Slot("new", question.Id)), null, null);
        Assert.False(again.IsError, again.IsError ? again.Error.Message : null);

        var items = MetaChatItems.Build(session.Turns, []);
        Assert.Same(question, items[^1].EmbeddedQuestions[question.Id]);
    }

    [Fact]
    public void Sessions_are_independent()
    {
        var a = new StubSession();
        var b = new StubSession();
        for (var i = 0; i < Max + 1; i++)
            Create(a, "s" + i, "t" + i);
        Create(b, "s0", "t0");

        Assert.Equal(Max, MetaChatItems.Build(a.Turns, []).Count(i => i.A2uiSurface is not null));
        Assert.Single(MetaChatItems.Build(b.Turns, []), i => i.A2uiSurface is not null);
    }

    private static void Create(StubSession session, string surfaceId, string message)
    {
        var applied = session.TryApplyA2ui(Parse(Create(surfaceId, "x")), null, message);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
    }

    private static Result<DysonA2uiApplied, DysonA2uiError> Update(StubSession session, string surfaceId, string text) =>
        session.TryApplyA2ui(
            Parse(Env("updateComponents", new JsonObject { ["surfaceId"] = surfaceId, ["components"] = new JsonArray(Text("root", text)) })),
            null,
            null);

    private static IReadOnlyList<DysonA2uiMessage> Parse(params JsonObject[] envelopes)
    {
        var parsed = DysonA2uiValidator.Parse(new JsonArray(envelopes).ToJsonString());
        Assert.False(parsed.IsError, parsed.IsError ? parsed.Error.ToWireJson() : null);
        return parsed.Value;
    }

    private static JsonObject Env(string kind, JsonObject body) =>
        new() { ["version"] = "1.0", [kind] = body };

    private static JsonObject Create(string surfaceId, string text) =>
        Env("createSurface", new JsonObject { ["surfaceId"] = surfaceId, ["components"] = new JsonArray(Text("root", text)) });

    private static JsonObject Text(string id, string text) =>
        new() { ["id"] = id, ["component"] = "Text", ["text"] = text };

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession() : DysonAgentSession(
        DysonAgentModes.MetaAgent,
        new DysonAgentSessionConfig(),
        new StubProvider())
    {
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

        public override Task<VoidResult<string>> LoadFunctionalContextAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptAsync(
            string prompt,
            IReadOnlyList<string> filePaths,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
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

        public override Task<Result<DysonAgentSessionEvent, string>> WaitForNotifyAsync(
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static JsonObject Slot(string surfaceId, Guid questionId) =>
        Env("createSurface", new JsonObject
        {
            ["surfaceId"] = surfaceId,
            ["components"] = new JsonArray(
                new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray("q") },
                new JsonObject
                {
                    ["id"] = "q",
                    ["component"] = "QuestionSlot",
                    ["@catalogId"] = DysonCatalog,
                    ["questionId"] = questionId.ToString("D"),
                }),
        });
}
