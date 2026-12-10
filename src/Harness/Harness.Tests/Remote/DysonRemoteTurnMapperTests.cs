using System.Text.Json;
using System.Text.Json.Nodes;
using DysonHarness;

namespace Harness.Tests;

/// <summary>Plan 468 2B: the wire TurnDto to desktop MetaChatItem projection used by the remote feed.</summary>
public class DysonRemoteTurnMapperTests
{
    private static readonly Guid MediaTurn = Guid.Parse("9e0f1a2b-3c4d-4e5f-8a6b-7c8d9e0f1a2b");
    private static readonly Guid EmbeddedTurn = Guid.Parse("6b7c8d9e-0f1a-4b2c-9d3e-4f5a6b7c8d9e");

    [Fact]
    public void A2ui_fixture_strips_media_decoration_validates_and_keeps_the_tokens()
    {
        var conversation = DysonRemoteToolCallsTests.Load<ConversationDto>("hub-conversation-a2ui.json", out _);

        var (items, media) = DysonRemoteTurnMapper.MapWithMedia(conversation.Turns);

        var report = items.Single(i => i.Key == $"a:{MediaTurn:D}");
        Assert.NotNull(report.A2uiSurface);
        Assert.Null(report.A2uiSurface.LastError);
        Assert.True(report.A2uiSurface.Components.Count > 0);
        Assert.All(report.A2uiSurface.Components.Values, c =>
        {
            Assert.False(c.ContainsKey("@media"));
            Assert.False(c.ContainsKey("@mediaError"));
        });

        var m = media[MediaTurn];
        Assert.Equal("mt-3f9a1c", m.Media["img"].Token);
        Assert.Equal(("image/png", 20480L, 800, 600), (m.Media["img"].ContentType, m.Media["img"].Size, m.Media["img"].Width, m.Media["img"].Height));
        Assert.Equal("mt-77be02", m.Media[DysonRemoteSurfaceMedia.Key("gallery", "shots/build.png")].Token);
        Assert.Equal("video", m.Media["video"].Kind);
        Assert.Contains("standup.mp3", m.Errors["audio"]);
        Assert.Contains("missing.png", m.Errors[DysonRemoteSurfaceMedia.Key("gallery", "shots/missing.png")]);
        Assert.False(media.ContainsKey(EmbeddedTurn));
    }

    [Fact]
    public void A2ui_mapping_does_not_mutate_the_wire_surface()
    {
        var conversation = DysonRemoteToolCallsTests.Load<ConversationDto>("hub-conversation-a2ui.json", out _);
        var before = conversation.Turns[0].A2ui!.ToJsonString();

        DysonRemoteTurnMapper.MapTurn(conversation.Turns[0]);

        Assert.Equal(before, conversation.Turns[0].A2ui!.ToJsonString());
    }

    [Fact]
    public void A_question_embedded_turn_has_no_standalone_question_card()
    {
        var conversation = DysonRemoteToolCallsTests.Load<ConversationDto>("hub-conversation-a2ui.json", out _);

        var item = DysonRemoteTurnMapper.Map(conversation.Turns).Single(i => i.Key == $"a:{EmbeddedTurn:D}");

        Assert.Equal("Which environment?", item.Text);
        Assert.Null(item.UserQuestion);
        Assert.Null(item.A2uiSurface);
    }

    [Fact]
    public void Embedded_questions_become_the_lookup_and_a_withdrawn_one_is_null()
    {
        var turn = DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-a2ui-question.json").AsArray()[1].Deserialize<TurnDto>(DysonRemoteToolCallsTests.HubJson)!;

        var item = Assert.Single(DysonRemoteTurnMapper.Map([turn]));

        Assert.NotNull(item.A2uiSurface);
        Assert.Equal(2, item.EmbeddedQuestions.Count);
        var open = item.EmbeddedQuestions[Guid.Parse("7c8d9e0f-1a2b-4c3d-8e4f-5a6b7c8d9e0f")];
        Assert.Equal("Which environment?", open!.Question);
        Assert.Equal(["staging", "production"], open.Choices);
        Assert.Null(item.EmbeddedQuestions[Guid.Parse("8d9e0f1a-2b3c-4d4e-9f5a-6b7c8d9e0f1a")]);
    }

    [Fact]
    public void A_derived_question_card_a2ui_is_ignored_and_the_question_stays_for_the_desktop_card()
    {
        foreach (var file in new[] { "hub-event-turn-upserted-question-card.json", "hub-event-turn-upserted-question-card-answered.json" })
        {
            var turn = DysonRemoteToolCallsTests.Parse(file).AsArray()[1].Deserialize<TurnDto>(DysonRemoteToolCallsTests.HubJson)!;
            Assert.NotNull(turn.A2ui);

            var item = Assert.Single(DysonRemoteTurnMapper.Map([turn]));

            Assert.NotNull(item.UserQuestion);
            Assert.Null(item.A2uiSurface);
            Assert.Single(item.Actions);
        }
    }

    [Fact]
    public void Actions_fixture_maps_buttons_when_there_is_no_surface()
    {
        var turn = DysonRemoteToolCallsTests.Parse("hub-event-turn-upserted-actions.json").AsArray()[1].Deserialize<TurnDto>(DysonRemoteToolCallsTests.HubJson)!;

        var item = Assert.Single(DysonRemoteTurnMapper.Map([turn]));

        Assert.Equal(turn.Actions!.Count, item.Actions.Count);
        Assert.Equal(turn.Actions[0].Label, item.Actions[0].Name);
        Assert.Equal(turn.Actions[0].Func, item.Actions[0].FuncKey);
        Assert.Equal(turn.Id, item.TurnId);
    }

    [Fact]
    public void LogRows_orders_by_round_with_interim_text_before_that_rounds_calls()
    {
        var conversation = DysonRemoteToolCallsTests.Load<ConversationDto>("hub-conversation-tool-calls.json", out _);
        var turn = conversation.Turns.First(t => t.ToolCalls is { Count: > 0 } && t.InterimTexts is { Count: > 0 });

        var rows = DysonRemoteTurnMapper.LogRows(turn);

        Assert.Equal(turn.ToolCalls!.Count + turn.InterimTexts!.Count, rows.Count);
        Assert.Equal(rows.Select(r => r.Round).Order(), rows.Select(r => r.Round));
        foreach (var round in rows.GroupBy(r => r.Round))
        {
            var kinds = round.Select(r => r.IsText).ToList();
            Assert.Equal(kinds.OrderByDescending(k => k), kinds); // texts (true) first
        }

        Assert.All(rows.Where(r => !r.IsText), r => Assert.False(string.IsNullOrEmpty(r.CallId)));
    }

    [Fact]
    public void Remote_mapping_matches_the_local_feed_for_the_same_turns()
    {
        var user = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, Instruction = "Ship it" };
        var post = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "Dispatched a drone.",
            StartedUtc = DateTime.UtcNow,
            CompletedUtc = DateTime.UtcNow,
        };
        post.RestoreConversationActions([new DysonConversationAction("Plan", "open_plan:1")]);
        var internalTurn = new DysonAgentTurn { Kind = DysonAgentTurnKind.SubagentReportProcessing, Instruction = "internal", AssistantText = "hidden" };
        var turns = new List<DysonAgentTurn> { user, internalTurn, post };

        var local = MetaChatItems.Build(turns, []);
        var projection = DysonA2uiFeedProjection.Build(turns);
        var wire = turns.Select(t => DysonRemoteSessionFacade.ToTurnDto(t, null, metaRoot: true, projection)).ToList();
        // Through JSON, as the hub would carry it.
        var decoded = JsonSerializer.Deserialize<List<TurnDto>>(JsonSerializer.Serialize(wire, DysonRemoteToolCallsTests.HubJson), DysonRemoteToolCallsTests.HubJson)!;
        var remote = DysonRemoteTurnMapper.Map(decoded);

        Assert.Equal(local.Select(i => (i.Key, i.Role, i.Text)), remote.Select(i => (i.Key, i.Role, i.Text)));
        Assert.Equal(local.Single(i => i.Role == MetaChatRole.Agent).Actions, remote.Single(i => i.Role == MetaChatRole.Agent).Actions);
    }
}
