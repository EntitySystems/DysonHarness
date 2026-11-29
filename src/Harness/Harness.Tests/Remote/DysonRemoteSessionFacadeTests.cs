using DysonHarness;

namespace Harness.Tests;

/// <summary>Pure rules of the remote session facade: prompt validation, conversation cursors, turn mapping.</summary>
public class DysonRemoteSessionFacadeTests
{
    private static List<DysonAgentTurn> Turns(int count)
    {
        var list = new List<DysonAgentTurn>();
        for (var i = 0; i < count; i++)
            list.Add(DysonAgentSession.CreateNormalTurn($"turn {i}"));
        return list;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidatePrompt_rejects_blank_text(string? text) =>
        Assert.True(DysonRemoteSessionFacade.ValidatePrompt(text, null).IsError);

    [Fact]
    public void ValidatePrompt_enforces_length_limits()
    {
        Assert.False(DysonRemoteSessionFacade.ValidatePrompt(new string('a', DysonRemoteSessionFacade.MaxPromptLength), null).IsError);
        Assert.True(DysonRemoteSessionFacade.ValidatePrompt(new string('a', DysonRemoteSessionFacade.MaxPromptLength + 1), null).IsError);
        Assert.False(DysonRemoteSessionFacade.ValidatePrompt("hi", new string('c', DysonRemoteSessionFacade.MaxClientMessageIdLength)).IsError);
        Assert.True(DysonRemoteSessionFacade.ValidatePrompt("hi", new string('c', DysonRemoteSessionFacade.MaxClientMessageIdLength + 1)).IsError);
    }

    [Fact]
    public void SelectWindow_without_cursor_returns_newest_limit_oldest_first()
    {
        var turns = Turns(5);
        var window = DysonRemoteSessionFacade.SelectWindow(turns, null, null, 2);
        Assert.False(window.IsError);
        Assert.Equal([turns[3].Id, turns[4].Id], window.Value.Turns.Select(t => t.Id));
        Assert.True(window.Value.HasMore);

        var all = DysonRemoteSessionFacade.SelectWindow(turns, null, null, 50);
        Assert.Equal(5, all.Value.Turns.Count);
        Assert.False(all.Value.HasMore);
    }

    [Fact]
    public void SelectWindow_before_is_exclusive_and_older()
    {
        var turns = Turns(5);
        var window = DysonRemoteSessionFacade.SelectWindow(turns, turns[3].Id, null, 2);
        Assert.Equal([turns[1].Id, turns[2].Id], window.Value.Turns.Select(t => t.Id));
        Assert.True(window.Value.HasMore);

        var head = DysonRemoteSessionFacade.SelectWindow(turns, turns[1].Id, null, 10);
        Assert.Single(head.Value.Turns);
        Assert.False(head.Value.HasMore);
    }

    [Fact]
    public void SelectWindow_since_is_inclusive_and_reports_more_after()
    {
        var turns = Turns(5);
        var window = DysonRemoteSessionFacade.SelectWindow(turns, null, turns[1].Id, 2);
        Assert.Equal([turns[1].Id, turns[2].Id], window.Value.Turns.Select(t => t.Id));
        Assert.True(window.Value.HasMore);

        var tail = DysonRemoteSessionFacade.SelectWindow(turns, null, turns[3].Id, 10);
        Assert.Equal(2, tail.Value.Turns.Count);
        Assert.False(tail.Value.HasMore);
    }

    [Fact]
    public void SelectWindow_rejects_unknown_cursor_and_both_cursors()
    {
        var turns = Turns(3);
        var unknown = DysonRemoteSessionFacade.SelectWindow(turns, Guid.NewGuid(), null, 10);
        Assert.True(unknown.IsError);
        Assert.Equal(DysonRemoteSessionFacade.UnknownTurnError, unknown.Error);

        Assert.Equal(
            DysonRemoteSessionFacade.UnknownTurnError,
            DysonRemoteSessionFacade.SelectWindow(turns, null, Guid.NewGuid(), 10).Error);
        Assert.True(DysonRemoteSessionFacade.SelectWindow(turns, turns[1].Id, turns[2].Id, 10).IsError);
    }

    [Fact]
    public void SelectWindow_clamps_limit()
    {
        var turns = Turns(3);
        Assert.Single(DysonRemoteSessionFacade.SelectWindow(turns, null, null, 0).Value.Turns);
        Assert.Equal(3, DysonRemoteSessionFacade.SelectWindow(turns, null, null, 100_000).Value.Turns.Count);
    }

    [Fact]
    public void ToTurnDto_maps_basic_fields_and_client_message_id()
    {
        var turn = DysonAgentSession.CreateNormalTurn("hello");
        turn.AssistantText = "answer";
        turn.AgentTitle = "Title";
        turn.StartedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        turn.CompletedUtc = new DateTime(2026, 1, 2, 3, 4, 9, DateTimeKind.Utc);

        var dto = DysonRemoteSessionFacade.ToTurnDto(turn, id => id == turn.Id ? "cid-1" : null);

        Assert.Equal(turn.Id, dto.Id);
        Assert.Equal(DysonAgentTurnKind.Normal.ToString(), dto.Kind);
        Assert.Equal("hello", dto.Instruction);
        Assert.Equal("answer", dto.AssistantText);
        Assert.Equal("Title", dto.Title);
        Assert.Equal(DateTimeKind.Utc, dto.StartedUtc.Kind);
        Assert.Equal(turn.CompletedUtc, dto.CompletedUtc);
        Assert.Equal(0, dto.ToolCallCount);
        Assert.Equal("cid-1", dto.ClientMessageId);
        Assert.Null(dto.Question);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(turn).ClientMessageId);
    }

    [Fact]
    public void ToTurnDto_maps_question_card_and_answer()
    {
        var turn = DysonAgentSession.CreateNormalTurn("q");
        var answeredUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        turn.UserQuestion = new DysonUserQuestion(
            Guid.NewGuid(),
            "Pick one",
            ["a", "b"],
            false,
            true,
            new DysonUserQuestionAnswer(["a"], "extra", answeredUtc));

        var dto = DysonRemoteSessionFacade.ToTurnDto(turn);

        Assert.NotNull(dto.Question);
        Assert.Equal(turn.UserQuestion.Id, dto.Question.Id);
        Assert.Equal("Pick one", dto.Question.Question);
        Assert.Equal(["a", "b"], dto.Question.Choices);
        Assert.True(dto.Question.AllowCustomAnswer);
        Assert.NotNull(dto.Question.Answer);
        Assert.Equal(["a"], dto.Question.Answer.Selected);
        Assert.Equal("extra", dto.Question.Answer.CustomText);
        Assert.Equal(answeredUtc, dto.Question.Answer.AnsweredUtc);
    }
}
