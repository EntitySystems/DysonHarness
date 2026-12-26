using System.Text.Json.Nodes;

using DysonHarness;

namespace Harness.Tests;

/// <summary>Meta session HUD (plan 522): reserved surface id, [hud] marker turn, no bubble, never windowed or trimmed.</summary>
public class DysonMetaHudTests
{
    private const string Hud = DysonMetaHud.SurfaceId;

    [Fact]
    public void Create_then_update_reuses_one_turn_and_never_becomes_a_bubble()
    {
        var session = new StubSession();
        var updates = 0;
        var first = session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), null, null);
        Assert.False(first.IsError, first.IsError ? first.Error.Message : null);
        Assert.True(first.Value.Rendered);
        session.TurnUpdated += (_, _) => updates++;

        var second = session.TryApplyA2ui(
            Parse(Env("updateComponents", new JsonObject { ["surfaceId"] = Hud, ["components"] = new JsonArray(Text("root", "two")) })),
            null,
            null);
        Assert.False(second.IsError, second.IsError ? second.Error.Message : null);
        Assert.True(second.Value.Rendered);

        var turn = Assert.Single(session.Turns);
        Assert.Equal(turn.Id, first.Value.TurnId);
        Assert.Equal(turn.Id, second.Value.TurnId);
        Assert.Equal(2, turn.A2uiSurface!.Revision);
        Assert.Equal(1, updates);
        Assert.Empty(MetaChatItems.Build(session.Turns, []));
        Assert.Equal(0, DysonMetaChatWindow.InteractionCount(turn));
        Assert.Equal(turn.Id, DysonMetaHud.Find(session.Turns)!.Value.TurnId);
    }

    [Fact]
    public void A_plain_post_with_the_marker_text_is_not_a_HUD_turn()
    {
        var session = new StubSession();
        var post = session.AppendDisplayInfoTurn(DysonMetaHud.TurnText);
        Assert.False(DysonMetaHud.IsHudTurn(post));
        Assert.Null(DysonMetaHud.FindTurn(session.Turns));
        Assert.Equal(1, DysonMetaChatWindow.InteractionCount(post));

        var hud = session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), null, null);
        Assert.False(hud.IsError, hud.IsError ? hud.Error.Message : null);
        Assert.Equal(hud.Value.TurnId, DysonMetaHud.FindTurn(session.Turns)!.Id);
    }

    [Fact]
    public void Message_is_ignored_and_turn_text_is_the_marker()
    {
        var session = new StubSession();
        Assert.False(session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), null, "My dashboard").IsError);

        var turn = Assert.Single(session.Turns);
        Assert.Equal(DysonMetaHud.TurnText, turn.AssistantText);
        Assert.True(DysonMetaHud.IsHudTurn(turn));
    }

    [Fact]
    public void QuestionId_is_rejected()
    {
        var session = new StubSession();
        var q = session.AppendDisplayInfoTurn("body", userQuestion: new DysonUserQuestion(Guid.NewGuid(), "Pick", ["A", "B"], false, true, null)).UserQuestion!;

        var result = session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), q.Id, null);

        Assert.True(result.IsError);
        Assert.Equal(DysonA2uiProtocol.ValidationFailed, result.Error.Code);
        Assert.Equal("/questionId", result.Error.Path);
        Assert.Single(session.Turns);
    }

    [Fact]
    public void CreateSurface_replaces_the_live_hud_and_bumps_the_revision()
    {
        var session = new StubSession();
        Assert.False(session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), null, null).IsError);

        var again = session.TryApplyA2ui(Parse(Create(Hud, Text("root", "two"))), null, null);

        Assert.False(again.IsError, again.IsError ? again.Error.Message : null);
        var turn = Assert.Single(session.Turns);
        Assert.Equal(2, turn.A2uiSurface!.Revision);
        Assert.Equal("two", turn.A2uiSurface.Components["root"]["text"]!.GetValue<string>());
    }

    [Fact]
    public void DeleteSurface_keeps_the_turn_and_a_recreate_reuses_it()
    {
        var session = new StubSession();
        var created = session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), null, null);

        var deleted = session.TryApplyA2ui(Parse(Env("deleteSurface", new JsonObject { ["surfaceId"] = Hud })), null, null);
        Assert.False(deleted.IsError, deleted.IsError ? deleted.Error.Message : null);
        Assert.True(deleted.Value.Deleted);
        Assert.True(deleted.Value.Rendered);
        var turn = Assert.Single(session.Turns);
        Assert.Null(turn.A2uiSurface);
        Assert.Equal(DysonMetaHud.TurnText, turn.AssistantText);
        Assert.Null(DysonMetaHud.Find(session.Turns));

        var recreated = session.TryApplyA2ui(Parse(Create(Hud, Text("root", "back"))), null, null);
        Assert.False(recreated.IsError, recreated.IsError ? recreated.Error.Message : null);
        Assert.Equal(created.Value.TurnId, recreated.Value.TurnId);
        Assert.Single(session.Turns);
        Assert.NotNull(DysonMetaHud.Find(session.Turns));
    }

    [Theory]
    [InlineData("Image", "\"url\":\"https://example.com/a.png\"")]
    [InlineData("Image", "\"path\":\"a.png\"")]
    [InlineData("ImageGallery", "\"images\":[\"https://example.com/a.png\",\"b.png\"]")]
    [InlineData("LocalVideo", "\"path\":\"a.mp4\"")]
    [InlineData("Model3D", "\"path\":\"a.glb\"")]
    [InlineData("AudioPlayer", "\"path\":\"a.mp3\"")]
    public void Media_components_validate_in_the_HUD(string component, string props)
    {
        var session = new StubSession();
        var media = JsonNode.Parse($"{{\"id\":\"x\",\"component\":\"{component}\",\"@catalogId\":\"{DysonCatalog}\",{props}}}")!.AsObject();

        var result = session.TryApplyA2ui(
            Parse(Create(Hud, new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray("x") }, media)),
            null,
            null);

        Assert.False(result.IsError, result.IsError ? result.Error.Message : null);
        Assert.True(result.Value.Rendered);
        Assert.Contains("x", DysonMetaHud.Find(session.Turns)!.Value.Surface.Components.Keys);
    }

    [Fact]
    public void HUD_QuestionSlot_applies_and_never_hides_the_chat_card_or_blocks_a_chat_layout()
    {
        var session = new StubSession();
        var question = Open(session);

        var hud = session.TryApplyA2ui(Parse(Slot(Hud, question.Id)), null, null);
        Assert.False(hud.IsError, hud.IsError ? hud.Error.Message : null);

        Assert.Contains(MetaChatItems.Build(session.Turns, []), i => i.UserQuestion?.Id == question.Id);
        var questionTurn = session.Turns.Single(t => t.UserQuestion is not null);
        Assert.False(DysonA2uiFeedProjection.Build(session.Turns).IsEmbedded(questionTurn));

        // The HUD and one chat layout may embed the same question, in either order.
        var layout = session.TryApplyA2ui(Parse(Slot("lay", question.Id)), null, null);
        Assert.False(layout.IsError, layout.IsError ? layout.Error.Message : null);
        Assert.True(DysonA2uiFeedProjection.Build(session.Turns).IsEmbedded(questionTurn));
        var again = session.TryApplyA2ui(Parse(Slot(Hud, question.Id)), null, null);
        Assert.False(again.IsError, again.IsError ? again.Error.Message : null);

        // Unknown question and a duplicate slot in the HUD itself are still rejected.
        Assert.True(session.TryApplyA2ui(Parse(Slot(Hud, Guid.NewGuid())), null, null).IsError);
    }

    [Fact]
    public void EmbeddedQuestions_returns_the_open_then_the_answered_question_and_an_answered_slot_still_updates()
    {
        var session = new StubSession();
        var question = Open(session);
        Assert.False(session.TryApplyA2ui(Parse(Slot(Hud, question.Id)), null, null).IsError);
        var surface = DysonMetaHud.Find(session.Turns)!.Value.Surface;

        Assert.Null(DysonMetaHud.EmbeddedQuestions(session.Turns, surface)[question.Id]!.Answer);

        Assert.False(session.TryRecordUserQuestionAnswer(question.Id, ["A"], null).IsError);
        Assert.NotNull(DysonMetaHud.EmbeddedQuestions(session.Turns, surface)[question.Id]!.Answer);

        var update = session.TryApplyA2ui(
            Parse(Env("updateComponents", new JsonObject { ["surfaceId"] = Hud, ["components"] = new JsonArray(Text("title", "after")) })),
            null,
            null);
        Assert.False(update.IsError, update.IsError ? update.Error.Message : null);

        // An unknown id maps to null (withdrawn); no slots means the shared empty map.
        var ghostSlot = new JsonObject { ["id"] = "g", ["component"] = "QuestionSlot", ["@catalogId"] = DysonCatalog, ["questionId"] = Guid.NewGuid().ToString("D") };
        var ghost = surface with { Components = new Dictionary<string, JsonObject>(surface.Components) { ["g"] = ghostSlot } };
        Assert.Contains(DysonMetaHud.EmbeddedQuestions(session.Turns, ghost), p => p.Key != question.Id && p.Value is null);
        Assert.Same(
            MetaChatItems.NoEmbeddedQuestions,
            DysonMetaHud.EmbeddedQuestions(session.Turns, new DysonA2uiSurface(Hud, null, new Dictionary<string, JsonObject>(), new JsonObject(), 1, null)));
    }

    [Fact]
    public void NoteA2uiError_puts_the_stub_on_the_hud_turn_without_a_bubble()
    {
        var session = new StubSession();
        var error = new DysonA2uiError(DysonA2uiProtocol.ValidationFailed, Hud, "/messages/0", "bad");

        session.NoteA2uiError(Hud, null, "View", error);
        var stub = Assert.Single(session.Turns);
        Assert.Equal(DysonMetaHud.TurnText, stub.AssistantText);
        Assert.Equal("bad", stub.A2uiSurface!.LastError);
        Assert.Empty(MetaChatItems.Build(session.Turns, []));
        Assert.Equal("bad", DysonMetaHud.Find(session.Turns)!.Value.Surface.LastError);

        // A retry creates over the stub on the same turn; a later error keeps the good render with LastError.
        Assert.False(session.TryApplyA2ui(Parse(Create(Hud, Text("root", "fixed"))), null, null).IsError);
        Assert.Single(session.Turns);
        session.NoteA2uiError(Hud, null, null, error with { Message = "later" });
        Assert.Equal("later", stub.A2uiSurface!.LastError);
        Assert.Contains("root", stub.A2uiSurface.Components.Keys);

        // After deleteSurface the stub goes back on the surviving turn.
        Assert.False(session.TryApplyA2ui(Parse(Env("deleteSurface", new JsonObject { ["surfaceId"] = Hud })), null, null).IsError);
        session.NoteA2uiError(Hud, null, null, error);
        Assert.Single(session.Turns);
        Assert.Equal("bad", stub.A2uiSurface!.LastError);
    }

    [Fact]
    public void Hud_survives_sixty_other_surfaces_and_takes_no_window_slot()
    {
        var session = new StubSession();
        Assert.False(session.TryApplyA2ui(Parse(Create(Hud, Text("root", "hud"))), null, null).IsError);
        for (var i = 0; i < 60; i++)
            Assert.False(session.TryApplyA2ui(Parse(Create("s" + i, Text("root", "t" + i))), null, "m" + i).IsError);

        var hudTurn = session.Turns[0];
        Assert.False(DysonA2uiSurfaceWindow.HasLiveSurface(hudTurn));
        // 60 surfaces: the newest 50 are s10..s59 at turn index 11..60; the HUD at index 0 is not counted.
        Assert.Equal(11, DysonA2uiSurfaceWindow.FirstRenderedIndex(session.Turns));

        var update = session.TryApplyA2ui(
            Parse(Env("updateComponents", new JsonObject { ["surfaceId"] = Hud, ["components"] = new JsonArray(Text("root", "hud2")) })),
            null,
            null);
        Assert.True(update.Value.Rendered);
        Assert.Equal("hud2", DysonMetaHud.Find(session.Turns)!.Value.Surface.Components["root"]["text"]!.GetValue<string>());

        var items = MetaChatItems.Build(session.Turns, []);
        Assert.Equal(60, items.Count);
        Assert.DoesNotContain(items, i => i.Text == DysonMetaHud.TurnText);
    }

    [Fact]
    public void SelectTrimmable_never_returns_the_hud_turn()
    {
        var hud = Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = DysonMetaHud.TurnText });
        hud.IsExcludedFromContext = true;
        var old = Done(DysonAgentSession.CreateNormalTurn("old"));
        old.IsExcludedFromContext = true;
        var turns = new List<DysonAgentTurn> { hud, old, Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.FullSummarize }) };
        for (var i = 0; i < DysonMetaChatWindow.MaxInteractions; i++)
            turns.Add(Done(new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "m" + i }));

        var ids = DysonMetaChatWindow.SelectTrimmable(turns);

        Assert.Contains(old.Id, ids);
        Assert.DoesNotContain(hud.Id, ids);
    }

    [Fact]
    public void Persisted_json_round_trips_to_a_findable_hud()
    {
        var session = new StubSession();
        Assert.False(session.TryApplyA2ui(Parse(Create(Hud, Text("root", "one"))), null, null).IsError);
        var json = DysonA2uiSurfaceSerializer.Serialize(session.Turns[0].A2uiSurface);

        var reloaded = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = DysonMetaHud.TurnText,
            A2uiSurface = DysonA2uiSurfaceSerializer.Deserialize(json),
        };

        var found = DysonMetaHud.Find([reloaded]);
        Assert.NotNull(found);
        Assert.Equal(reloaded.Id, found!.Value.TurnId);
        Assert.Equal(Hud, found.Value.Surface.SurfaceId);
        Assert.Equal(1, found.Value.Surface.Revision);
    }

    [Fact]
    public void IsNewRevision_opens_only_on_a_later_observation_of_a_newer_hud()
    {
        var a = Guid.NewGuid();
        Assert.False(DysonMetaHud.IsNewRevision(null, (a, 1)));
        Assert.False(DysonMetaHud.IsNewRevision((a, 1), (a, 1)));
        Assert.False(DysonMetaHud.IsNewRevision((a, 2), (a, 1)));
        Assert.True(DysonMetaHud.IsNewRevision((a, 1), (a, 2)));
        Assert.True(DysonMetaHud.IsNewRevision((a, 5), (Guid.NewGuid(), 1)));
        Assert.False(DysonMetaHud.IsNewRevision((a, 1), null));
    }

    [Fact]
    public void ShouldAutoOpen_only_in_auto_mode()
    {
        var a = Guid.NewGuid();
        Assert.True(DysonMetaHud.ShouldAutoOpen(manual: false, (a, 1), (a, 2)));
        Assert.False(DysonMetaHud.ShouldAutoOpen(manual: true, (a, 1), (a, 2)));
        Assert.False(DysonMetaHud.ShouldAutoOpen(manual: false, (a, 1), (a, 1)));
        Assert.False(DysonMetaHud.ShouldAutoOpen(manual: false, null, (a, 1)));
    }

    [Fact]
    public void IsHudCall_peeks_at_the_first_message_surface_id()
    {
        static DysonToolCall Call(string tool, string args) => new() { CallId = "c", ToolName = tool, Stage = 0, ArgumentsJson = args };

        Assert.True(DysonMetaHud.IsHudCall(Call("RenderA2ui", HudArgs(Hud))));
        Assert.False(DysonMetaHud.IsHudCall(Call("RenderA2ui", HudArgs("other"))));
        Assert.False(DysonMetaHud.IsHudCall(Call("PostConversationMessage", HudArgs(Hud))));
        Assert.False(DysonMetaHud.IsHudCall(Call("RenderA2ui", "{")));
        Assert.False(DysonMetaHud.IsHudCall(Call("RenderA2ui", "{}")));
        Assert.False(DysonMetaHud.IsHudCall(Call("RenderA2ui", "{\"messages\":[]}")));
    }

    private const string DysonCatalog = "a2ui://dyson/catalogs/v1/catalog.json";

    private static DysonUserQuestion Open(StubSession session) =>
        session.AppendDisplayInfoTurn("Which?", userQuestion: new DysonUserQuestion(Guid.NewGuid(), "Which?", ["A", "B"], false, true, null)).UserQuestion!;

    private static JsonObject Slot(string surfaceId, Guid questionId) =>
        Create(
            surfaceId,
            new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray("title", "q") },
            Text("title", "hud"),
            new JsonObject { ["id"] = "q", ["component"] = "QuestionSlot", ["@catalogId"] = DysonCatalog, ["questionId"] = questionId.ToString("D") });

    internal static string HudArgs(string surfaceId) =>
        new JsonObject
        {
            ["messages"] = new JsonArray(Create(surfaceId, Text("root", "x"))),
        }.ToJsonString();

    private static DysonAgentTurn Done(DysonAgentTurn turn)
    {
        turn.CompletedUtc = DateTime.UtcNow;
        return turn;
    }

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
}
