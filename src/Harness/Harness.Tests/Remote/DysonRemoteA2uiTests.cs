using System.Text.Json;
using System.Text.Json.Nodes;
using DysonHarness;
using ImageMagick;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Harness.Tests;

/// <summary>A2UI on the phone: C34 surface projection, C35 SubmitA2uiAction, C36 GetPipelineCard, C37 @media decoration, fixture drift.</summary>
public class DysonRemoteA2uiTests
{
    private const string DysonCatalog = "a2ui://dyson/catalogs/v1/catalog.json";
    private static readonly Guid Device = Guid.NewGuid();

    // ---- helpers ----------------------------------------------------------------------------

    private static JsonObject Comp(string id, string component, Action<JsonObject>? props = null)
    {
        var o = new JsonObject { ["id"] = id, ["component"] = component };
        props?.Invoke(o);
        return o;
    }

    private static DysonA2uiSurface Surface(string id, params JsonObject[] components) =>
        new(id, null, components.ToDictionary(c => c["id"]!.GetValue<string>(), c => c), new JsonObject(), 1, null);

    private static DysonA2uiSurface TextSurface(string id = "s") => Surface(id, Comp("root", "Text", o => o["text"] = "hi"));

    private static DysonAgentTurn DisplayTurn(string text, DysonA2uiSurface? surface = null, DysonUserQuestion? question = null) => new()
    {
        Kind = DysonAgentTurnKind.DisplayInfo,
        AssistantText = text,
        StartedUtc = DateTime.UtcNow,
        CompletedUtc = DateTime.UtcNow,
        A2uiSurface = surface,
        UserQuestion = question,
    };

    private static TurnDto Dto(IReadOnlyList<DysonAgentTurn> turns, int index, bool metaRoot = true) =>
        DysonRemoteSessionFacade.ToTurnDto(turns[index], null, metaRoot, DysonA2uiFeedProjection.Build(turns));

    private static DysonUserQuestion NewQuestion(bool multi = false) => new(Guid.NewGuid(), "Which?", ["A", "B"], multi, true, null);

    private static DysonA2uiSurface SlotLayout(params Guid[] ids)
    {
        var comps = new List<JsonObject>
        {
            Comp("root", "Column", o => o["children"] = new JsonArray(ids.Select((_, i) => (JsonNode)("q" + i)).ToArray())),
        };
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            comps.Add(Comp("q" + i, "QuestionSlot", o =>
            {
                o["@catalogId"] = DysonCatalog;
                o["questionId"] = id.ToString("D");
            }));
        }

        return Surface("lay", [.. comps]);
    }

    // ---- C34 projection ---------------------------------------------------------------------

    [Fact]
    public void Surface_is_projected_wins_over_actions_and_a_stub_or_voice_turn_has_none()
    {
        var withBoth = DisplayTurn("one", TextSurface());
        withBoth.RestoreConversationActions([new DysonConversationAction("Plan", "open_plan:1")]);
        var actionsOnly = DisplayTurn("two");
        actionsOnly.RestoreConversationActions([new DysonConversationAction("Plan", "open_plan:1")]);
        var stub = DisplayTurn("three", new DysonA2uiSurface("bad", null, new Dictionary<string, JsonObject>(), new JsonObject(), 0, "boom"));
        var voice = DisplayTurn(DysonVoiceMode.InputPrefix + "hello", TextSurface("v"));
        IReadOnlyList<DysonAgentTurn> turns = [withBoth, actionsOnly, stub, voice];

        var first = Dto(turns, 0);
        Assert.Equal("s", first.A2ui!["surfaceId"]!.GetValue<string>());
        Assert.Null(first.Actions);
        Assert.NotNull(Dto(turns, 1).Actions);
        Assert.Null(Dto(turns, 1).A2ui);
        Assert.Null(Dto(turns, 2).A2ui);
        Assert.Null(Dto(turns, 3).A2ui);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(withBoth, null, metaRoot: false, DysonA2uiFeedProjection.Build(turns)).A2ui);
    }

    [Fact]
    public void Only_the_newest_fifty_surfaces_render()
    {
        var turns = Enumerable.Range(0, DysonA2uiProtocol.MaxRenderedSurfaces + 1)
            .Select(i => DisplayTurn("t" + i, TextSurface("s" + i)))
            .ToList();

        Assert.Null(Dto(turns, 0).A2ui);
        Assert.NotNull(Dto(turns, 1).A2ui);
        Assert.NotNull(Dto(turns, turns.Count - 1).A2ui);
    }

    [Fact]
    public void Embedded_question_hides_its_card_and_is_listed_open_or_withdrawn_on_the_layout()
    {
        var open = NewQuestion();
        var gone = NewQuestion();
        var openTurn = DisplayTurn("Which?", question: open);
        var goneTurn = DisplayTurn("Withdrawn", question: gone);
        var layout = DisplayTurn("Layout", SlotLayout(open.Id, gone.Id));
        IReadOnlyList<DysonAgentTurn> turns = [openTurn, goneTurn, layout];

        var card = Dto(turns, 0);
        Assert.Null(card.Question);
        Assert.True(card.QuestionEmbedded);

        goneTurn.UserQuestion = null; // withdrawn: the card is gone, the slot stays
        var embedded = Dto(turns, 2).A2ui!["embeddedQuestions"]!.AsArray();
        Assert.Equal(2, embedded.Count);
        Assert.Equal(open.Id.ToString("D"), embedded[0]!["id"]!.GetValue<string>());
        Assert.Equal("Which?", embedded[0]!["question"]!.GetValue<string>());
        Assert.Equal(["A", "B"], embedded[0]!["choices"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Null(embedded[0]!["answer"]);
        Assert.Equal(gone.Id.ToString("D"), embedded[1]!["id"]!.GetValue<string>());
        Assert.True(embedded[1]!["withdrawn"]!.GetValue<bool>());
        Assert.Null(Dto(turns, 2).QuestionEmbedded);
    }

    [Fact]
    public void Question_card_stays_when_no_slot_embeds_it_and_a_bound_surface_keeps_questionId()
    {
        var q = NewQuestion();
        var turn = DisplayTurn("Which?", new DysonA2uiSurface("form", q.Id, TextSurface().Components, new JsonObject(), 2, null), q);

        var dto = Dto([turn], 0);

        Assert.NotNull(dto.Question);
        Assert.Null(dto.QuestionEmbedded);
        Assert.Equal(q.Id.ToString("D"), dto.A2ui!["questionId"]!.GetValue<string>());
        Assert.Null(dto.A2ui["embeddedQuestions"]);
    }

    // ---- C34c question cards ----------------------------------------------------------------

    private static string Canon(JsonNode? n) => JsonNode.Parse(n!.ToJsonString())!.ToJsonString();

    private static JsonObject DerivedCard(DysonUserQuestion q) =>
        (JsonObject)JsonNode.Parse(DysonA2uiSurfaceSerializer.Serialize(DysonA2uiQuestionCard.Build(q).Value)!)!;

    private static DysonAgentTurn ActionsTurn(DysonUserQuestion? q, DysonA2uiSurface? surface = null)
    {
        var turn = DisplayTurn("Which?", surface, q);
        turn.RestoreConversationActions([new DysonConversationAction("Plan", "open_plan:1")]);
        return turn;
    }

    [Fact]
    public void A_plain_question_turn_gets_the_derived_card_and_keeps_question_and_actions()
    {
        var q = NewQuestion();

        var dto = Dto([ActionsTurn(q)], 0);

        Assert.Equal("dyson_question_" + q.Id.ToString("N"), dto.A2ui!["surfaceId"]!.GetValue<string>());
        Assert.Equal(q.Id.ToString("D"), dto.A2ui["questionId"]!.GetValue<string>());
        Assert.Equal(Canon(DerivedCard(q)), Canon(dto.A2ui));
        Assert.Equal(q.Id, dto.Question!.Id);
        Assert.Single(dto.Actions!);
        Assert.Null(dto.QuestionEmbedded);
    }

    [Fact]
    public void A_bound_form_is_the_card_and_suppresses_actions_but_a_stub_or_aged_out_form_falls_back_to_the_derived_card()
    {
        var q = NewQuestion();
        var bound = new DysonA2uiSurface("form", q.Id, TextSurface().Components, new JsonObject(), 2, null);
        var form = Dto([ActionsTurn(q, bound)], 0);
        Assert.Equal("form", form.A2ui!["surfaceId"]!.GetValue<string>());
        Assert.Null(form.Actions);
        Assert.NotNull(form.Question);

        var stub = Dto([ActionsTurn(q, new DysonA2uiSurface("form", q.Id, new Dictionary<string, JsonObject>(), new JsonObject(), 0, "boom"))], 0);
        Assert.Equal("dyson_question_" + q.Id.ToString("N"), stub.A2ui!["surfaceId"]!.GetValue<string>());
        Assert.Equal("boom", stub.A2ui["lastError"]!.GetValue<string>());
        Assert.Single(stub.Actions!);

        var turns = new List<DysonAgentTurn> { ActionsTurn(q, bound) };
        turns.AddRange(Enumerable.Range(0, DysonA2uiProtocol.MaxRenderedSurfaces).Select(i => DisplayTurn("t" + i, TextSurface("s" + i))));
        var aged = Dto(turns, 0);
        Assert.Equal("dyson_question_" + q.Id.ToString("N"), aged.A2ui!["surfaceId"]!.GetValue<string>());
        Assert.Single(aged.Actions!);
    }

    [Fact]
    public void An_embedded_question_has_no_a2ui_and_its_slot_entry_carries_the_card()
    {
        var open = NewQuestion();
        var openTurn = DisplayTurn("Which?", question: open);
        var layout = DisplayTurn("Layout", SlotLayout(open.Id));
        IReadOnlyList<DysonAgentTurn> turns = [openTurn, layout];

        var card = Dto(turns, 0);
        Assert.Null(card.A2ui);
        Assert.True(card.QuestionEmbedded);
        Assert.Null(card.Question);

        var entry = Dto(turns, 1).A2ui!["embeddedQuestions"]![0]!;
        Assert.Equal(Canon(DerivedCard(open)), Canon(entry["card"]));
    }

    [Fact]
    public void A_withdrawn_or_voice_question_turn_has_no_a2ui()
    {
        var q = NewQuestion();
        var withdrawn = DisplayTurn("Which?\n(withdrawn)");
        var voice = DisplayTurn(DysonVoiceMode.InputPrefix + "hello", question: q);

        Assert.Null(Dto([withdrawn], 0).A2ui);
        Assert.Null(Dto([voice], 0).A2ui);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(ActionsTurn(q), null, metaRoot: false, DysonA2uiFeedProjection.Build([ActionsTurn(q)])).A2ui);
    }

    [Fact]
    public void An_answered_card_has_no_submit_and_a_new_deterministic_revision_that_changes_with_the_question()
    {
        var q = NewQuestion();
        var answered = q with { Answer = new DysonUserQuestionAnswer(["A"], null, DateTime.UtcNow) };

        var open = DysonA2uiQuestionCard.Build(q).Value;
        var done = Dto([DisplayTurn("Which?", question: answered)], 0).A2ui!;

        Assert.Equal(open.Revision, DysonA2uiQuestionCard.Build(q).Value.Revision);
        Assert.True(open.Revision >= 1);
        Assert.NotEqual(open.Revision, done["revision"]!.GetValue<int>());
        Assert.DoesNotContain(done["components"]!.AsArray(), c => c!["id"]!.GetValue<string>() == "submit");
        Assert.Equal(["A"], done["dataModel"]!["selected"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.NotEqual(open.Revision, DysonA2uiQuestionCard.Build(q with { Question = "Other?" }).Value.Revision);
    }

    [Fact]
    public async Task SubmitA2uiAction_answers_a_derived_card_once_and_the_answer_shows_everywhere()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var q = NewQuestion();
        f.Root.AppendDisplayInfoTurn("body", userQuestion: q);
        var surfaceId = DysonA2uiQuestionCard.SurfaceIdFor(q.Id);
        var model = new JsonObject { ["selected"] = new JsonArray("B"), ["custom"] = "" };

        var ok = await f.Facade.SubmitA2uiActionAsync(f.RootId, Guid.NewGuid(), surfaceId, "submit", model);

        Assert.True(ok.IsSuccess, ok.IsError ? ok.Error : null);
        Assert.Equal(["B"], f.Root.FindUserQuestion(q.Id)!.Answer!.SelectedChoices);
        var again = await f.Facade.SubmitA2uiActionAsync(f.RootId, Guid.NewGuid(), surfaceId, "submit", model);
        Assert.Equal(DysonRemoteSessionFacade.AlreadyAnsweredError, again.Error);
        Assert.DoesNotContain(f.Root.ListUserQuestions(includeAnswered: false), i => i.Id == q.Id);
        Assert.Contains(f.Root.ListUserQuestions(includeAnswered: true), i => i.Id == q.Id);

        var turns = f.Root.Turns.ToList();
        var dto = Dto(turns, turns.Count - 1);
        Assert.NotNull(dto.Question!.Answer);
        Assert.DoesNotContain(dto.A2ui!["components"]!.AsArray(), c => c!["id"]!.GetValue<string>() == "submit");
    }

    [Fact]
    public async Task A_Questions_path_answer_on_a_bound_form_locks_the_bound_surface_through_question_answer()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var q = NewQuestion(multi: true);
        f.Root.AppendDisplayInfoTurn("body", userQuestion: q);
        Assert.False(f.Root.TryApplyA2ui(Parse(FormSurface("deploy_form")), q.Id, null).IsError);

        var answered = await f.Facade.AnswerQuestionAsync(f.RootId, q.Id, ["A"], null);

        Assert.True(answered.IsSuccess, answered.IsError ? answered.Error : null);
        var turns = f.Root.Turns.ToList();
        var dto = Dto(turns, turns.FindIndex(t => t.UserQuestion?.Id == q.Id));
        Assert.Equal("deploy_form", dto.A2ui!["surfaceId"]!.GetValue<string>());
        Assert.NotNull(dto.Question!.Answer);
    }

    [Fact]
    public void Question_card_fixtures_match_engine_output()
    {
        var q = new DysonUserQuestion(Guid.Parse("b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e"), "Which region?", ["eu-west", "us-east"], false, true, null);
        var at = new DateTime(2026, 12, 10, 9, 40, 0, DateTimeKind.Utc);
        foreach (var (file, question) in new[]
                 {
                     ("hub-event-turn-upserted-question-card.json", q),
                     ("hub-event-turn-upserted-question-card-answered.json", q with { Answer = new DysonUserQuestionAnswer(["eu-west"], null, at.AddMinutes(1)) }),
                 })
        {
            var turn = new DysonAgentTurn
            {
                Id = Guid.Parse("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d"),
                Kind = DysonAgentTurnKind.DisplayInfo,
                AssistantText = "Which region should the deploy go to?",
                StartedUtc = at,
                CompletedUtc = at,
                UserQuestion = question,
            };
            turn.RestoreConversationActions([new DysonConversationAction("Open plan", "open_plan:464")]);
            var actual = JsonSerializer.SerializeToNode(Dto([turn], 0), DysonRemoteToolCallsTests.HubJson)!;
            var fixture = DysonRemoteToolCallsTests.Parse(file).AsArray()[1]!;

            Assert.True(Canon(fixture) == Canon(actual), file + " drifted from the engine: " + Canon(actual));
        }

        var embedded = DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-a2ui-question.json").AsArray()[1]!;
        var entry = embedded["a2ui"]!["embeddedQuestions"]![0]!;
        var embeddedQuestion = new DysonUserQuestion(Guid.Parse((string)entry["id"]!), (string)entry["question"]!, ["staging", "production"], false, true, null);
        Assert.Equal(Canon(DerivedCard(embeddedQuestion)), Canon(entry["card"]));
    }

    // ---- C34 push ---------------------------------------------------------------------------

    [Fact]
    public async Task Adding_a_layout_re_pushes_the_question_turn_it_embeds()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var question = NewQuestion();
        var card = f.Root.AppendDisplayInfoTurn("Which?", userQuestion: question);
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeSessionAsync(f.RootId, rec.OnTurn, rec.OnStatus)).Value;

        var applied = f.Root.TryApplyA2ui(Parse(SlotSurface("lay", question.Id)), null, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);

        await Recorder.WaitUntilAsync(() => rec.Turns.Any(t => t.Id == card.Id && t.QuestionEmbedded == true));
        var repushed = rec.Turns.Last(t => t.Id == card.Id);
        Assert.Null(repushed.Question);
        await Recorder.WaitUntilAsync(() => rec.Turns.Any(t => t.A2ui?["embeddedQuestions"] is JsonArray { Count: 1 }));
    }

    [Fact]
    public async Task Answering_an_embedded_question_re_pushes_its_layout_with_the_answered_card()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var question = NewQuestion();
        f.Root.AppendDisplayInfoTurn("Which?", userQuestion: question);
        var applied = f.Root.TryApplyA2ui(Parse(SlotSurface("lay", question.Id)), null, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        var layoutId = applied.Value.TurnId;
        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeSessionAsync(f.RootId, rec.OnTurn, rec.OnStatus)).Value;

        Assert.True((await f.Facade.AnswerQuestionAsync(f.RootId, question.Id, ["A"], null)).IsSuccess);

        await Recorder.WaitUntilAsync(() => rec.Turns.Any(t => t.Id == layoutId
            && t.A2ui?["embeddedQuestions"]?[0]?["answer"] is not null));
        var entry = rec.Turns.Last(t => t.Id == layoutId).A2ui!["embeddedQuestions"]![0]!;
        Assert.Null(entry["card"]!["components"]!.AsArray().FirstOrDefault(c => (string?)c!["id"] == "submit"));
    }

    // ---- C35 --------------------------------------------------------------------------------

    [Fact]
    public async Task SubmitA2uiAction_answers_the_bound_question_and_maps_every_error()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var question = NewQuestion(multi: true);
        f.Root.AppendDisplayInfoTurn("body", userQuestion: question);
        var applied = f.Root.TryApplyA2ui(Parse(FormSurface("deploy_form")), question.Id, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        var turnId = applied.Value.TurnId;
        var good = new JsonObject { ["sel"] = new JsonArray("B"), ["note"] = "ship it" };

        async Task<string> ErrorOf(Guid session, Guid turn, string surface, string component, JsonObject? model)
        {
            var r = await f.Facade.SubmitA2uiActionAsync(session, turn, surface, component, model);
            Assert.True(r.IsError);
            return r.Error;
        }

        Assert.Equal(DysonRemoteSessionFacade.DataModelRequiredError, await ErrorOf(f.RootId, turnId, "deploy_form", "submit", null));
        var big = new JsonObject { ["note"] = new string('x', DysonA2uiProtocol.MaxDataModelBytes + 10) };
        Assert.Equal(DysonRemoteSessionFacade.LocalModelTooLargeError, await ErrorOf(f.RootId, turnId, "deploy_form", "submit", big));
        var deep = new JsonObject();
        var cursor = deep;
        for (var i = 0; i < DysonA2uiProtocol.MaxDataModelDepth + 8; i++)
        {
            var next = new JsonObject();
            cursor["a"] = next;
            cursor = next;
        }

        Assert.Equal(DysonRemoteSessionFacade.LocalModelTooDeepError, await ErrorOf(f.RootId, turnId, "deploy_form", "submit", deep));
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, await ErrorOf(Guid.NewGuid(), turnId, "deploy_form", "submit", good));
        Assert.Equal(DysonRemoteSessionFacade.UnknownSurfaceError, await ErrorOf(f.RootId, turnId, "other", "submit", good));
        Assert.Equal(DysonRemoteSessionFacade.UnknownSurfaceError, await ErrorOf(f.RootId, Guid.NewGuid(), "deploy_form", "submit", good));
        Assert.Equal(DysonRemoteSessionFacade.UnknownComponentError, await ErrorOf(f.RootId, turnId, "deploy_form", "nope", good));
        var failing = await ErrorOf(f.RootId, turnId, "deploy_form", "submit", new JsonObject { ["sel"] = new JsonArray(), ["note"] = "" });
        Assert.StartsWith(DysonRemoteSessionFacade.ChecksFailedPrefix, failing, StringComparison.Ordinal);
        Assert.Contains("Pick one.", failing, StringComparison.Ordinal);
        Assert.Null(f.Root.FindUserQuestion(question.Id)!.Answer);

        var unbound = f.Root.TryApplyA2ui(Parse(Create("free", Text("root", "x"))), null, null);
        Assert.False(unbound.IsError);
        Assert.Equal(DysonRemoteSessionFacade.NotQuestionBoundError, await ErrorOf(f.RootId, unbound.Value.TurnId, "free", "submit", good));

        var ok = await f.Facade.SubmitA2uiActionAsync(f.RootId, turnId, "deploy_form", "submit", good);
        Assert.True(ok.IsSuccess, ok.IsError ? ok.Error : null);
        Assert.True(ok.Value.Ok);
        Assert.NotNull(f.Root.FindUserQuestion(question.Id)!.Answer);

        Assert.Equal(DysonRemoteSessionFacade.AlreadyAnsweredError, await ErrorOf(f.RootId, turnId, "deploy_form", "submit", good));
    }

    [Fact]
    public async Task SubmitA2uiAction_and_GetPipelineCard_refuse_a_non_meta_session()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work);

        var submit = await f.Facade.SubmitA2uiActionAsync(f.RootId, Guid.NewGuid(), "s", "c", new JsonObject());
        var card = await f.Facade.GetPipelineCardAsync(f.RootId, Guid.NewGuid(), "c");

        Assert.Equal(DysonRemoteSessionFacade.NotMetaSessionError, submit.Error);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaSessionError, card.Error);
    }

    [Theory]
    [InlineData("PostUserQuestion: already answered.", "already answered")]
    [InlineData("A2UI: surface not found.", "unknown_surface")]
    [InlineData("A2UI: unknown surface.", "unknown_surface")]
    [InlineData("PostUserQuestion: not found.", "unknown_surface")]
    [InlineData("A2UI: this surface is not bound to a question.", "not_question_bound")]
    [InlineData("no Button or Pressable with that id on this surface.", "unknown_component")]
    [InlineData("A2UI: surfaceId is required.", "A2UI: surfaceId is required.")]
    [InlineData("Pick one.", "checks_failed: Pick one.")]
    public void MapA2uiError_gives_stable_codes(string raw, string expected) =>
        Assert.Equal(expected, DysonRemoteSessionFacade.MapA2uiError(raw));

    // ---- C36 --------------------------------------------------------------------------------

    [Fact]
    public async Task GetPipelineCard_reads_ids_from_the_stored_component_and_reports_unknown_targets()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var run = f.Root.AppendDisplayInfoTurn(
            "run",
            a2uiSurface: Surface("p", Comp("root", "Text", o => o["text"] = "x"), Comp("pipe", "PipelineRun", o => o["runId"] = 12L)));
        var plain = f.Root.AppendDisplayInfoTurn("plain");

        Assert.Equal(DysonRemoteSessionFacade.UnknownTurnError, (await f.Facade.GetPipelineCardAsync(f.RootId, Guid.NewGuid(), "pipe")).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSurfaceError, (await f.Facade.GetPipelineCardAsync(f.RootId, plain.Id, "pipe")).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownComponentError, (await f.Facade.GetPipelineCardAsync(f.RootId, run.Id, "root")).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownComponentError, (await f.Facade.GetPipelineCardAsync(f.RootId, run.Id, "missing")).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, (await f.Facade.GetPipelineCardAsync(Guid.NewGuid(), run.Id, "pipe")).Error);

        var card = await f.Facade.GetPipelineCardAsync(f.RootId, run.Id, "pipe");
        Assert.True(card.IsSuccess, card.IsError ? card.Error : null);
        Assert.Contains("No GitHub repository", card.Value.Message, StringComparison.Ordinal);
        Assert.Empty(card.Value.Groups);
    }

    [Fact]
    public void ToPipelineCardDto_maps_groups_runs_and_jobs()
    {
        var card = new DysonA2uiPipelineRunCard(
            null,
            [
                new DysonA2uiPipelineGroup(
                    new DysonA2uiPipelineRunLine(12, "CI #1", "Title", "main", "In progress", "neutral", true, true, "open_url:https://x"),
                    [new DysonA2uiPipelineJobLine(5, "build", "Success", "success", false, false, "1m", null, null)],
                    2),
                new DysonA2uiPipelineGroup(null, [new DysonA2uiPipelineJobLine(9, "", "", "neutral", false, false, null, null, "Job 9 not found")], 0),
            ]);

        var dto = DysonRemoteSessionFacade.ToPipelineCardDto(card);

        Assert.True(dto.IsActive);
        Assert.Equal(12, dto.Groups[0].Run!.RunId);
        Assert.Equal("open_url:https://x", dto.Groups[0].Run!.OpenFunc);
        Assert.Equal(2, dto.Groups[0].HiddenJobs);
        Assert.Equal("1m", dto.Groups[0].Jobs[0].Duration);
        Assert.Null(dto.Groups[1].Run);
        Assert.Equal("Job 9 not found", dto.Groups[1].Jobs[0].Message);
    }

    // ---- C37 --------------------------------------------------------------------------------

    private static JsonObject MediaSurface(params JsonObject[] components) => new()
    {
        ["surfaceId"] = "m",
        ["components"] = new JsonArray(components),
        ["dataModel"] = new JsonObject(),
        ["revision"] = 1,
    };

    [Fact]
    public async Task DecorateMedia_mints_device_bound_tokens_and_card_texts_on_a_copy()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var stored = MediaSurface(
            Comp("img", "Image", o => o["path"] = "img.png"),
            Comp("snd", "AudioPlayer", o => o["path"] = "a.mp3"),
            Comp("vid", "LocalVideo", o => o["path"] = "v.mp4"),
            Comp("gone", "Image", o => o["path"] = "missing.png"),
            Comp("esc", "Image", o => o["path"] = "../x.png"),
            Comp("txt", "Image", o => o["path"] = "note.txt"),
            Comp("web", "Image", o => o["url"] = "https://example.com/a.png"),
            Comp("gal", "ImageGallery", o => o["images"] = new JsonArray("img.png", "https://example.com/r.png", new JsonObject { ["path"] = "missing.png" })));
        var before = stored.ToJsonString();

        var copy = await f.Facade.DecorateMediaAsync(Device, f.WorkDirectoryId, stored, CancellationToken.None);

        Assert.Equal(before, stored.ToJsonString());
        var comps = copy["components"]!.AsArray().ToDictionary(c => c!["id"]!.GetValue<string>(), c => c!.AsObject());
        var img = comps["img"]["@media"]!.AsObject();
        Assert.Equal("image", img["kind"]!.GetValue<string>());
        Assert.Equal("image/png", img["contentType"]!.GetValue<string>());
        Assert.Equal(4, img["width"]!.GetValue<int>());
        Assert.Equal(3, img["height"]!.GetValue<int>());
        Assert.NotNull(img["etag"]);
        Assert.True(f.Facade.WorkFiles.Tokens.TryGet(img["token"]!.GetValue<string>(), Device, out _));
        Assert.False(f.Facade.WorkFiles.Tokens.TryGet(img["token"]!.GetValue<string>(), Guid.NewGuid(), out _));
        Assert.Equal("audio", comps["snd"]["@media"]!["kind"]!.GetValue<string>());
        Assert.Equal("video", comps["vid"]["@media"]!["kind"]!.GetValue<string>());
        Assert.Null(comps["snd"]["@media"]!["width"]);
        Assert.Equal("File not found: missing.png", comps["gone"]["@mediaError"]!.GetValue<string>());
        Assert.Equal("Invalid file path", comps["esc"]["@mediaError"]!.GetValue<string>());
        Assert.Equal("Not an image: note.txt", comps["txt"]["@mediaError"]!.GetValue<string>());
        Assert.Null(comps["web"]["@media"]);
        Assert.Null(comps["web"]["@mediaError"]);

        var gallery = comps["gal"];
        Assert.Equal(["img.png"], gallery["@media"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["missing.png"], gallery["@mediaError"]!.AsObject().Select(p => p.Key));
        Assert.Equal("File not found: missing.png", gallery["@mediaError"]!["missing.png"]!.GetValue<string>());
    }

    [Fact]
    public async Task DecorateMedia_caps_distinct_paths_per_surface()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var paths = Enumerable.Range(0, DysonRemoteSessionFacade.MaxMediaPathsPerSurface + 10).Select(i => (JsonNode)$"m{i}.png").ToArray();
        var stored = MediaSurface(Comp("gal", "ImageGallery", o => o["images"] = new JsonArray(paths)));

        var copy = await f.Facade.DecorateMediaAsync(Device, f.WorkDirectoryId, stored, CancellationToken.None);

        var errors = copy["components"]![0]!["@mediaError"]!.AsObject();
        Assert.Equal(paths.Length, errors.Count);
        Assert.Equal(10, errors.Count(p => p.Value!.GetValue<string>() == "Too many media files in this view"));
    }

    [Fact]
    public async Task GetConversation_and_the_live_feed_decorate_media_only_for_a_device()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        f.Root.AppendDisplayInfoTurn("pic", a2uiSurface: Surface("m", Comp("img", "Image", o => o["path"] = "img.png")));

        var plain = await f.Facade.GetConversationAsync(f.RootId);
        var device = await f.Facade.GetConversationAsync(f.RootId, deviceId: Device);

        Assert.Null(plain.Value.Turns[0].A2ui!["components"]![0]!["@media"]);
        Assert.NotNull(device.Value.Turns[0].A2ui!["components"]![0]!["@media"]);

        var rec = new Recorder();
        using var lease = (await f.Facade.SubscribeSessionAsync(f.RootId, rec.OnTurn, rec.OnStatus, deviceId: Device)).Value;
        f.Root.AppendDisplayInfoTurn("pic2", a2uiSurface: Surface("m2", Comp("img", "Image", o => o["path"] = "img.png")));
        await Recorder.WaitUntilAsync(() => rec.Turns.Any(t => t.A2ui?["components"]?[0]?["@media"] is not null));
    }

    // ---- fixture drift ----------------------------------------------------------------------

    [Fact]
    public void Fixtures_decode_and_keep_every_field_name()
    {
        foreach (var file in new[]
                 {
                     "hub-event-turn-upserted-a2ui.json",
                     "hub-event-turn-upserted-a2ui-question.json",
                     "hub-event-turn-upserted-a2ui-deleted.json",
                     "hub-event-turn-upserted-question-card.json",
                     "hub-event-turn-upserted-question-card-answered.json",
                 })
        {
            var node = DysonRemoteToolCallsTests.Parse(file);
            var dto = node.AsArray()[1].Deserialize<TurnDto>(DysonRemoteToolCallsTests.HubJson)!;
            DysonRemoteToolCallsTests.AssertSameKeys(node.AsArray()[1]!, JsonSerializer.SerializeToNode(dto, DysonRemoteToolCallsTests.HubJson)!);
        }

        var conversation = DysonRemoteToolCallsTests.Load<ConversationDto>("hub-conversation-a2ui.json", out var conversationNode);
        DysonRemoteToolCallsTests.AssertSameKeys(conversationNode, JsonSerializer.SerializeToNode(conversation, DysonRemoteToolCallsTests.HubJson)!);
        Assert.NotNull(conversation.Turns[0].A2ui);
        Assert.True(conversation.Turns[1].QuestionEmbedded);
        Assert.Null(conversation.Turns[1].Question);

        var hud = DysonRemoteToolCallsTests.Load<MetaHudDto>("hub-meta-hud.json", out var hudNode);
        DysonRemoteToolCallsTests.AssertSameKeys(hudNode, JsonSerializer.SerializeToNode(hud, DysonRemoteToolCallsTests.HubJson)!);
        Assert.Equal(DysonMetaHud.SurfaceId, hud.Surface["surfaceId"]!.GetValue<string>());
        var hudEvent = DysonRemoteToolCallsTests.Parse("hub-event-meta-hud-changed.json").AsArray();
        Assert.Equal(2, hudEvent.Count);
        Assert.True(Guid.TryParse(hudEvent[0]!.GetValue<string>(), out _));
        DysonRemoteToolCallsTests.AssertSameKeys(hudNode, hudEvent[1]!);

        var pipeline = DysonRemoteToolCallsTests.Load<PipelineCardDto>("hub-pipeline-card.json", out var pipelineNode);
        DysonRemoteToolCallsTests.AssertSameKeys(pipelineNode, JsonSerializer.SerializeToNode(pipeline, DysonRemoteToolCallsTests.HubJson)!);

        var args = DysonRemoteToolCallsTests.Parse("hub-submit-a2ui-action-args.json").AsArray();
        Assert.Equal(5, args.Count);
        Assert.True(Guid.TryParse(args[0]!.GetValue<string>(), out _));
        Assert.True(Guid.TryParse(args[1]!.GetValue<string>(), out _));
        Assert.IsType<JsonObject>(args[4]);
        Assert.Null(DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-a2ui-deleted.json").AsArray()[1]!["a2ui"]);
    }

    [Fact]
    public void Server_surface_keys_match_the_fixtures()
    {
        var q = NewQuestion();
        var asked = DisplayTurn("Which?", question: q);
        var surface = DisplayTurn("Layout", SlotLayout(q.Id, Guid.NewGuid()));
        var dto = Dto([asked, surface], 1);
        var actual = JsonSerializer.SerializeToNode(dto, DysonRemoteToolCallsTests.HubJson)!["a2ui"]!.AsObject();

        var plainKeys = DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-a2ui.json").AsArray()[1]!["a2ui"]!.AsObject().Select(p => p.Key);
        var questionFixture = DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-a2ui-question.json").AsArray()[1]!["a2ui"]!.AsObject();

        Assert.Equal(plainKeys.Append("embeddedQuestions").Order(StringComparer.Ordinal), actual.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(questionFixture.Select(p => p.Key).Order(StringComparer.Ordinal), actual.Select(p => p.Key).Order(StringComparer.Ordinal));
        var items = actual["embeddedQuestions"]!.AsArray();
        var fixtureItems = questionFixture["embeddedQuestions"]!.AsArray();
        Assert.Equal(
            fixtureItems[0]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal),
            items[0]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(
            fixtureItems[1]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal),
            items[1]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
    }

    // ---- C38 --------------------------------------------------------------------------------

    [Fact]
    public async Task ListPendingQuestions_lists_open_cards_oldest_first_with_full_messages_and_drops_answered_or_withdrawn()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var first = NewQuestion();
        var answered = NewQuestion();
        var withdrawn = NewQuestion();
        var last = NewQuestion(multi: true);
        var firstTurn = f.Root.AppendDisplayInfoTurn("  first body  ", userQuestion: first);
        f.Root.AppendDisplayInfoTurn("answered body", userQuestion: answered);
        f.Root.AppendDisplayInfoTurn("withdrawn body", userQuestion: withdrawn);
        var longBody = new string('x', 450);
        f.Root.AppendDisplayInfoTurn(longBody, userQuestion: last);
        f.Root.AppendDisplayInfoTurn("no question");
        Assert.True(f.Root.TryRecordUserQuestionAnswer(answered.Id, ["A"], null).IsSuccess);
        Assert.True(f.Root.TryWithdrawUserQuestion(withdrawn.Id).IsSuccess);

        var listed = await f.Facade.ListPendingQuestionsAsync(f.RootId);

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal([first.Id, last.Id], listed.Value.Select(p => p.Question.Id));
        Assert.Equal(firstTurn.Id, listed.Value[0].TurnId);
        Assert.Equal("first body", listed.Value[0].Message);
        Assert.Equal(longBody, listed.Value[1].Message); // full text, not truncated
        Assert.True(listed.Value[1].Question.MultiSelect);
        Assert.Equal(DateTimeKind.Utc, listed.Value[0].PostedUtc.Kind);

        var again = await f.Facade.ListPendingQuestionsAsync(f.RootId);
        Assert.Equal(2, again.Value.Count);
    }

    [Fact]
    public async Task ListPendingQuestions_rejects_a_non_meta_or_unknown_session()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.Work);

        Assert.Equal(DysonRemoteSessionFacade.NotMetaSessionError, (await f.Facade.ListPendingQuestionsAsync(f.RootId)).Error);
        Assert.True((await f.Facade.ListPendingQuestionsAsync(Guid.NewGuid())).IsError);
    }

    // ---- C43 / C44 --------------------------------------------------------------------------

    private static DysonPendingUserQuestion PendingRow(
        Guid sessionId, Guid card, string title, DysonPendingUserQuestionKind kind = DysonPendingUserQuestionKind.Question,
        IReadOnlyList<string>? choices = null) =>
        new(0, sessionId, Guid.NewGuid(), card, "body of " + title, title, choices ?? ["A", "B"], false, true, null, null, DateTime.UtcNow, kind);

    private static (DysonPendingUserQuestionRepository Repo, DysonMessageBus Bus) WirePending(Fixture f)
    {
        var repo = DysonTempDb.PendingUserQuestions(f.Accessor);
        var bus = new DysonMessageBus();
        f.Root.Config.PendingUserQuestions = repo;
        f.Root.Config.Bus = bus;
        return (repo, bus);
    }

    [Fact]
    public async Task ListPendingUserQuestions_lists_question_and_secure_rows_oldest_first_with_fields_and_no_choices()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var (repo, _) = WirePending(f);
        var question = Guid.NewGuid();
        var secure = Guid.NewGuid();
        var longBody = new string('x', 25_000);
        Assert.True((await repo.CreateAsync(PendingRow(f.RootId, question, "Which?") with { Message = longBody })).IsSuccess);
        Assert.True((await repo.CreateAsync(PendingRow(
            f.RootId, secure, DysonSecureDataRequest.PendingTitle, DysonPendingUserQuestionKind.SecureData,
            [DysonSecureDataRequest.EncodePendingChoice(new DysonSecureDataField("api_key", "The API key"))]))).IsSuccess);

        var listed = await f.Facade.ListPendingUserQuestionsAsync(f.RootId);

        Assert.True(listed.IsSuccess, listed.IsError ? listed.Error : null);
        Assert.Equal([question, secure], listed.Value.Select(p => p.QuestionId));
        var q = listed.Value[0];
        Assert.Equal("question", q.Kind);
        Assert.Equal(longBody, q.Message); // not truncated
        Assert.Equal(["A", "B"], q.Choices);
        Assert.True(q.AllowCustomAnswer);
        Assert.Null(q.SecureFields);
        Assert.Equal(DateTimeKind.Utc, q.PostedUtc.Kind);
        var s = listed.Value[1];
        Assert.Equal("secureData", s.Kind);
        Assert.Empty(s.Choices);
        var field = Assert.Single(s.SecureFields!);
        Assert.Equal("api_key", field.Key);
        Assert.Equal("The API key", field.Description);
    }

    [Fact]
    public async Task ListPendingUserQuestions_without_a_repository_is_empty_and_a_non_meta_or_unknown_session_is_rejected()
    {
        await using var meta = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        await using var work = await Fixture.StartAsync(DysonAgentModes.Work);

        Assert.Empty((await meta.Facade.ListPendingUserQuestionsAsync(meta.RootId)).Value);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaSessionError, (await work.Facade.ListPendingUserQuestionsAsync(work.RootId)).Error);
        Assert.Equal(DysonRemoteSessionFacade.NotMetaSessionError, (await work.Facade.DismissPendingQuestionAsync(work.RootId, Guid.NewGuid())).Error);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, (await meta.Facade.ListPendingUserQuestionsAsync(Guid.NewGuid())).Error);
    }

    [Fact]
    public async Task DismissPendingQuestion_deletes_a_question_row_and_publishes_refuses_secure_and_ignores_a_missing_row()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var (repo, bus) = WirePending(f);
        var question = Guid.NewGuid();
        var secure = Guid.NewGuid();
        Assert.True((await repo.CreateAsync(PendingRow(f.RootId, question, "Which?"))).IsSuccess);
        Assert.True((await repo.CreateAsync(PendingRow(f.RootId, secure, "Secrets", DysonPendingUserQuestionKind.SecureData, ["{\"key\":\"k\",\"description\":\"d\"}"]))).IsSuccess);
        var published = 0;
        using var sub = bus.Subscribe<DysonPendingUserQuestionsChangedEvent>(DysonBusScopes.Session(f.RootId), _ => published++).Value;

        var refused = await f.Facade.DismissPendingQuestionAsync(f.RootId, secure);
        Assert.Equal(DysonRemoteSessionFacade.SecureDataHostOnlyError, refused.Error);
        Assert.Equal(2, (await repo.ListAsync(f.RootId)).Value.Count);
        Assert.Equal(0, published);

        Assert.True((await f.Facade.DismissPendingQuestionAsync(f.RootId, question)).IsSuccess);
        Assert.Equal(secure, Assert.Single((await repo.ListAsync(f.RootId)).Value).QuestionGuid);
        Assert.Equal(1, published);

        Assert.True((await f.Facade.DismissPendingQuestionAsync(f.RootId, question)).IsSuccess);
    }

    [Fact]
    public void PendingQuestions_fixture_decodes_and_keeps_every_field_name()
    {
        var list = DysonRemoteToolCallsTests.Load<List<PendingQuestionDto>>("hub-pending-questions.json", out var node);

        Assert.Equal(2, list.Count);
        Assert.True(list[1].Question.MultiSelect);
        for (var i = 0; i < list.Count; i++)
            DysonRemoteToolCallsTests.AssertSameKeys(node.AsArray()[i]!, JsonSerializer.SerializeToNode(list[i], DysonRemoteToolCallsTests.HubJson)!);
    }

    // ---- C45 --------------------------------------------------------------------------------

    [Fact]
    public async Task GetMetaHud_returns_the_surface_and_null_without_one_or_for_a_non_meta_session()
    {
        await using var meta = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        await using var work = await Fixture.StartAsync(DysonAgentModes.Work);

        Assert.Null((await meta.Facade.GetMetaHudAsync(meta.RootId)).Value);

        var applied = meta.Root.TryApplyA2ui(Parse(Create(DysonMetaHud.SurfaceId, Comp("root", "Text", o => o["text"] = "hi"))), null, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        var hud = (await meta.Facade.GetMetaHudAsync(meta.RootId)).Value;
        Assert.NotNull(hud);
        Assert.Equal(applied.Value.TurnId, hud.TurnId);
        Assert.Equal(DysonMetaHud.SurfaceId, hud.Surface["surfaceId"]!.GetValue<string>());
        Assert.Null(hud.Surface["embeddedQuestions"]);

        var cleared = meta.Root.TryApplyA2ui(
            Parse(new JsonObject { ["version"] = "1.0", ["deleteSurface"] = new JsonObject { ["surfaceId"] = DysonMetaHud.SurfaceId } }), null, null);
        Assert.False(cleared.IsError, cleared.IsError ? cleared.Error.Message : null);
        Assert.Null((await meta.Facade.GetMetaHudAsync(meta.RootId)).Value);

        Assert.Null((await work.Facade.GetMetaHudAsync(work.RootId)).Value);
        Assert.Equal(DysonRemoteSessionFacade.UnknownSessionError, (await meta.Facade.GetMetaHudAsync(Guid.NewGuid())).Error);
    }

    [Fact]
    public async Task The_HUD_turn_is_not_in_GetConversation()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var applied = f.Root.TryApplyA2ui(Parse(Create(DysonMetaHud.SurfaceId, Comp("root", "Text", o => o["text"] = "hi"))), null, null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);
        f.Root.AppendDisplayInfoTurn("a bubble");

        var conversation = (await f.Facade.GetConversationAsync(f.RootId)).Value;

        Assert.DoesNotContain(conversation.Turns, t => t.Id == applied.Value.TurnId);
        Assert.Contains(conversation.Turns, t => t.AssistantText == "a bubble");
    }

    [Fact]
    public async Task HUD_wire_carries_embeddedQuestions_and_media_only_for_a_device_and_maps_back()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var question = NewQuestion();
        f.Root.AppendDisplayInfoTurn("Which?", userQuestion: question);
        var applied = f.Root.TryApplyA2ui(
            Parse(Create(
                DysonMetaHud.SurfaceId,
                Comp("root", "Column", o => o["children"] = new JsonArray("q", "img", "snd")),
                Comp("q", "QuestionSlot", o => { o["@catalogId"] = DysonCatalog; o["questionId"] = question.Id.ToString("D"); }),
                Comp("img", "Image", o => o["path"] = "img.png"),
                Comp("snd", "AudioPlayer", o => o["path"] = "a.mp3"))),
            null,
            null);
        Assert.False(applied.IsError, applied.IsError ? applied.Error.Message : null);

        var plain = (await f.Facade.GetMetaHudAsync(f.RootId)).Value!;
        var entry = plain.Surface["embeddedQuestions"]![0]!;
        Assert.Equal(question.Id.ToString("D"), (string)entry["id"]!);
        Assert.NotNull(entry["card"]);
        Assert.Null(plain.Surface["components"]!.AsArray().First(c => (string?)c!["id"] == "img")!["@media"]);

        var hud = (await f.Facade.GetMetaHudAsync(f.RootId, deviceId: Device)).Value!;
        var comps = hud.Surface["components"]!.AsArray().ToDictionary(c => (string)c!["id"]!, c => c!);
        Assert.Equal("image", (string)comps["img"]["@media"]!["kind"]!);
        Assert.Equal("audio", (string)comps["snd"]["@media"]!["kind"]!);
        Assert.NotNull(hud.Surface["embeddedQuestions"]);

        // The chat card keeps its standalone question; the HUD slot does not hide it.
        var conversation = (await f.Facade.GetConversationAsync(f.RootId)).Value;
        Assert.NotNull(conversation.Turns.Single(t => t.AssistantText == "Which?").Question);

        var mapped = DysonRemoteTurnMapper.MapHud(hud)!;
        Assert.Equal(question.Id, mapped.EmbeddedQuestions[question.Id]!.Id);
        Assert.Equal(2, mapped.Media.Media.Count);
        Assert.Equal("image", mapped.Media.Media[DysonRemoteSurfaceMedia.Key("img")].Kind);
        Assert.Empty(DysonRemoteTurnMapper.MapHud(plain)!.Media.Media);
        Assert.Same(MetaChatItems.NoEmbeddedQuestions, new DysonRemoteMetaHud(Guid.NewGuid(), mapped.Surface).EmbeddedQuestions);
    }

    [Fact]
    public async Task Meta_HUD_fixtures_match_engine_output()
    {
        await using var f = await Fixture.StartAsync(DysonAgentModes.MetaAgent);
        var surface = new DysonA2uiSurface(
            DysonMetaHud.SurfaceId,
            null,
            new[]
            {
                Comp("root", "Column", o => o["children"] = new JsonArray("title", "status", "plan")),
                Comp("title", "Text", o => { o["text"] = "Meta HUD"; o["variant"] = "h2"; }),
                Comp("status", "Text", o => o["text"] = new JsonObject { ["@path"] = "/status" }),
                Comp("plan", "ActionButton", o => { o["@catalogId"] = DysonCatalog; o["label"] = "Plan 464"; o["func"] = "open_plan:464"; }),
            }.ToDictionary(c => c["id"]!.GetValue<string>(), c => c),
            new JsonObject { ["status"] = "2 drones running" },
            3,
            null);
        f.Root.AppendDisplayInfoTurn(DysonMetaHud.TurnText, a2uiSurface: surface);

        var hud = (await f.Facade.GetMetaHudAsync(f.RootId)).Value!;
        var actual = JsonSerializer.SerializeToNode(hud, DysonRemoteToolCallsTests.HubJson)!;
        var fileNode = DysonRemoteToolCallsTests.Parse("hub-meta-hud.json");
        var eventNode = DysonRemoteToolCallsTests.Parse("hub-event-meta-hud-changed.json").AsArray()[1]!;

        foreach (var fixture in new[] { fileNode, eventNode })
        {
            Assert.True(Guid.TryParse((string?)fixture["turnId"], out _));
            Assert.True(Canon(fixture["surface"]) == Canon(actual["surface"]), "HUD fixture drifted from the engine: " + Canon(actual["surface"]));
        }

        // The wire surface reads back into the desktop model (what the remote page and the machines do).
        var mapped = DysonRemoteTurnMapper.MapHud(hud);
        Assert.Equal(hud.TurnId, mapped!.TurnId);
        Assert.Equal(3, mapped.Surface.Revision);
        Assert.Null(DysonRemoteTurnMapper.MapHud(null));
    }

    // ---- shared scaffolding -----------------------------------------------------------------

    private static IReadOnlyList<DysonA2uiMessage> Parse(params JsonObject[] envelopes)
    {
        var parsed = DysonA2uiValidator.Parse(new JsonArray(envelopes).ToJsonString());
        Assert.False(parsed.IsError, parsed.IsError ? parsed.Error.ToWireJson() : null);
        return parsed.Value;
    }

    private static JsonObject Create(string surfaceId, params JsonObject[] components) => new()
    {
        ["version"] = "1.0",
        ["createSurface"] = new JsonObject { ["surfaceId"] = surfaceId, ["components"] = new JsonArray(components) },
    };

    private static JsonObject Text(string id, string text) => new() { ["id"] = id, ["component"] = "Text", ["text"] = text };

    private static JsonObject SlotSurface(string surfaceId, params Guid[] questionIds)
    {
        var children = new JsonArray();
        var components = new List<JsonObject>();
        for (var i = 0; i < questionIds.Length; i++)
        {
            children.Add("q" + i);
            components.Add(new JsonObject
            {
                ["id"] = "q" + i,
                ["component"] = "QuestionSlot",
                ["@catalogId"] = DysonCatalog,
                ["questionId"] = questionIds[i].ToString("D"),
            });
        }

        components.Insert(0, new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = children });
        return Create(surfaceId, [.. components]);
    }

    private static JsonObject FormSurface(string surfaceId)
    {
        var create = Create(
            surfaceId,
            new JsonObject { ["id"] = "root", ["component"] = "Column", ["children"] = new JsonArray("target", "note", "submit") },
            new JsonObject
            {
                ["id"] = "target",
                ["component"] = "ChoicePicker",
                ["variant"] = "multipleSelection",
                ["options"] = new JsonArray(
                    new JsonObject { ["label"] = "A", ["value"] = "A" },
                    new JsonObject { ["label"] = "B", ["value"] = "B" }),
                ["value"] = new JsonObject { ["@path"] = "/sel" },
            },
            new JsonObject
            {
                ["id"] = "note",
                ["component"] = "TextField",
                ["label"] = "Notes",
                ["value"] = new JsonObject { ["@path"] = "/note" },
            },
            new JsonObject
            {
                ["id"] = "submit",
                ["component"] = "Button",
                ["child"] = "submit_label",
                ["action"] = new JsonObject
                {
                    ["event"] = new JsonObject
                    {
                        ["name"] = "answer",
                        ["context"] = new JsonObject
                        {
                            ["selected"] = new JsonObject { ["@path"] = "/sel" },
                            ["custom"] = new JsonObject { ["@path"] = "/note" },
                        },
                    },
                },
                ["@checks"] = new JsonArray(new JsonObject
                {
                    ["condition"] = new JsonObject
                    {
                        ["@call"] = "required",
                        ["args"] = new JsonObject { ["value"] = new JsonObject { ["@path"] = "/sel" } },
                    },
                    ["message"] = "Pick one.",
                }),
            },
            Text("submit_label", "Submit"));
        create["createSurface"]!["dataModel"] = new JsonObject { ["sel"] = new JsonArray(), ["note"] = "" };
        return create;
    }

    private sealed class Recorder
    {
        private readonly object _gate = new();
        private readonly List<TurnDto> _turns = [];

        public List<TurnDto> Turns { get { lock (_gate) return [.. _turns]; } }

        public void OnTurn(Guid _, TurnDto dto)
        {
            lock (_gate)
                _turns.Add(dto);
        }

        public void OnStatus(Guid _, SessionStatusDto __)
        {
        }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Condition not met in time.");
                await Task.Delay(20);
            }
        }
    }

    /// <summary>Meta (or Work) root over an in-memory DB and a real temp work directory holding a few media files.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly ServiceProvider _services;
        private readonly Dictionary<Guid, DysonAgentSession> _sessions = [];
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dyson-a2ui-" + Guid.NewGuid().ToString("N"));

        public DysonRemoteSessionFacade Facade { get; }
        public DysonSessionRuntimeRegistry Registry { get; }
        public IDysonSessionRepository Sessions { get; }
        public Guid WorkDirectoryId { get; private set; }
        public Guid RootId { get; private set; }
        public StubSession Root { get; private set; } = null!;
        public DysonDbAccessor Accessor { get; }

        private Fixture()
        {
            var accessor = DysonTempDb.OpenMemoryAccessor(out _connection);
            var services = new ServiceCollection();
            services.AddScoped<IDysonSessionRepository>(_ => DysonTempDb.Sessions(accessor));
            services.AddScoped<IDysonWorkDirectoryRepository>(_ => DysonTempDb.WorkDirectories(accessor));
            _services = services.BuildServiceProvider();
            Sessions = DysonTempDb.Sessions(accessor);
            Registry = new DysonSessionRuntimeRegistry(new ScopeFactory(this));
            Facade = new DysonRemoteSessionFacade(_services.GetRequiredService<IServiceScopeFactory>(), Registry);
            Accessor = accessor;
        }

        public static async Task<Fixture> StartAsync(string mode)
        {
            var f = new Fixture();
            Directory.CreateDirectory(f._dir);
            using (var image = new MagickImage(MagickColors.Red, 4, 3))
                image.Write(Path.Combine(f._dir, "img.png"));
            File.WriteAllBytes(Path.Combine(f._dir, "a.mp3"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(f._dir, "v.mp4"), [1, 2, 3]);
            File.WriteAllText(Path.Combine(f._dir, "note.txt"), "hello");

            var wd = await DysonTempDb.WorkDirectories(f.Accessor).CreateAsync(f._dir, "WD");
            Assert.True(wd.IsSuccess, wd.IsError ? wd.Error : null);
            f.WorkDirectoryId = wd.Value;
            var created = await f.Sessions.CreateSessionAsync(new DysonSessionCreateRequest
            {
                RuntimeId = 0,
                AgentMode = mode,
                Title = "root",
                SystemPromptSnapshot = "root",
                WorkDirectoryId = f.WorkDirectoryId,
            });
            Assert.True(created.IsSuccess, created.IsError ? created.Error : null);
            f.RootId = created.Value;
            f.Root = new StubSession(mode, f.Sessions, f.RootId);
            f._sessions[f.RootId] = f.Root;
            return f;
        }

        public async ValueTask DisposeAsync()
        {
            await Registry.DisposeAsync();
            await _services.DisposeAsync();
            _connection.Dispose();
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private sealed class ScopeFactory(Fixture owner) : IDysonSessionRuntimeScopeFactory
        {
            public Task<Result<RuntimeScopeLease, string>> CreateAsync(string subjectId, CancellationToken cancellationToken = default)
            {
                var runtime = new DysonSessionRuntime(
                    new DysonTempDb.MutableSubjectContext(subjectId),
                    owner.Sessions,
                    new Loader(owner),
                    new DysonSessionEventPublisher(new DysonMessageBus()));
                return Task.FromResult(Result<RuntimeScopeLease, string>.AsValue(new RuntimeScopeLease(subjectId, runtime)));
            }
        }

        private sealed class Loader(Fixture owner) : IDysonAgentSessionRuntimeFactory
        {
            public Task<Result<DysonAgentSessionRuntimeLease, string>> CreateRootAsync(
                DysonAgentSessionRuntimeCreateRequest request, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<Result<DysonAgentSessionRuntimeLease, string>> LoadAsync(
                Guid sessionId, CancellationToken cancellationToken = default) =>
                Task.FromResult(owner._sessions.TryGetValue(sessionId, out var session)
                    ? Result<DysonAgentSessionRuntimeLease, string>.AsValue(
                        new DysonAgentSessionRuntimeLease(session, static () => ValueTask.CompletedTask))
                    : Result<DysonAgentSessionRuntimeLease, string>.AsError("Session not found."));
        }
    }

    private sealed class StubProvider : DysonAgentProvider;

    private sealed class StubSession : DysonAgentSession
    {
        public StubSession(string mode, IDysonSessionRepository store, Guid persistenceId)
            : base(mode, new DysonAgentSessionConfig(), new StubProvider())
        {
            SessionStore = store;
            SetPersistenceId(persistenceId);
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

        // The answer turn a phone queues: the stub accepts it without running inference.
        public override Task<VoidResult<string>> PromptHarnessTurnAsync(
            DysonAgentTurn turn,
            CancellationToken cancellationToken = default)
            => Task.FromResult(VoidResult<string>.Success);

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
