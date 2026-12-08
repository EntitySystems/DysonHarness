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

    // ---- C26 Meta projection ----------------------------------------------------------------

    private static DysonAgentTurn Display(string text) => new()
    {
        Kind = DysonAgentTurnKind.DisplayInfo,
        AssistantText = text,
        StartedUtc = DateTime.UtcNow,
    };

    private static DysonAgentTurn Hidden() => new()
    {
        Kind = DysonAgentTurnKind.SubagentReportProcessing,
        Instruction = "# Subagent report",
        StartedUtc = DateTime.UtcNow,
    };

    [Fact]
    public void IsRemoteVisible_follows_the_desktop_rule_and_hides_spoken()
    {
        var pipeline = DysonAgentSession.CreateNormalTurn(DysonInjectedUserComments.PipelineMarker + " batch");

        Assert.True(DysonRemoteSessionFacade.IsRemoteVisible(DysonAgentSession.CreateNormalTurn("hi")));
        Assert.True(DysonRemoteSessionFacade.IsRemoteVisible(Display("Dispatched a drone.")));
        Assert.True(DysonRemoteSessionFacade.IsRemoteVisible(Display(DysonVoiceMode.InputPrefix + "open the plan")));
        Assert.False(DysonRemoteSessionFacade.IsRemoteVisible(Hidden()));
        Assert.False(DysonRemoteSessionFacade.IsRemoteVisible(pipeline));
        Assert.False(DysonRemoteSessionFacade.IsRemoteVisible(Display("[spoken] hello")));
        Assert.False(DysonRemoteSessionFacade.IsRemoteVisible(new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal }));
        // Desktop keeps [spoken]: the shared engine predicate still shows it.
        Assert.True(DysonMetaChatWindow.IsVisible(Display("[spoken] hello")));
    }

    [Fact]
    public void SelectWindow_with_filter_resolves_a_hidden_cursor_and_counts_visible_turns()
    {
        // v0 H1 v1 H2 v2 H3 v3
        var v = Turns(4);
        var h = new[] { Hidden(), Hidden(), Hidden() };
        List<DysonAgentTurn> all = [v[0], h[0], v[1], h[1], v[2], h[2], v[3]];
        static bool Visible(DysonAgentTurn t) => t.Kind == DysonAgentTurnKind.Normal;

        var newest = DysonRemoteSessionFacade.SelectWindow(all, null, null, 2, Visible).Value;
        Assert.Equal([v[2].Id, v[3].Id], newest.Turns.Select(t => t.Id));
        Assert.True(newest.HasMore);

        // The cursor is a hidden turn: it still resolves, and older visible turns fill the page.
        var before = DysonRemoteSessionFacade.SelectWindow(all, h[1].Id, null, 10, Visible).Value;
        Assert.Equal([v[0].Id, v[1].Id], before.Turns.Select(t => t.Id));
        Assert.False(before.HasMore);

        var beforeShort = DysonRemoteSessionFacade.SelectWindow(all, h[2].Id, null, 1, Visible).Value;
        Assert.Equal([v[2].Id], beforeShort.Turns.Select(t => t.Id));
        Assert.True(beforeShort.HasMore);

        var since = DysonRemoteSessionFacade.SelectWindow(all, null, h[0].Id, 2, Visible).Value;
        Assert.Equal([v[1].Id, v[2].Id], since.Turns.Select(t => t.Id));
        Assert.True(since.HasMore);

        var sinceAll = DysonRemoteSessionFacade.SelectWindow(all, null, h[1].Id, 10, Visible).Value;
        Assert.Equal([v[2].Id, v[3].Id], sinceAll.Turns.Select(t => t.Id));
        Assert.False(sinceAll.HasMore);

        Assert.Equal(
            DysonRemoteSessionFacade.UnknownTurnError,
            DysonRemoteSessionFacade.SelectWindow(all, Guid.NewGuid(), null, 10, Visible).Error);
    }

    [Fact]
    public void ToTurnDto_maps_voice_input_to_a_user_instruction()
    {
        var voice = Display(DysonVoiceMode.InputPrefix + "open the plan");

        var dto = DysonRemoteSessionFacade.ToTurnDto(voice);

        Assert.Equal("DisplayInfo", dto.Kind);
        Assert.Equal("open the plan", dto.Instruction);
        Assert.Null(dto.AssistantText);
        var post = DysonRemoteSessionFacade.ToTurnDto(Display("Dispatched a drone."));
        Assert.Null(post.Instruction);
        Assert.Equal("Dispatched a drone.", post.AssistantText);
    }

    [Fact]
    public void ToTurnDto_for_a_meta_root_drops_normal_assistant_text_and_pipeline_instructions()
    {
        var normal = DysonAgentSession.CreateNormalTurn("plan it");
        normal.AssistantText = "raw model output";
        var pipeline = DysonAgentSession.CreateNormalTurn(DysonInjectedUserComments.PipelineMarker + " batch");

        var meta = DysonRemoteSessionFacade.ToTurnDto(normal, metaRoot: true);
        Assert.Equal("plan it", meta.Instruction);
        Assert.Null(meta.AssistantText);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(pipeline, metaRoot: true).Instruction);
        Assert.Equal("Dispatched a drone.", DysonRemoteSessionFacade.ToTurnDto(Display("Dispatched a drone."), metaRoot: true).AssistantText);
        // Other sessions keep the full turn.
        Assert.Equal("raw model output", DysonRemoteSessionFacade.ToTurnDto(normal).AssistantText);
    }

    [Fact]
    public void Meta_transcript_drops_harness_prompts_and_keeps_user_messages_comments_and_posts()
    {
        var user = DysonAgentSession.CreateNormalTurn("plan it");
        var report = Hidden();
        report.Instruction = DysonSubagentReportPrompt.BuildContinuationPrompt(
            new DysonAgentInterrupt { Kind = DysonAgentInterruptKind.SubagentCompleted, SubagentId = 16, Summary = "done" },
            "drone");
        var steered = Hidden();
        steered.Instruction = report.Instruction;
        Assert.True(steered.EnqueueUserComment("steer now").IsSuccess);
        var pipeline = DysonAgentSession.CreateNormalTurn(DysonInjectedUserComments.PipelineMarker + " run 1 failed");
        var post = Display("Dispatched a drone.");
        List<DysonAgentTurn> turns = [user, report, steered, pipeline, post];

        var window = DysonRemoteSessionFacade.SelectWindow(turns, null, null, 50, DysonRemoteSessionFacade.IsRemoteVisible).Value;
        var dtos = window.Turns.Select(t => DysonRemoteSessionFacade.ToTurnDto(t, metaRoot: true)).ToList();

        Assert.Equal([user.Id, steered.Id, post.Id], dtos.Select(d => d.Id));
        Assert.Equal("plan it", dtos[0].Instruction);
        Assert.Null(dtos[0].Comments);
        // A report turn the user commented on shows only the comment, never the harness prompt.
        Assert.Null(dtos[1].Instruction);
        Assert.Null(dtos[1].AssistantText);
        Assert.Equal(["steer now"], dtos[1].Comments!);
        Assert.Equal("Dispatched a drone.", dtos[2].AssistantText);
        Assert.DoesNotContain(dtos, d => d.Instruction?.Contains("Subagent report", StringComparison.Ordinal) == true);
        // Other sessions keep the raw turn and send no comments.
        Assert.Equal(report.Instruction, DysonRemoteSessionFacade.ToTurnDto(steered).Instruction);
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(steered).Comments);
    }

    // ---- C23 images -------------------------------------------------------------------------

    private static string TinyPngBase64()
    {
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 16, 16);
        image.Format = ImageMagick.MagickFormat.Png;
        return Convert.ToBase64String(image.ToByteArray());
    }

    [Fact]
    public void ToTurnDto_maps_image_count_only_when_images_exist()
    {
        var turn = DysonAgentSession.CreateNormalTurn("look");
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(turn).ImageCount);

        var decoded = DysonRemoteSessionFacade.DecodeImages([new PromptImageDto("a.png", TinyPngBase64()), new PromptImageDto(null, TinyPngBase64())]);
        Assert.True(decoded.IsSuccess, decoded.IsError ? decoded.Error : null);
        foreach (var image in decoded.Value)
            turn.AddUserImage(image);

        Assert.Equal(2, DysonRemoteSessionFacade.ToTurnDto(turn).ImageCount);
    }

    [Fact]
    public void ToTurnDto_lists_image_names_and_only_valid_presigned_urls()
    {
        var turn = DysonAgentSession.CreateNormalTurn("look");
        Assert.Null(DysonRemoteSessionFacade.ToTurnDto(turn).Images);

        turn.AddUserImage(Image("a.png", "https://storage.example/a.png?sig=1", DateTime.UtcNow.AddDays(1)));
        turn.AddUserImage(Image("b.png", "https://storage.example/b.png?sig=2", DateTime.UtcNow.AddDays(-1))); // expired
        turn.AddUserImage(Image("c.png", null, null)); // no file storage

        var images = DysonRemoteSessionFacade.ToTurnDto(turn).Images!;
        Assert.Equal(["a.png", "b.png", "c.png"], images.Select(i => i.FileName));
        Assert.Equal("https://storage.example/a.png?sig=1", images[0].Url);
        Assert.Null(images[1].Url);
        Assert.Null(images[2].Url);

        static DysonBinaryAttachment Image(string name, string? url, DateTime? expires) => new()
        {
            FileName = name, Extension = ".png", MimeType = "image/png", Base64Data = "AAAA", RemoteUrl = url, RemoteUrlExpiresUtc = expires,
        };
    }

    [Fact]
    public void DecodeImages_validates_count_base64_and_size()
    {
        var png = TinyPngBase64();
        Assert.True(DysonRemoteSessionFacade.DecodeImages(null).IsError);
        Assert.True(DysonRemoteSessionFacade.DecodeImages([]).IsError);

        var five = Enumerable.Range(0, DysonRemoteSessionFacade.MaxPromptImages + 1).Select(_ => new PromptImageDto("a", png)).ToList();
        Assert.True(DysonRemoteSessionFacade.DecodeImages(five).IsError);
        Assert.True(DysonRemoteSessionFacade.DecodeImages(five.Take(DysonRemoteSessionFacade.MaxPromptImages).ToList()).IsSuccess);

        Assert.True(DysonRemoteSessionFacade.DecodeImages([new PromptImageDto("a", "***not base64***")]).IsError);
        Assert.True(DysonRemoteSessionFacade.DecodeImages([new PromptImageDto("a", "")]).IsError);
        // Valid base64 that is not an image.
        Assert.True(DysonRemoteSessionFacade.DecodeImages([new PromptImageDto("a", Convert.ToBase64String("hello"u8.ToArray()))]).IsError);

        var big = Convert.ToBase64String(new byte[DysonRemoteSessionFacade.MaxPromptImageBytes + 1]);
        var tooBig = DysonRemoteSessionFacade.DecodeImages([new PromptImageDto("a", big)]);
        Assert.True(tooBig.IsError);
        Assert.Contains("too large", tooBig.Error);
    }

    [Fact]
    public void ValidatePrompt_allows_blank_text_only_when_images_carry_the_prompt()
    {
        Assert.True(DysonRemoteSessionFacade.ValidatePrompt("", null).IsError);
        Assert.False(DysonRemoteSessionFacade.ValidatePrompt("", null, allowBlank: true).IsError);
        Assert.False(DysonRemoteSessionFacade.ValidatePrompt(null, null, allowBlank: true).IsError);
        Assert.True(DysonRemoteSessionFacade.ValidatePrompt(new string('a', DysonRemoteSessionFacade.MaxPromptLength + 1), null, allowBlank: true).IsError);
        Assert.True(DysonRemoteSessionFacade.ValidatePrompt("", new string('c', DysonRemoteSessionFacade.MaxClientMessageIdLength + 1), allowBlank: true).IsError);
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
