using System.Text.Json.Nodes;
using DysonHarness;
using Harness.UI.Components.Meta;
using Harness.UI.UiHost;

namespace Harness.Tests;

public class MetaChatItemsTests
{
    [Fact]
    public void Build_keeps_user_posts_and_display_info_drops_tools()
    {
        var user = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "Ship the plans column",
        };
        var tools = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.SubagentReportProcessing,
            Instruction = "internal",
            AssistantText = "should not show",
        };
        var post = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "Dispatched a drone.",
        };

        var items = MetaChatItems.Build([user, tools, post], []);

        Assert.Equal(2, items.Count);
        Assert.Equal(MetaChatRole.User, items[0].Role);
        Assert.Equal("Ship the plans column", items[0].Text);
        Assert.False(items[0].Pending);
        Assert.Equal(MetaChatRole.Agent, items[1].Role);
        Assert.Equal("Dispatched a drone.", items[1].Text);
    }

    [Fact]
    public void Live_append_at_the_window_cap_is_still_the_same_conversation()
    {
        // The feed keeps the newest MaxInteractions bubbles, so at the cap the first key changes on every
        // append. That must not read as a new conversation (it would re-fire the entry jump and yank a
        // scrolled-up reader to the bottom).
        var turns = Enumerable.Range(0, DysonMetaChatWindow.MaxInteractions + 1)
            .Select(i => new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, Instruction = $"msg {i}" })
            .ToList();

        var before = MetaChatItems.Build(turns.Take(DysonMetaChatWindow.MaxInteractions).ToList(), []).Select(i => i.Key).ToArray();
        var after = MetaChatItems.Build(turns, []).Select(i => i.Key).ToArray();

        Assert.NotEqual(before[0], after[0]);
        Assert.True(MetaChatReveal.Continues(before, after));
    }

    [Fact]
    public void Build_hides_automatic_pipeline_batches()
    {
        var batch = DysonInjectedUserComments.FormatWithMarker(DysonInjectedUserComments.PipelineMarker, "run 1 failed");
        var idle = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, Instruction = batch };
        var running = new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, Instruction = "Ship it" };
        Assert.True(running.EnqueueUserComment("run 2 failed", DysonInjectedUserComments.PipelineMarker).IsSuccess);

        var items = MetaChatItems.Build(
            [idle, running],
            [new QueuedPrompt(Guid.NewGuid(), batch, batch)]);

        Assert.Equal("Ship it", Assert.Single(items).Text);
        Assert.Equal(0, DysonMetaChatWindow.InteractionCount(idle));
        Assert.Equal(1, DysonMetaChatWindow.InteractionCount(running));
    }

    [Fact]
    public void Build_appends_injected_comments_and_queued_pending_bubbles()
    {
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "Start mapping",
        };
        var queued = turn.EnqueueUserComment("and also the tests");
        Assert.False(queued.IsError);

        var items = MetaChatItems.Build(
            [turn],
            [new QueuedPrompt(
                Guid.Parse("11111111-1111-1111-1111-111111111111"),
                "queued later",
                "queued later")]);

        Assert.Equal(3, items.Count);
        Assert.Equal("Start mapping", items[0].Text);
        Assert.False(items[0].Pending);
        Assert.Equal("and also the tests", items[1].Text);
        Assert.False(items[1].Pending);
        Assert.Equal("queued later", items[2].Text);
        Assert.True(items[2].Pending);
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), items[2].QueuedId);
    }

    [Fact]
    public void Build_queued_bubble_uses_full_Text_not_FirstLine()
    {
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var items = MetaChatItems.Build(
            [],
            [new QueuedPrompt(id, "first line", "first line\nsecond line")]);

        var item = Assert.Single(items);
        Assert.Equal("first line\nsecond line", item.Text);
        Assert.True(item.Pending);
        Assert.Equal(id, item.QueuedId);
    }

    [Fact]
    public void Build_caps_at_newest_100_interactions_and_keeps_queued()
    {
        var turns = Enumerable.Range(0, 150)
            .Select(i => new DysonAgentTurn { Kind = DysonAgentTurnKind.Normal, Instruction = $"m{i}" })
            .ToList();
        // The window's oldest turn carries a comment too: one bubble over the cap is dropped.
        Assert.False(turns[50].EnqueueUserComment("extra").IsError);

        var items = MetaChatItems.Build(turns, [new QueuedPrompt(Guid.NewGuid(), "q", "q")]);

        Assert.Equal(DysonMetaChatWindow.MaxInteractions + 1, items.Count);
        Assert.Equal("extra", items[0].Text);
        Assert.Equal("m51", items[1].Text);
        Assert.Equal("m149", items[^2].Text);
        Assert.True(items[^1].Pending);
    }

    [Fact]
    public void SelectExisting_picks_newest_root_meta_agent()
    {
        var older = new DysonSessionSummary
        {
            Id = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            AgentMode = DysonAgentModes.MetaAgent,
            CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            LastActivityUtc = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
        };
        var newer = new DysonSessionSummary
        {
            Id = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            AgentMode = DysonAgentModes.MetaAgent,
            CreatedUtc = new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc),
            LastActivityUtc = new DateTime(2026, 1, 4, 0, 0, 0, DateTimeKind.Utc),
        };
        var work = new DysonSessionSummary
        {
            Id = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            AgentMode = DysonAgentModes.Work,
            LastActivityUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        var child = new DysonSessionSummary
        {
            Id = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
            ParentSessionId = newer.Id,
            AgentMode = DysonAgentModes.MetaAgent,
            LastActivityUtc = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        var picked = DysonMetaAgentRoots.SelectCurrent([work, child, older, newer]);
        Assert.NotNull(picked);
        Assert.Equal(newer.Id, picked.Id);

        Assert.Null(DysonMetaAgentRoots.SelectCurrent([work]));
    }

    [Fact]
    public void Build_user_bubble_text_is_instruction_not_hidden_paths_or_urls()
    {
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "Ship the plans column",
            HiddenInstruction = """
                Attached paths:
                - .dyson/composer-uploads/notes.txt
                """,
        };
        turn.AddUserImage(new DysonBinaryAttachment
        {
            FileName = "shot.jpg",
            Extension = ".jpg",
            MimeType = "image/jpeg",
            Base64Data = "abc",
            RemoteUrl = "https://bucket.example/shot.jpg",
        });

        var item = Assert.Single(MetaChatItems.Build([turn], []));
        Assert.Equal(MetaChatRole.User, item.Role);
        Assert.Equal("Ship the plans column", item.Text);
        Assert.DoesNotContain("HiddenInstruction", item.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Attached paths", item.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("notes.txt", item.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(".dyson", item.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", item.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("shot.jpg", item.Text, StringComparison.Ordinal);

        var thumb = Assert.Single(item.Thumbs);
        Assert.Equal("https://bucket.example/shot.jpg", thumb.Src);
        Assert.Equal("shot.jpg", thumb.Alt);
        Assert.Equal("notes.txt", Assert.Single(item.FileNames));
    }

    [Fact]
    public void Build_immediate_voice_instruction_renders_instruction_only()
    {
        var turn = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "[voice input] open the plan",
            HiddenInstruction = DysonAgentSystemPrompts.VoiceSidecarTurnInstruction,
        };

        var item = Assert.Single(MetaChatItems.Build([turn], []));
        Assert.Equal(MetaChatRole.User, item.Role);
        Assert.Equal("[voice input] open the plan", item.Text);
        Assert.DoesNotContain("Immediate voice mode", item.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("SpeakToUser", item.Text, StringComparison.Ordinal);
        Assert.Empty(item.FileNames);
    }

    [Fact]
    public void Build_image_only_and_file_only_turns_each_yield_one_user_item()
    {
        var imageOnly = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "   ",
        };
        imageOnly.AddUserImage(new DysonBinaryAttachment
        {
            FileName = "paste.png",
            Extension = ".png",
            MimeType = "image/png",
            Base64Data = "iVBORw0KGgo",
        });

        var fileOnly = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            HiddenInstruction = """
                Attached paths:
                - .dyson/composer-uploads/notes.txt
                """,
        };

        var imageItem = Assert.Single(MetaChatItems.Build([imageOnly], []));
        Assert.Equal(MetaChatRole.User, imageItem.Role);
        Assert.Equal("   ", imageItem.Text);
        Assert.Empty(imageItem.FileNames);
        var thumb = Assert.Single(imageItem.Thumbs);
        Assert.Equal("data:image/png;base64,iVBORw0KGgo", thumb.Src);
        Assert.Equal("paste.png", thumb.Alt);

        var fileItem = Assert.Single(MetaChatItems.Build([fileOnly], []));
        Assert.Equal(MetaChatRole.User, fileItem.Role);
        Assert.Equal("", fileItem.Text);
        Assert.Empty(fileItem.Thumbs);
        Assert.Equal("notes.txt", Assert.Single(fileItem.FileNames));
    }

    [Fact]
    public void Build_attachment_only_queued_row_renders_when_HasAttachments()
    {
        var id = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var shown = MetaChatItems.Build(
            [],
            [new QueuedPrompt(id, "", "", HasAttachments: true)]);
        var item = Assert.Single(shown);
        Assert.Equal("", item.Text);
        Assert.True(item.Pending);
        Assert.Equal(id, item.QueuedId);
        Assert.Empty(item.Thumbs);
        Assert.Empty(item.FileNames);
        Assert.DoesNotContain("http", item.Text, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(MetaChatItems.Build(
            [],
            [new QueuedPrompt(id, "", "", HasAttachments: false)]));
    }

    [Fact]
    public void Build_drops_parent_event_keeps_user_instruction_and_display_info()
    {
        var continuation = DysonSubagentHostLogic.BuildSubagentEventContinuationPrompt(
            new DysonAgentInterrupt
            {
                Kind = DysonAgentInterruptKind.SubagentEvent,
                SubagentId = 3,
                EventId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
                EventKind = "status",
                Payload = "still working",
            },
            title: "Drone A");
        var parentEvent = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.ParentEvent,
            Instruction = continuation,
        };
        var user = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "Ship the plans column",
        };
        var post = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "Dispatched a drone.",
        };

        var items = MetaChatItems.Build([parentEvent, user, post], []);

        Assert.Equal(2, items.Count);
        Assert.Equal(MetaChatRole.User, items[0].Role);
        Assert.Equal("Ship the plans column", items[0].Text);
        Assert.Equal(MetaChatRole.Agent, items[1].Role);
        Assert.Equal("Dispatched a drone.", items[1].Text);
        Assert.DoesNotContain(items, item => item.Text.Contains("eventId:", StringComparison.Ordinal));
        Assert.DoesNotContain(items, item => item.Text.Contains("RespondToSubagentEvent", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_hides_post_message_reminder()
    {
        var reminder = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.PostMessageReminder,
            Instruction = DysonPostMessageReminderFlow.Instruction,
            AssistantText = "Nothing to add.",
        };

        Assert.Empty(MetaChatItems.Build([reminder], []));
    }

    [Fact]
    public void Build_shows_question_card_and_still_hides_parent_event()
    {
        var questionId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var question = new DysonUserQuestion(
            questionId,
            "Which plan?",
            ["Ship", "Hold"],
            MultiSelect: false,
            AllowCustomAnswer: true,
            Answer: null);
        var post = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "Need a call.",
            UserQuestion = question,
        };
        var parentEvent = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.ParentEvent,
            Instruction = "eventId: " + questionId.ToString("D"),
        };
        var user = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.Normal,
            Instruction = "Answer: Ship",
            HiddenInstruction = "questionId: " + questionId.ToString("D"),
        };

        var items = MetaChatItems.Build([parentEvent, post, user], []);

        Assert.Equal(2, items.Count);
        Assert.Equal(MetaChatRole.Agent, items[0].Role);
        Assert.Equal("Need a call.", items[0].Text);
        Assert.Same(question, items[0].UserQuestion);
        Assert.Equal(MetaChatRole.User, items[1].Role);
        Assert.Equal("Answer: Ship", items[1].Text);
        Assert.Null(items[1].UserQuestion);
        Assert.DoesNotContain(items, item => item.Text.Contains("questionId", StringComparison.Ordinal));
        Assert.DoesNotContain(items, item => item.Text.Contains(questionId.ToString("D"), StringComparison.Ordinal));
    }

    [Fact]
    public void Build_voice_input_display_is_the_user_and_a_plain_display_is_the_agent()
    {
        var voice = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = DysonVoiceMode.InputPrefix + "open the plan",
            UserQuestion = new DysonUserQuestion(
                Guid.NewGuid(),
                "Which?",
                ["A"],
                MultiSelect: false,
                AllowCustomAnswer: false,
                Answer: null),
        };
        voice.RestoreConversationActions([new DysonConversationAction("run", "Run")]);
        var post = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "Dispatched a drone.",
        };
        var spoken = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "[spoken] hello",
        };

        Assert.True(DysonVoiceMode.IsVoiceInputDisplay(voice));
        Assert.False(DysonVoiceMode.IsVoiceInputDisplay(post));
        Assert.False(DysonVoiceMode.IsVoiceInputDisplay(spoken));

        var items = MetaChatItems.Build([voice, post, spoken], []);

        Assert.Equal(3, items.Count);
        Assert.Equal(MetaChatRole.User, items[0].Role);
        Assert.Equal(DysonVoiceMode.InputPrefix + "open the plan", items[0].Text);
        Assert.Null(items[0].TurnId);
        Assert.Empty(items[0].Actions);
        Assert.Null(items[0].UserQuestion);
        Assert.Equal(MetaChatRole.Agent, items[1].Role);
        Assert.Equal(MetaChatRole.Agent, items[2].Role);
    }

    [Fact]
    public void Build_skips_exactly_the_turns_the_shared_visibility_predicate_hides()
    {
        var hiddenKind = new DysonAgentTurn { Kind = DysonAgentTurnKind.SubagentReportProcessing, Instruction = "# Subagent report" };
        var pipeline = DysonAgentSession.CreateNormalTurn(DysonInjectedUserComments.PipelineMarker + " batch");
        var shown = DysonAgentSession.CreateNormalTurn("hello");
        var spoken = new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "[spoken] hi" };
        var turns = new[] { hiddenKind, pipeline, shown, spoken };

        Assert.False(DysonMetaChatWindow.IsVisible(hiddenKind));
        Assert.False(DysonMetaChatWindow.IsVisible(pipeline));
        Assert.True(DysonMetaChatWindow.IsVisible(shown));

        var items = MetaChatItems.Build(turns, []);

        // Desktop keeps [spoken]; hidden kinds and pipeline text never become bubbles.
        Assert.Equal([$"u:{shown.Id:D}", $"a:{spoken.Id:D}"], items.Select(i => i.Key));
    }

    private static DysonA2uiSurface Surface(string messagesJson)
    {
        var parsed = DysonA2uiValidator.Parse(messagesJson);
        Assert.False(parsed.IsError);
        var applied = DysonA2uiSurfaces.Apply(null, null, parsed.Value);
        Assert.False(applied.IsError);
        return applied.Value!;
    }

    private static DysonUserQuestion OpenQuestion() =>
        new(Guid.NewGuid(), "Which plan?", ["Ship", "Hold"], MultiSelect: false, AllowCustomAnswer: true, Answer: null);

    [Fact]
    public void MetaChatItems_meta_question_item_feeds_A2uiQuestionCard()
    {
        var question = OpenQuestion();
        var post = new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "Need a call.", UserQuestion = question };

        var item = Assert.Single(MetaChatItems.Build([post], []));

        Assert.Same(question, item.UserQuestion);
        Assert.False(DysonA2uiQuestionCard.Build(item.UserQuestion!).IsError);
    }

    [Fact]
    public void MetaChatItems_rendered_surface_hides_inline_actions()
    {
        DysonAgentTurn Post(DysonA2uiSurface? surface)
        {
            var turn = new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "Status.", A2uiSurface = surface };
            turn.RestoreConversationActions([new DysonConversationAction("Plan", "open_plan:1")]);
            return turn;
        }

        var rendered = Surface("[{\"version\":\"1.0\",\"createSurface\":{\"surfaceId\":\"s1\",\"components\":[{\"id\":\"root\",\"component\":\"Text\",\"text\":\"hi\"}]}}]");
        var stub = new DysonA2uiSurface("s1", null, new Dictionary<string, JsonObject>(), new JsonObject(), 0, "bad");

        Assert.Empty(Assert.Single(MetaChatItems.Build([Post(rendered)], [])).Actions);
        Assert.Single(Assert.Single(MetaChatItems.Build([Post(stub)], [])).Actions);
        Assert.Single(Assert.Single(MetaChatItems.Build([Post(null)], [])).Actions);
    }

    [Fact]
    public void MetaChatItems_Build_exposes_A2uiSurface_on_agent_item()
    {
        var surface = Surface("[{\"version\":\"1.0\",\"createSurface\":{\"surfaceId\":\"s1\",\"components\":[{\"id\":\"root\",\"component\":\"Text\",\"text\":\"hi\"}]}}]");
        var post = new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "Status.", A2uiSurface = surface };

        var item = Assert.Single(MetaChatItems.Build([post], []));

        Assert.Equal(MetaChatRole.Agent, item.Role);
        Assert.True(item.A2uiSurface!.Components.ContainsKey("root"));
    }

    [Fact]
    public void MetaChatItems_QuestionSlot_embeds_open_question()
    {
        var question = OpenQuestion();
        var missing = Guid.NewGuid();
        var ask = new DysonAgentTurn { Kind = DysonAgentTurnKind.DisplayInfo, AssistantText = "Need a call.", UserQuestion = question };
        var layout = new DysonAgentTurn
        {
            Kind = DysonAgentTurnKind.DisplayInfo,
            AssistantText = "Review done.",
            A2uiSurface = Surface(
                "[{\"version\":\"1.0\",\"createSurface\":{\"surfaceId\":\"review\",\"components\":["
                + "{\"id\":\"root\",\"component\":\"Column\",\"children\":[\"q\",\"gone\"]},"
                + "{\"id\":\"q\",\"component\":\"QuestionSlot\",\"@catalogId\":\"a2ui://dyson/catalogs/v1/catalog.json\",\"questionId\":\"" + question.Id.ToString("D") + "\"},"
                + "{\"id\":\"gone\",\"component\":\"QuestionSlot\",\"@catalogId\":\"a2ui://dyson/catalogs/v1/catalog.json\",\"questionId\":\"" + missing.ToString("D") + "\"}"
                + "]}}]"),
        };

        var items = MetaChatItems.Build([ask, layout], []);

        Assert.Equal(2, items.Count);
        Assert.Null(items[0].UserQuestion);
        Assert.Same(question, items[1].EmbeddedQuestions[question.Id]);
        Assert.True(items[1].EmbeddedQuestions.ContainsKey(missing));
        Assert.Null(items[1].EmbeddedQuestions[missing]);

        // Without the layout the standalone card is back.
        var alone = Assert.Single(MetaChatItems.Build([ask], []));
        Assert.Same(question, alone.UserQuestion);
    }
}
